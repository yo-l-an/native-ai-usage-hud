namespace AiUsageHud.Core.Pacing;

/// <summary>
/// Human-readable countdown between two instants. Port of claudebar's
/// <c>countdown()</c>:
/// missing reset → "—", past → "now", ≥1 day → "{d}d {h}h", else "{h}h {mm}m"; a zero hour is dropped ("45m").
/// </summary>
public static class Countdown
{
    public static string Format(DateTimeOffset? reset, DateTimeOffset now)
    {
        if (reset is null) return "—";

        var secs = (long)(reset.Value - now).TotalSeconds;
        if (secs <= 0) return "now";

        var days = secs / 86_400;
        var hours = secs % 86_400 / 3_600;
        var mins = secs % 3_600 / 60;

        // A zero unit is dropped to keep it short: "2d", "45m" rather than "2d 0h", "0h 45m".
        if (days > 0) return hours > 0 ? $"{days}d {hours}h" : $"{days}d";
        return hours > 0 ? $"{hours}h {mins:D2}m" : $"{mins}m";
    }
}
