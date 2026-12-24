using System.Collections.ObjectModel;
using AiUsageHud.Core;
using AiUsageHud.Core.Config;
using AiUsageHud.Core.Memory;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.TokenTracking;
using AiUsageHud.Presentation.Platform;
using AiUsageHud.Presentation.Theming;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsageHud.Presentation.ViewModels;

/// <summary>
/// Top-level view model — holds the vendor tabs, drives refresh, and exposes the
/// active vendor for the tray. Port of the Rust <c>tui::app::App</c> + the watch loop.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    /// <summary>Background auto-refresh cadence (the cache TTL keeps API calls bounded).</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);
    private const int PaceTolerance = 5;

    private readonly Func<AppConfig, UsageService> _serviceFactory;
    private readonly IThemeService _themeService;
    private readonly IUiTimer _timer;

    private readonly ClaudeUsageStatsReader _claudeStats = new();
    private readonly CodexUsageStatsReader _codexStats = new();
    private readonly GeminiUsageStatsReader _geminiStats = new();
    private readonly AntigravityUsageStatsReader _antigravityStats = new();
    private CancellationTokenSource? _detailsScan;
    private VendorTabViewModel? _scanningTab;

    private AppConfig _config;
    private UsageService _service;

    /// <summary>Guards against overlapping refresh cycles when one runs past the timer interval.</summary>
    private bool _refreshing;

    /// <summary>
    /// Whether the main window is on screen. The token/dashboard sections are only visible
    /// then, so while the app idles in the tray we skip scanning transcripts altogether and
    /// only poll the (tiny) quota endpoints that feed the tray icon.
    /// </summary>
    private bool _windowVisible;

    [ObservableProperty] private ObservableCollection<VendorTabViewModel> _tabs = [];
    [ObservableProperty] private int _selectedIndex;
    [ObservableProperty] private string _status = "";

    /// <summary>Settings overlay state — hosted inside the main window instead of a separate dialog.</summary>
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private SettingsViewModel? _settingsVm;

    public event EventHandler? TrayChanged;

    public MainViewModel(
        AppConfig config,
        Func<AppConfig, UsageService> serviceFactory,
        IUiDispatcher dispatcher,
        IThemeService themeService)
    {
        _config = config;
        _serviceFactory = serviceFactory;
        _themeService = themeService;
        _service = serviceFactory(config);

        BuildTabs();

        _timer = dispatcher.CreateTimer(RefreshInterval);
        _timer.Tick += async () => await RefreshAllAsync();
    }

    /// <summary>Vendor currently shown on the tray.</summary>
    public VendorId? ActiveVendor =>
        Tabs.Count > 0 && SelectedIndex >= 0 && SelectedIndex < Tabs.Count
            ? Tabs[SelectedIndex].Vendor : null;

    public string? ActiveTrayLine => ActiveVendor is null ? null
        : Tabs[SelectedIndex].TrayLine;

    private void BuildTabs()
    {
        var enabled = _config.EnabledVendors();
        Tabs = new ObservableCollection<VendorTabViewModel>(
            enabled.Select(v => new VendorTabViewModel(v, _config.Gemini.GroupByVariant)));
        var primary = _config.Ui.Primary ?? VendorId.Anthropic;
        var idx = enabled.ToList().IndexOf(primary);
        SelectedIndex = idx >= 0 ? idx : 0;
    }

    /// <summary>Start the initial fetch + the periodic timer. Call once after the window loads.</summary>
    public async Task StartAsync()
    {
        _timer.Start();
        await RefreshAllAsync();
    }

    public void Stop()
    {
        _timer.Stop();
        _detailsScan?.Cancel();
    }

    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        // Skip if a previous cycle (manual or timer) is still in flight.
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            RefreshDetails();
            var now = DateTimeOffset.UtcNow;
            var work = Tabs.Select(async tab =>
            {
                var result = await _service.RefreshAsync(tab.Vendor);
                tab.Apply(result, now, PaceTolerance);
                await RefreshAccountsAsync(tab, result, now);
            }).ToList();
            await Task.WhenAll(work);
            TrayChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _refreshing = false;
        }

        if (!_windowVisible) MemoryTrimmer.Trim();
    }

    /// <summary>Called by the head when the main window is shown or hidden.</summary>
    public void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible) return;
        _windowVisible = visible;

        RefreshDetails();
        if (!visible) MemoryTrimmer.Trim();
    }

    [RelayCommand]
    public async Task RefreshActiveAsync()
    {
        if (ActiveVendor is null) return;
        var tab = Tabs[SelectedIndex];
        RefreshDetails();
        var result = await _service.RefreshAsync(tab.Vendor);
        var now = DateTimeOffset.UtcNow;
        tab.Apply(result, now, PaceTolerance);
        await RefreshAccountsAsync(tab, result, now);
        TrayChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The Anthropic tab also covers every other Claude account on this machine.</summary>
    private async Task RefreshAccountsAsync(VendorTabViewModel tab, TabResult primary, DateTimeOffset now)
    {
        if (tab.Vendor != VendorId.Anthropic) return;
        tab.ApplyAccounts(await _service.RefreshClaudeAccountsAsync(primary), now);
    }

    // Quota refreshes feed the tray independently. Only the visible tab needs local history.
    private void RefreshDetails()
    {
        var tab = _windowVisible && ActiveVendor != null ? Tabs[SelectedIndex] : null;
        if (tab == _scanningTab) return;
        _detailsScan?.Cancel();
        _scanningTab = tab;
        if (tab == null) return;

        _detailsScan = new CancellationTokenSource();
        _ = LoadDetailsAsync(tab, _detailsScan);
    }

    private async Task LoadDetailsAsync(VendorTabViewModel tab, CancellationTokenSource scan)
    {
        try
        {
            var ct = scan.Token;
            var (tokens, dashboard, title) = await Task.Run(() => ReadDetails(tab.Vendor, ct), ct);
            if (ct.IsCancellationRequested) return;
            if (title != null) tab.SetTokens(tokens, title);
            tab.SetDashboard(dashboard);
        }
        catch { /* Local history is best effort. */ }
        finally
        {
            if (_detailsScan == scan)
            {
                _detailsScan = null;
                _scanningTab = null;
            }
            scan.Dispose();
        }
    }

    private (ProjectTokenUsage?, VendorUsageStats?, string?) ReadDetails(VendorId vendor, CancellationToken ct)
    {
        if (vendor == VendorId.Antigravity) return (null, _antigravityStats.Read(ct), null);

        var (data, title) = vendor switch
        {
            VendorId.Anthropic => (_claudeStats.ReadDetails(ct), "Claude Code tokens"),
            VendorId.Openai => (_codexStats.ReadDetails(ct), "Codex tokens"),
            VendorId.Gemini => (_geminiStats.ReadDetails(ct), "Gemini CLI tokens"),
            _ => (default, (string?)null)
        };
        return (data.Tokens, data.Dashboard, title);
    }

    /// <summary>Cycle the active tab forward (used by the tray menu).</summary>
    public void CycleNext()
    {
        if (Tabs.Count == 0) return;
        SelectedIndex = (SelectedIndex + 1) % Tabs.Count;
    }

    /// <summary>Cycle the active tab backward (used by the tray menu).</summary>
    public void CyclePrev()
    {
        if (Tabs.Count == 0) return;
        SelectedIndex = (SelectedIndex - 1 + Tabs.Count) % Tabs.Count;
    }

    partial void OnSelectedIndexChanged(int value)
    {
        TrayChanged?.Invoke(this, EventArgs.Empty);
        RefreshDetails();
    }

    /// <summary>Open the in-window settings dialog overlay.</summary>
    [RelayCommand]
    private void OpenSettings()
    {
        var vm = new SettingsViewModel(_config, _themeService);
        vm.Saved += async (_, _) =>
        {
            IsSettingsOpen = false;
            var reloaded = await Task.Run(LoadConfigSafe);
            await ReloadConfigAsync(reloaded);
        };
        vm.Cancelled += (_, _) => IsSettingsOpen = false;
        SettingsVm = vm;
        IsSettingsOpen = true;
    }

    /// <summary>Dismiss the settings overlay without saving.</summary>
    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    private static AppConfig LoadConfigSafe()
    {
        try { return AppConfig.Load(); }
        catch { return new AppConfig(); }
    }

    /// <summary>Reload config (after a Settings save) and re-fetch.</summary>
    public async Task ReloadConfigAsync(AppConfig config)
    {
        _config = config;
        _service = _serviceFactory(config);
        var keepVendor = ActiveVendor;
        BuildTabs();
        if (keepVendor is { } kv)
        {
            var idx = Tabs.ToList().FindIndex(t => t.Vendor == kv);
            if (idx >= 0) SelectedIndex = idx;
        }
        await RefreshAllAsync();
    }

    public AppConfig Config => _config;
}
