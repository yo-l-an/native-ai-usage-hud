using AiUsageHud.Core;
using AiUsageHud.Core.Abstractions;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.Pacing;
using AiUsageHud.Presentation.ViewModels;

namespace AiUsageHud.Core.Tests;

public class TrayLineTests
{
    [Fact]
    public void ShowsSessionAndWeekWithResetClockAndCountdown()
    {
        var now = DateTimeOffset.UtcNow;
        var sessionReset = now.AddMinutes(45);
        var weekReset = now.AddDays(6).AddHours(2);
        var snap = new AntigravitySnapshot("Antigravity", "",
            new UsageWindow(12, sessionReset, TimeSpan.FromHours(5)),
            new UsageWindow(4, weekReset, TimeSpan.FromDays(7)), null, null);

        var tab = new VendorTabViewModel(VendorId.Antigravity);
        tab.Apply(new TabResult.Ready(new VendorOutcome(snap, false, null, null), now), now, 5);

        Assert.Collection(tab.TrayParts,
            p =>
            {
                Assert.Equal($"12% {SectionBuilder.ResetClock(sessionReset)} (45m)", p.Text);
                Assert.Equal(PaceSeverity.Low, p.Severity);
            },
            p =>
            {
                Assert.Equal($"4% {SectionBuilder.ResetClock(weekReset)} (6d 2h)", p.Text);
                Assert.Equal(PaceSeverity.Low, p.Severity);
            });
    }

    [Fact]
    public void OmitsClockWhenThereIsNoReset()
    {
        var now = DateTimeOffset.UtcNow;
        var snap = new AntigravitySnapshot("Antigravity", "",
            new UsageWindow(12, null, TimeSpan.FromHours(5)),
            new UsageWindow(4, null, TimeSpan.FromDays(7)), null, null);

        var tab = new VendorTabViewModel(VendorId.Antigravity);
        tab.Apply(new TabResult.Ready(new VendorOutcome(snap, false, null, null), now), now, 5);

        Assert.Equal("12% · 4%", tab.TrayLine);
    }

    [Fact]
    public void EachColumnGetsItsOwnSeverity()
    {
        var now = DateTimeOffset.UtcNow;
        var snap = new AntigravitySnapshot("Antigravity", "",
            new UsageWindow(80, null, TimeSpan.FromHours(5)),
            new UsageWindow(95, null, TimeSpan.FromDays(7)), null, null);

        var tab = new VendorTabViewModel(VendorId.Antigravity);
        tab.Apply(new TabResult.Ready(new VendorOutcome(snap, false, null, null), now), now, 5);

        Assert.Equal([PaceSeverity.Mid, PaceSeverity.Critical], tab.TrayParts.Select(p => p.Severity));
    }
}
