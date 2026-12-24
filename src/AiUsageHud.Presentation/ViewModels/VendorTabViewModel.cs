using System.Collections.ObjectModel;
using AiUsageHud.Core;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.TokenTracking;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsageHud.Presentation.ViewModels;

/// <summary>One vendor tab — header + the section rows for its snapshot.</summary>
public sealed partial class VendorTabViewModel : ObservableObject
{
    public VendorId Vendor { get; }
    public string Header { get; }

    /// <summary>Gemini-only: group the per-model quota buckets by variant (from config).</summary>
    private readonly bool _geminiGroupByVariant;

    [ObservableProperty] private ObservableCollection<SectionVm> _sections = [];
    [ObservableProperty] private bool _isLoading = true;

    /// <summary>
    /// The three independent pieces that make up the section list, kept apart so each can
    /// be refreshed on its own cadence (the API snapshot in <see cref="Apply"/>, the local
    /// token/dashboard reads via <see cref="SetTokens"/>/<see cref="SetDashboard"/>) and
    /// then re-composed into <see cref="Sections"/> by an in-place reconcile.
    /// </summary>
    private IReadOnlyList<SectionVm> _baseSections;
    private TokenSectionVm? _tokenSection;
    private DashboardSectionVm? _dashboardSection;
    private int _paceTolerance;

    /// <summary>Anthropic only: the Claude accounts when there are two or more, primary first; empty otherwise.</summary>
    public IReadOnlyList<AccountRowVm> Accounts { get; private set; } = [];
    private IReadOnlyList<ClaudeAccountResult> _accountResults = [];

    /// <summary>Anthropic only: one inner tab per account, shown when there are two or more.</summary>
    public ObservableCollection<AccountTabVm> AccountTabs { get; } = [];
    [ObservableProperty] private bool _hasAccountTabs;

    /// <summary>The inner tab shown; 0 (or none) is the primary account, the vendor's usual content.</summary>
    [ObservableProperty] private int _selectedAccountIndex;

    /// <summary>Short status for the tray tooltip (e.g. "29% · 1h 12m"), or null.</summary>
    public string? TrayLine { get; private set; }

    /// <summary>
    /// The same status split into columns for the hover card: session then week for vendors that
    /// have both (each with its own severity), otherwise a single uncoloured part.
    /// </summary>
    public IReadOnlyList<TrayPart> TrayParts { get; private set; } = [];

    public VendorTabViewModel(VendorId vendor, bool geminiGroupByVariant = true)
    {
        Vendor = vendor;
        Header = vendor.Label();
        _geminiGroupByVariant = geminiGroupByVariant;
        _baseSections = [new TextSectionVm { Value = "Loading…" }];
        Compose();
    }

    public void Apply(TabResult result, DateTimeOffset now, int paceTolerance)
    {
        _paceTolerance = paceTolerance;
        _baseSections = SectionBuilder.Build(result, now, paceTolerance, _geminiGroupByVariant);
        Compose();
        IsLoading = false;
        TrayParts = ComputeTrayParts(result, now);
        TrayLine = TrayParts.Count == 0 ? null : string.Join(" · ", TrayParts.Select(p => p.Text));
    }

    /// <summary>
    /// Anthropic only: every Claude account on this machine. With one account nothing changes; with more, each
    /// gets an inner tab, and accounts other than the primary get a row in the tray card.
    /// </summary>
    public void ApplyAccounts(IReadOnlyList<ClaudeAccountResult> accounts, DateTimeOffset now)
    {
        var multiple = accounts.Count > 1;
        _accountResults = multiple ? accounts : [];
        Accounts = multiple ? accounts.Select(a => AccountRowVm.From(a, now)).ToArray() : [];

        // Update the tabs in place, so the strip keeps its containers and selection.
        for (var i = 0; i < Accounts.Count; i++)
        {
            if (i < AccountTabs.Count) AccountTabs[i].Header = Accounts[i].Name;
            else AccountTabs.Add(new AccountTabVm(Accounts[i].Name));
        }
        while (AccountTabs.Count > Accounts.Count)
            AccountTabs.RemoveAt(AccountTabs.Count - 1);
        HasAccountTabs = multiple;

        // Back to the primary account when its tab is gone, or when the hidden strip cleared its selection (-1).
        if (SelectedAccountIndex < 0 || SelectedAccountIndex >= Math.Max(Accounts.Count, 1)) SelectedAccountIndex = 0;   // recomposes
        else if (SelectedAccountIndex > 0) Compose();
    }

    partial void OnSelectedAccountIndexChanged(int value) => Compose();

    /// <summary>Set (or clear) the local token-usage section.</summary>
    public void SetTokens(ProjectTokenUsage? usage, string title)
    {
        _tokenSection = usage is null ? null : TokenSectionVm.From(usage, title);
        Compose();
    }

