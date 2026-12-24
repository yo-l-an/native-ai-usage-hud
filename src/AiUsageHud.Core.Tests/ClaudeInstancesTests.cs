using AiUsageHud.Core;
using AiUsageHud.Core.Abstractions;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.Pacing;
using AiUsageHud.Core.Vendors.Anthropic;
using AiUsageHud.Presentation.ViewModels;
using Xunit;

namespace AiUsageHud.Core.Tests;

public sealed class ClaudeInstancesTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("claude-instances-test").FullName;
    private static readonly DateTime Earlier = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private const string Creds = """{"mcpOAuth":{"x":{"accessToken":""}},"claudeAiOauth":{"accessToken":"a","refreshToken":"r","expiresAt":0}}""";

    private string Write(string relative, string content, DateTime? modified = null)
    {
        var path = Path.Combine(_home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (modified is { } m) File.SetLastWriteTimeUtc(path, m);
        return path;
    }

    // A value larger than the reader's 16 KB buffer comes first, as in a real .claude.json.
    private static string Account(string account, string org, string email) =>
        "{\"history\":\"" + new string('x', 40_000) + "\",\"projects\":{\"a\":{\"oauthAccount\":\"decoy\"}}," +
        "\"oauthAccount\":{\"accountUuid\":\"" + account + "\",\"organizationUuid\":\"" + org + "\",\"emailAddress\":\"" + email + "\"}}";

    private ClaudeAccountScanner Scanner(params string[] desktopDefaults) =>
        new(_home, Path.Combine(_home, ".claude", ".credentials.json"),
            desktopDefaults.Select(d => Path.Combine(_home, d)), Path.Combine(_home, ".claude-instances"));

    [Fact]
    public void Finds_cli_and_desktop_profiles_and_merges_the_same_account()
    {
        Write(".claude/.credentials.json", Creds);
        Write(".claude.json", Account("A", "O1", "a@example.com"));
        Write(".claude-work/.credentials.json", Creds);
        Write(".claude-work/.claude.json", Account("B", "O2", "b@example.com"));
        Write(".claude-instances/work/config.json", """{"lastKnownAccountUuid":"B","lastActiveOrgUuid":"O2"}""");
        Write(".claude-instances/solo/config.json", """{"oauth:tokenCacheV2":"zzz","lastKnownAccountUuid":"C","lastActiveOrgUuid":"O3"}""");
        Write(".claude-instances/solo/plan-usage-history.json",
            """{"version":2,"samples":[{"t":1000,"org":"O3","u":{"fh":10,"sd":20}},{"t":2000,"org":"O3","u":{"fh":30.4,"sd":40}},{"t":3000,"org":"OTHER","u":{"fh":99,"sd":99}}]}""");
        Write(".codex/auth.json", "{}");
        Write(".notclaude/.credentials.json", """{"other":{}}""");

        var accounts = Scanner().Scan();

        Assert.Equal(3, accounts.Count);
        Assert.True(accounts[0].IsPrimary);
        Assert.Equal("a@example.com", accounts[0].Email);
        var merged = accounts.Single(a => a.Instances.Count == 2);
        Assert.Equal(["claude-work", "work"], merged.Instances.Select(i => i.Name));
        Assert.Equal("claude-work", merged.Cli?.Name);
        Assert.Null(merged.Sample);
        var solo = accounts.Single(a => a.Instances[0].Name == "solo");
        Assert.Null(solo.Cli);
        Assert.Equal(new DesktopUsageSample(DateTimeOffset.FromUnixTimeMilliseconds(2000), 30, 40), solo.Sample);
    }

    [Fact]
    public void Returns_the_same_list_while_nothing_changed()
    {
        Write(".claude/.credentials.json", Creds);
        Write(".claude-work/.credentials.json", Creds);
        var scanner = Scanner();

        var first = scanner.Scan();

        Assert.Same(first, scanner.Scan());
        Write(".claude-new/.credentials.json", Creds);
        Assert.Equal(3, scanner.Scan().Count);
    }

    [Fact]
    public void Reads_the_account_again_only_after_a_new_sign_in()
    {
        Write(".claude/.credentials.json", Creds, Earlier);
        Write(".claude-work/.credentials.json", Creds, Earlier);
        var config = Write(".claude-work/.claude.json", Account("B", "O2", "b@example.com"));
        var scanner = Scanner();
        Assert.Contains(scanner.Scan(), a => a.Email == "b@example.com");

        // Claude Code rewrites .claude.json all the time; the account in it only changes with a sign-in.
        Write(".claude-work/.claude.json", Account("C", "O3", "c@example.com"));
        Assert.Contains(scanner.Scan(), a => a.Email == "b@example.com");

        Write(".claude-work/.credentials.json", Creds, DateTime.UtcNow.AddMinutes(-1));
        Assert.Contains(scanner.Scan(), a => a.Email == "c@example.com");
        _ = config;
    }

    [Fact]
    public void A_lone_profile_reads_no_account()
    {
        Write(".claude/.credentials.json", Creds);
        Write(".claude.json", Account("A", "O1", "a@example.com"));

        var accounts = Scanner().Scan();

        Assert.Single(accounts);
        Assert.True(accounts[0].IsPrimary);
        Assert.Null(accounts[0].Instances[0].AccountUuid);
    }

    [Fact]
    public void Instances_without_a_known_account_stay_apart()
    {
        Write(".claude/.credentials.json", Creds);
        Write(".claude-a/.credentials.json", Creds);
        Write(".claude-b/.credentials.json", Creds);

        var accounts = Scanner().Scan();

        Assert.Equal(3, accounts.Count);
        Assert.Single(accounts, a => a.IsPrimary);
    }

    [Fact]
    public void Desktop_figures_show_percent_only_and_a_dash_once_the_window_rolled_over()
    {
        var now = DateTimeOffset.UtcNow;
        var sample = new DesktopUsageSample(now - TimeSpan.FromHours(6), 55, 76);
        var desktop = new ClaudeInstance("work", ClaudeInstanceKind.Desktop, _home, null, "B", "O", null);
        var snapshot = new AnthropicSnapshot("Desktop",
            new UsageWindow(55, null, TimeSpan.FromHours(5)), new UsageWindow(76, null, TimeSpan.FromDays(7)), null, null);
        var result = new ClaudeAccountResult(new ClaudeAccount([desktop], false, sample),
            new TabResult.Ready(new VendorOutcome(snapshot, true, null, now - sample.At), sample.At), sample);

        var row = AccountRowVm.From(result, now);

        Assert.Equal("—", row.Session.Text);
        Assert.Null(row.Session.Severity);
        Assert.Equal("76%", row.Week.Text);
        Assert.Equal(PaceSeverity.Mid, row.Week.Severity);
        Assert.Contains("recorded by Claude Desktop", row.About);
    }

    [Fact]
    public void Names_drop_the_claude_prefix_and_say_which_profiles_they_cover()
    {
        var cli = new ClaudeInstance("claude-work", ClaudeInstanceKind.Cli, _home, "x", "B", "O", "b@example.com");
        var desktop = new ClaudeInstance("work", ClaudeInstanceKind.Desktop, _home, null, "B", "O", null);
        var result = new ClaudeAccountResult(new ClaudeAccount([cli, desktop], false), new TabResult.Error("offline"));

        var row = AccountRowVm.From(result, DateTimeOffset.UtcNow);

        Assert.Equal("work", row.Name);
        Assert.Equal("claude-work (Claude Code) · work (Claude Desktop) · b@example.com", row.About);
    }
}
