using AiUsageHud.Core;
using AiUsageHud.Core.Abstractions;
using AiUsageHud.Core.Models;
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

        Assert.Equal(
            $"Session 12% {SectionBuilder.ResetClock(sessionReset)} (45m) · Week 4% {SectionBuilder.ResetClock(weekReset)} (6d 2h)",
            tab.TrayLine);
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

        Assert.Equal("Session 12% · Week 4%", tab.TrayLine);
    }
}