    /// <summary>Set (or clear) the activity dashboard card.</summary>
    public void SetDashboard(VendorUsageStats? stats)
    {
        _dashboardSection = stats is null ? null : DashboardSectionVm.From(stats);
        Compose();
    }

    /// <summary>Re-compose the full ordered section list and reconcile it into <see cref="Sections"/>.</summary>
    private void Compose()
    {
        // Another account's inner tab: its own usage, built only while it is shown.
        if (SelectedAccountIndex > 0 && SelectedAccountIndex < _accountResults.Count)
        {
            var account = _accountResults[SelectedAccountIndex];
            var sections = SectionBuilder.Build(account.Result, DateTimeOffset.UtcNow, _paceTolerance, _geminiGroupByVariant);
            Reconcile([.. sections, new TextSectionVm { Value = Accounts[SelectedAccountIndex].About }]);
            return;
        }

        var target = new List<SectionVm>(_baseSections);
        if (_tokenSection is not null) target.Add(_tokenSection);
        if (_dashboardSection is not null) target.Add(_dashboardSection);
        Reconcile(target);
    }

    /// <summary>
    /// Update <see cref="Sections"/> to match <paramref name="target"/> while reusing the
    /// existing row instances wherever the type at a position is unchanged — so the visual
    /// container survives and only the bound values repaint. This is what removes the
    /// per-refresh flicker; the collection itself is never reassigned.
    /// </summary>
    private void Reconcile(IReadOnlyList<SectionVm> target)
    {
        for (var i = 0; i < target.Count; i++)
        {
            if (i < Sections.Count && Sections[i].GetType() == target[i].GetType())
                Sections[i].UpdateFrom(target[i]);   // same row kind → update in place
            else if (i < Sections.Count)
                Sections[i] = target[i];             // kind changed → swap this row
            else
                Sections.Add(target[i]);             // list grew
        }
        while (Sections.Count > target.Count)
            Sections.RemoveAt(Sections.Count - 1);   // list shrank
    }

    private static IReadOnlyList<TrayPart> ComputeTrayParts(TabResult result, DateTimeOffset now)
    {
        if (result is not TabResult.Ready r) return [];
        return r.Outcome.Snapshot switch
        {
            AnthropicSnapshot s => SessionWeek(s.Session, s.Weekly, now),
            OpenAiSnapshot s => SessionWeek(s.Session, s.Weekly, now),
            AntigravitySnapshot s => SessionWeek(s.Session, s.Weekly, now),
            CopilotSnapshot s => Single(CopilotTrayLine(s, now)),
            GeminiSnapshot s => Single(GeminiTrayLine(s, now)),
            _ => [],
        };
    }

    private static IReadOnlyList<TrayPart> Single(string? line) =>
        line is null ? [] : [new TrayPart(line, null)];

    /// <summary>Two columns, session then week: "12% 23:25 (4h 12m)" — usage, reset clock, countdown.</summary>
    private static IReadOnlyList<TrayPart> SessionWeek(UsageWindow session, UsageWindow weekly, DateTimeOffset now) =>
        [Part(session, now), Part(weekly, now)];

    internal static TrayPart Part(UsageWindow w, DateTimeOffset now)
    {
        var text = w.ResetsAt is { } r
            ? $"{w.UtilizationPct}% {SectionBuilder.ResetClock(r)} ({Core.Pacing.Countdown.Format(r, now)})"
            : $"{w.UtilizationPct}%";
        return new TrayPart(text, Core.Pacing.SeverityRules.SeverityFor(w.UtilizationPct));
    }

    /// <summary>Tray tooltip: the first metered quota (premium requests), else "unlimited".</summary>
    private static string? CopilotTrayLine(CopilotSnapshot s, DateTimeOffset now)
    {
        var metered = s.Quotas.FirstOrDefault(q => !q.Unlimited);
        if (metered is null)
            return s.Quotas.Count > 0 ? "unlimited" : null;
        return $"{metered.UtilizationPct}% · {Core.Pacing.Countdown.Format(s.ResetsAt, now)}";
    }

    /// <summary>Tray tooltip: the most-used model bucket + its reset countdown.</summary>
    private static string? GeminiTrayLine(GeminiSnapshot s, DateTimeOffset now)
    {
        if (s.Quotas.Count == 0) return null;
        var top = s.Quotas.MaxBy(q => q.UtilizationPct)!;
        return top.ResetsAt is { } r
            ? $"{top.UtilizationPct}% · {Core.Pacing.Countdown.Format(r, now)}"
            : $"{top.UtilizationPct}%";
    }
}

/// <summary>One column of the tray hover line; <see cref="Severity"/> is null when the row uses the tab's own colour.</summary>
public sealed record TrayPart(string Text, Core.Pacing.PaceSeverity? Severity);
