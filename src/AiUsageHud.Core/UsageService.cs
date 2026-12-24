using AiUsageHud.Core.Abstractions;
using AiUsageHud.Core.Caching;
using AiUsageHud.Core.Config;
using AiUsageHud.Core.Errors;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.Vendors.Anthropic;
using AiUsageHud.Core.Vendors.Antigravity;
using AiUsageHud.Core.Vendors.Copilot;
using AiUsageHud.Core.Vendors.Gemini;
using AiUsageHud.Core.Vendors.OpenAi;

namespace AiUsageHud.Core;

/// <summary>The result of refreshing one vendor — either a ready outcome or an error.</summary>
public abstract record TabResult
{
    public sealed record Ready(VendorOutcome Outcome, DateTimeOffset? FetchedAt) : TabResult;
    public sealed record Error(string Message) : TabResult;
}

/// <summary>
/// One Claude account's usage. <see cref="Sample"/> is set when the figures come from Claude Desktop's own
/// record (no reset times) because no Claude Code profile of that account could be fetched.
/// </summary>
public sealed record ClaudeAccountResult(ClaudeAccount Account, TabResult Result, DesktopUsageSample? Sample = null);

/// <summary>
/// Orchestrates fetching one vendor: resolves creds/keys, builds the right fetcher,
/// and returns a <see cref="TabResult"/>. Port of the Rust <c>tui::app::build_outcome</c>
/// / <c>refresh_one</c>.
/// </summary>
public sealed class UsageService
{
    private readonly HttpClient _client;
    private readonly AppConfig _config;
    private readonly object _accountsGate = new();
    private ClaudeAccountScanner? _scanner;
    private readonly Dictionary<string, AnthropicFetcher> _accountFetchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly DesktopSignIn _desktopSignIn = new();

    public UsageService(HttpClient client, AppConfig config)
    {
        _client = client;
        _config = config;
    }

    public async Task<TabResult> RefreshAsync(VendorId vendor, CancellationToken ct = default)
    {
        try
        {
            var fetcher = BuildFetcher(vendor);
            var outcome = await Task.Run(() => fetcher.FetchAsync(ct), ct);
            var fetchedAt = outcome.CacheAge is { } age ? DateTimeOffset.UtcNow - age : (DateTimeOffset?)null;
            return new TabResult.Ready(outcome, fetchedAt);
        }
        catch (Exception e)
        {
            return new TabResult.Error(e.Message);
        }
    }

    /// <summary>
    /// Usage of every Claude account on this machine, primary first. The primary account reuses
    /// <paramref name="primary"/>, the Anthropic tab's own result; the others are fetched with one of their
    /// Claude Code profiles, or read from what Claude Desktop recorded.
    /// </summary>
    public async Task<IReadOnlyList<ClaudeAccountResult>> RefreshClaudeAccountsAsync(TabResult primary, CancellationToken ct = default)
    {
        IReadOnlyList<ClaudeAccount> accounts;
        try
        {
            ClaudeAccountScanner scanner;
            lock (_accountsGate)
                scanner = _scanner ??= ClaudeAccountScanner.ForCurrentUser(_config.Anthropic.CredentialsPath ?? AppPaths.AnthropicCredentials);
            accounts = await Task.Run(scanner.Scan, ct);
        }
        catch { return []; }

        // The usual machine has one account, which the Anthropic tab already fetched.
        if (accounts.Count == 1) return [new ClaudeAccountResult(accounts[0], primary)];
        var results = accounts.Select(account => account.IsPrimary
            ? Task.FromResult(new ClaudeAccountResult(account, primary))
            : RefreshAccountAsync(account, ct));
        return await Task.WhenAll(results);
    }

    private async Task<ClaudeAccountResult> RefreshAccountAsync(ClaudeAccount account, CancellationToken ct)
    {
        string? error = null;
        // Live usage needs a sign-in: a Claude Code profile's, else Claude Desktop's, used read-only.
        AnthropicFetcher? fetcher = null;
        if (account.Cli is { CredentialsPath: { } credentials } cli)
        {
            fetcher = AccountFetcher(credentials, () => new AnthropicFetcher(
                _client, credentials, Cache.ForVendor("anthropic-" + CacheSlug(cli.Name)), Cache.DefaultTtl));
        }
        else if (account.Instances.FirstOrDefault(i => i.Kind == ClaudeInstanceKind.Desktop) is { } desktop)
        {
            fetcher = AccountFetcher(desktop.Dir, () => new AnthropicFetcher(
                _client,
                () => _desktopSignIn.Read(desktop.Dir, desktop.OrgUuid) ?? throw new CredentialsException("no usable Claude Desktop sign-in"),
                Cache.ForVendor("anthropic-desktop-" + CacheSlug(desktop.Name)), Cache.DefaultTtl));
        }
        if (fetcher is not null)
        {
            try
            {
                var outcome = await Task.Run(() => fetcher.FetchAsync(ct), ct);
                var fetchedAt = outcome.CacheAge is { } age ? DateTimeOffset.UtcNow - age : (DateTimeOffset?)null;
                return new ClaudeAccountResult(account, new TabResult.Ready(outcome, fetchedAt));
            }
            catch (Exception e) { error = e.Message; }
        }

        if (account.Sample is { } sample && DateTimeOffset.UtcNow - sample.At < Cache.MaxStale)
        {
            var snapshot = new AnthropicSnapshot("Desktop",
                new UsageWindow(sample.SessionPct, null, TimeSpan.FromHours(5)),
                new UsageWindow(sample.WeeklyPct, null, TimeSpan.FromDays(7)),
                null, null);
            var outcome = new VendorOutcome(snapshot, true, null, DateTimeOffset.UtcNow - sample.At);
            return new ClaudeAccountResult(account, new TabResult.Ready(outcome, sample.At), sample);
        }

        return new ClaudeAccountResult(account, new TabResult.Error(error ?? "no recent usage recorded"));
    }

    private AnthropicFetcher AccountFetcher(string key, Func<AnthropicFetcher> create)
    {
        lock (_accountsGate)
        {
            if (!_accountFetchers.TryGetValue(key, out var fetcher))
                _accountFetchers[key] = fetcher = create();
            return fetcher;
        }
    }

    private static string CacheSlug(string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        return slug.Length is > 0 and <= 64 ? slug : "profile";
    }

    private IVendorFetcher BuildFetcher(VendorId vendor) => vendor switch
    {
        VendorId.Anthropic => new AnthropicFetcher(
            _client,
            _config.Anthropic.CredentialsPath ?? AppPaths.AnthropicCredentials,
            Cache.ForVendor("anthropic"),
            Cache.DefaultTtl),

        VendorId.Openai => new OpenAiFetcher(
            _client,
            _config.Openai.CodexAuthPath ?? AppPaths.OpenAiCredentials,
            Cache.ForVendor("openai"),
            Cache.DefaultTtl),

        VendorId.Copilot => new CopilotFetcher(
            _client,
            () => CopilotCreds.Resolve(_config.Copilot),
            Cache.ForVendor("copilot"),
            Cache.DefaultTtl),

        VendorId.Gemini => new GeminiFetcher(
            _client,
            _config.Gemini.CredentialsPath ?? AppPaths.GeminiCredentials,
            Cache.ForVendor("gemini"),
            Cache.DefaultTtl,
            _config.Gemini.ProjectId),

        VendorId.Antigravity => new AntigravityFetcher(
            Cache.ForVendor("antigravity"),
            AntigravityFetcher.DefaultTtl,
            _config.Antigravity.AgyPath),

        _ => throw new ArgumentOutOfRangeException(nameof(vendor)),
    };
}
