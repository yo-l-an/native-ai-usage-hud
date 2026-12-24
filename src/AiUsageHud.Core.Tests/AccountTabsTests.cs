using AiUsageHud.Core;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.Vendors.Anthropic;
using AiUsageHud.Presentation.ViewModels;
using Xunit;

namespace AiUsageHud.Core.Tests;

/// <summary>The inner account tabs and the tray rows appear only when there is more than one account.</summary>
public sealed class AccountTabsTests
{
    private static readonly TabResult Offline = new TabResult.Error("offline");

    private static ClaudeInstance Cli(string name, string? account) =>
        new(name, ClaudeInstanceKind.Cli, "/home/" + name, "/home/" + name + "/.credentials.json", account, account is null ? null : "org", null);

    private static ClaudeInstance Desktop(string name, string? account) =>
        new(name, ClaudeInstanceKind.Desktop, "/desktop/" + name, null, account, account is null ? null : "org", null);

    private static ClaudeAccountResult Result(bool primary, params ClaudeInstance[] instances) =>
        new(new ClaudeAccount(instances, primary), Offline);

    private static VendorTabViewModel Anthropic()
    {
        var tab = new VendorTabViewModel(VendorId.Anthropic);
        tab.Apply(Offline, DateTimeOffset.UtcNow, 5);
        return tab;
    }

    [Fact]
    public void A_single_instance_shows_no_tabs_and_no_tray_rows()
    {
        var tab = Anthropic();

        tab.ApplyAccounts([Result(true, Cli("claude", null))], DateTimeOffset.UtcNow);

        Assert.False(tab.HasAccountTabs);
        Assert.Empty(tab.AccountTabs);
        Assert.Empty(tab.Accounts);
    }

    [Fact]
    public void Instances_of_the_same_account_are_one_account_and_show_no_tabs()
    {
        var tab = Anthropic();

        tab.ApplyAccounts([Result(true, Cli("claude", "A"), Cli("claude-work", "A"), Desktop("work", "A"))], DateTimeOffset.UtcNow);

        Assert.False(tab.HasAccountTabs);
        Assert.Empty(tab.AccountTabs);
    }

    [Fact]
    public void Nothing_found_shows_no_tabs()
    {
        var tab = Anthropic();

        tab.ApplyAccounts([], DateTimeOffset.UtcNow);

        Assert.False(tab.HasAccountTabs);
        Assert.Empty(tab.AccountTabs);
    }

    [Fact]
    public void Two_accounts_show_a_tab_each_until_one_goes_away()
    {
        var tab = Anthropic();
        var two = new[] { Result(true, Cli("claude", "A")), Result(false, Cli("claude-work", "B"), Desktop("work", "B")) };

        tab.ApplyAccounts(two, DateTimeOffset.UtcNow);
        Assert.True(tab.HasAccountTabs);
        Assert.Equal(["claude", "work"], tab.AccountTabs.Select(t => t.Header));
        tab.SelectedAccountIndex = 1;

        tab.ApplyAccounts([Result(true, Cli("claude", "A"))], DateTimeOffset.UtcNow);
        Assert.False(tab.HasAccountTabs);
        Assert.Empty(tab.AccountTabs);
        Assert.Equal(0, tab.SelectedAccountIndex);

        // A hidden tab strip clears its selection; the tabs come back with the primary account selected.
        tab.SelectedAccountIndex = -1;
        tab.ApplyAccounts(two, DateTimeOffset.UtcNow);
        Assert.True(tab.HasAccountTabs);
        Assert.Equal(0, tab.SelectedAccountIndex);
    }

    [Fact]
    public void Other_vendors_never_show_account_tabs()
    {
        var tab = new VendorTabViewModel(VendorId.Openai);

        Assert.False(tab.HasAccountTabs);
        Assert.Empty(tab.AccountTabs);
    }
}
