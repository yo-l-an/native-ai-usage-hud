using System.Text;
using AiUsageHud.Core.Errors;
using AiUsageHud.Core.Models;
using AiUsageHud.Core.Vendors.Antigravity;

namespace AiUsageHud.Core.Tests;

public class AntigravityTests
{
    /// <summary>Wraps bucket groups in the envelope <c>agy usage --json</c> prints.</summary>
    private static byte[] Usage(string groupsJson) => Encoding.UTF8.GetBytes(
        "{\"status\":\"SUCCESS\",\"command\":{\"name\":\"usage\",\"data\":{\"groups\":" + groupsJson + "}}}");

    private const string RealShape = """
        [
          { "name": "Gemini Models", "buckets": [
            { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.92, "reset_time": "2026-12-09T18:25:52Z" },
            { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.57, "reset_time": "2026-12-02T23:25:52Z" } ] },
          { "name": "Claude and GPT models", "buckets": [
            { "id": "3p-weekly", "window": "weekly", "remaining_fraction": 1, "reset_time": "1970-01-01T00:00:00Z" },
            { "id": "3p-5h", "window": "5h", "remaining_fraction": 0.25, "reset_time": "1970-01-01T00:00:00Z" } ] }
        ]
        """;

    [Fact]
    public void ParsesAgyUsageOutput()
    {
        var snap = AntigravityQuotaResponse.Parse(Usage(RealShape)).ToSnapshot();

        Assert.Equal("Antigravity", snap.Plan);
        Assert.Equal(43, snap.Session.UtilizationPct);
        Assert.Equal(TimeSpan.FromHours(5), snap.Session.WindowDuration);
        Assert.NotNull(snap.Session.ResetsAt);
        Assert.Equal(8, snap.Weekly.UtilizationPct);
        Assert.Equal(TimeSpan.FromDays(7), snap.Weekly.WindowDuration);

        Assert.Equal(75, snap.ThirdPartySession!.Value.UtilizationPct);
        Assert.Equal(0, snap.ThirdPartyWeekly!.Value.UtilizationPct);
    }

    [Fact]
    public void EpochResetTimeMeansNoScheduledReset()
    {
        var snap = AntigravityQuotaResponse.Parse(Usage(RealShape)).ToSnapshot();
        Assert.Null(snap.ThirdPartySession!.Value.ResetsAt);
        Assert.Null(snap.ThirdPartyWeekly!.Value.ResetsAt);
    }

    [Fact]
    public void ParsesWithoutThirdParty()
    {
        var snap = AntigravityQuotaResponse.Parse(Usage("""
            [ { "name": "Gemini", "buckets": [
              { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.5 },
              { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.8 } ] } ]
            """)).ToSnapshot();
        Assert.Equal(50, snap.Session.UtilizationPct);
        Assert.Equal(20, snap.Weekly.UtilizationPct);
        Assert.Null(snap.ThirdPartySession);
        Assert.Null(snap.ThirdPartyWeekly);
    }

    [Fact]
    public void ThrowsOnMissingGeminiBuckets() =>
        Assert.Throws<OtherException>(() => AntigravityQuotaResponse.Parse(Usage("""
            [ { "name": "Gemini", "buckets": [ { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.5 } ] } ]
            """)).ToSnapshot());

    [Fact]
    public void ThrowsWhenEnvelopeHasNoGroups() =>
        Assert.Throws<OtherException>(() => AntigravityQuotaResponse.Parse("{}"u8.ToArray()).ToSnapshot());

    [Fact]
    public void ThrowsOnInvalidRemainingFraction() =>
        Assert.Throws<SchemaException>(() => AntigravityQuotaResponse.Parse(Usage("""
            [ { "name": "Gemini", "buckets": [
              { "id": "gemini-5h", "window": "5h", "remaining_fraction": 1.5 },
              { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.5 } ] } ]
            """)).ToSnapshot());

    [Fact]
    public void ThrowsOnDuplicateBucket() =>
        Assert.Throws<SchemaException>(() => AntigravityQuotaResponse.Parse(Usage("""
            [ { "name": "Gemini", "buckets": [
              { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.5 },
              { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.4 },
              { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.5 } ] } ]
            """)).ToSnapshot());

    [Fact]
    public void CacheDtoRoundtripsSnapshot()
    {
        var original = new AntigravitySnapshot(
            "Antigravity", "",
            new UsageWindow(40, DateTimeOffset.UtcNow.AddHours(2), TimeSpan.FromHours(5)),
            new UsageWindow(15, DateTimeOffset.UtcNow.AddDays(5), TimeSpan.FromDays(7)),
            new UsageWindow(70, null, TimeSpan.FromHours(5)),
            new UsageWindow(5, null, TimeSpan.FromDays(7)));

        var restored = AntigravityCacheDto.Deserialize(AntigravityCacheDto.Serialize(original));

        Assert.Equal(original.Session.UtilizationPct, restored.Session.UtilizationPct);
        Assert.Equal(original.Weekly.UtilizationPct, restored.Weekly.UtilizationPct);
        Assert.Equal(70, restored.ThirdPartySession?.UtilizationPct);
    }

    [Fact]
    public void ResolveAgyPrefersLocalAppDataThenPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "agy-test-" + Guid.NewGuid().ToString("N"));
        var exe = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        var local = Path.Combine(root, "local", "agy", "bin");
        var onPath = Path.Combine(root, "path");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(onPath);
        try
        {
            File.WriteAllBytes(Path.Combine(onPath, exe), []);
            Assert.Equal(Path.Combine(onPath, exe),
                AntigravityFetcher.ResolveAgy(null, onPath, Path.Combine(root, "local")));

            File.WriteAllBytes(Path.Combine(local, exe), []);
            Assert.Equal(Path.Combine(local, exe),
                AntigravityFetcher.ResolveAgy(null, onPath, Path.Combine(root, "local")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ResolveAgyIgnoresRelativePathEntriesAndReportsMissing()
    {
        Assert.Throws<CredentialsException>(() =>
            AntigravityFetcher.ResolveAgy(null, "." + Path.PathSeparator + "bin", Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid())));
        Assert.Throws<CredentialsException>(() => AntigravityFetcher.ResolveAgy("/definitely/not/here/agy"));
    }

    [Fact]
    public void UsageRunSkipsAgysUpdateCheckWithoutAWindow()
    {
        var psi = AntigravityFetcher.UsageStartInfo("agy");
        Assert.Equal(["usage", "--json"], psi.ArgumentList);
        Assert.True(psi.CreateNoWindow);
        Assert.Equal("true", psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
    }
}
