using AiUsageHud.Core;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.Pacing;
using AiUsageHud.Core.Vendors.Anthropic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsageHud.Presentation.ViewModels;

/// <summary>
/// One Claude account: its name for the tray card row and the inner tab, session and week in the tray's
/// format ("78% 14:50 (2h 29m)"), and a line saying which profiles it covers. Figures read from Claude Desktop
/// have no reset time, so they show the percentage only, and "—" once their window has surely rolled over.
/// </summary>
public sealed record AccountRowVm(string Name, string About, bool IsPrimary, TrayPart Session, TrayPart Week)
{
    private static readonly TrayPart Unknown = new("—", null);

    public static AccountRowVm From(ClaudeAccountResult result, DateTimeOffset now)
    {
        var account = result.Account;
        var name = string.Join(" · ", account.Instances.Select(ShortName).Distinct(StringComparer.OrdinalIgnoreCase));
        var (session, week) = result.Result switch
        {
            TabResult.Ready { Outcome.Snapshot: AnthropicSnapshot s } when result.Sample is { } sample => (
                now - sample.At < s.Session.WindowDuration ? PercentOnly(s.Session) : Unknown,
                now - sample.At < s.Weekly.WindowDuration ? PercentOnly(s.Weekly) : Unknown),
            TabResult.Ready { Outcome.Snapshot: AnthropicSnapshot s } => (
                VendorTabViewModel.Part(s.Session, now),
                VendorTabViewModel.Part(s.Weekly, now)),
            _ => (Unknown, Unknown),
        };

        var about = string.Join(" · ", account.Instances.Select(i =>
            i.Kind == ClaudeInstanceKind.Cli ? $"{i.Name} (Claude Code)" : $"{i.Name} (Claude Desktop)"));
        if (account.Email is { } email) about += " · " + email;
        if (result.Sample is { } recorded) about += $"\nFigures recorded by Claude Desktop at {recorded.At.ToLocalTime():HH:mm}, without reset times.";
        return new AccountRowVm(name, about, account.IsPrimary, session, week);
    }

    private static TrayPart PercentOnly(UsageWindow w) =>
        new($"{w.UtilizationPct}%", SeverityRules.SeverityFor(w.UtilizationPct));

    /// <summary>"claude-work" reads as "work": every Claude Code profile command starts with "claude".</summary>
    private static string ShortName(ClaudeInstance i) =>
        i.Kind == ClaudeInstanceKind.Cli && i.Name.StartsWith("claude-", StringComparison.Ordinal) && i.Name.Length > 7
            ? i.Name[7..]
            : i.Name;
}

/// <summary>An inner tab of the Anthropic tab: one Claude account.</summary>
public sealed partial class AccountTabVm : ObservableObject
{
    [ObservableProperty] private string _header;

    public AccountTabVm(string header) => _header = header;
}
