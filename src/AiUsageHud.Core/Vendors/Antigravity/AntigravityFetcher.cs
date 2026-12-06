using System.Diagnostics;
using System.Text;
using AiUsageHud.Core.Abstractions;
using AiUsageHud.Core.Caching;
using AiUsageHud.Core.Errors;
using AiUsageHud.Core.Models;

namespace AiUsageHud.Core.Vendors.Antigravity;

/// <summary>
/// Fetches Antigravity quota by running <c>agy usage --json</c> — a short-lived child process, so
/// nothing stays resident between refreshes and no local-server discovery or token is needed.
/// The result is cached (see <see cref="DefaultTtl"/>) so the 60-second HUD tick rarely spawns it.
/// </summary>
public sealed class AntigravityFetcher : IVendorFetcher
{
    /// <summary>Quota moves slowly (5h / weekly windows); poll the CLI far less than the other vendors.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    private const int MaxOutputBytes = 1024 * 1024;
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private readonly Cache _cache;
    private readonly TimeSpan _ttl;
    private readonly string? _agyPathOverride;

    public AntigravityFetcher(Cache cache, TimeSpan ttl, string? agyPathOverride = null)
    {
        _cache = cache;
        _ttl = ttl;
        _agyPathOverride = string.IsNullOrWhiteSpace(agyPathOverride) ? null : agyPathOverride;
    }

    public VendorId Id => VendorId.Antigravity;

    public async Task<VendorOutcome> FetchAsync(CancellationToken ct = default)
    {
        _cache.EnsureDir();
        using var _lock = _cache.AcquireLock(LockTimeout);

        var fresh = _cache.FreshPayload(_ttl);
        if (fresh is not null)
        {
            try { return Reuse(fresh, stale: false); }
            catch { /* corrupt cache: fall through to a live run */ }
        }

        try
        {
            var json = await RunAgyUsageAsync(ResolveAgy(_agyPathOverride), ct);
            var snap = AntigravityQuotaResponse.Parse(json).ToSnapshot();
            _cache.WritePayload(AntigravityCacheDto.Serialize(snap));
            return new VendorOutcome(snap, false, null, TimeSpan.Zero);
        }
        catch (CredentialsException)
        {
            throw; // agy missing / not signed in: nothing useful to fall back on
        }
        catch (AppException e)
        {
            _cache.MarkStale();
            _cache.WriteLastError(0, e.Message);
            var bytes = _cache.FallbackPayload(Cache.MaxStale);
            if (bytes is null) throw; // keeps the original stack trace
            return Reuse(bytes, stale: true) with { LastError = (0, e.Message) };
        }
    }

    private VendorOutcome Reuse(byte[] bytes, bool stale) =>
        new(AntigravityCacheDto.Deserialize(bytes), stale, _cache.ReadLastError(), _cache.PayloadAge());

    /// <summary>
    /// Absolute path of the <c>agy</c> executable. Resolved here rather than left to the OS so a
    /// stray <c>agy.exe</c> in the working directory can never be picked up.
    /// </summary>
    public static string ResolveAgy(string? overridePath = null, string? pathEnv = null, string? localAppData = null)
    {
        if (overridePath is not null)
        {
            if (File.Exists(overridePath)) return Path.GetFullPath(overridePath);
            throw new CredentialsException($"Antigravity: agy_path '{overridePath}' does not exist.");
        }

        var exe = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        var dirs = new List<string>();
        var la = localAppData ?? Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrEmpty(la)) dirs.Add(Path.Combine(la, "agy", "bin"));
        dirs.AddRange((pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var dir in dirs)
        {
            try
            {
                if (!Path.IsPathRooted(dir)) continue;
                var candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed PATH entry */ }
        }

        throw new CredentialsException(
            "Antigravity: the `agy` CLI was not found. Install it (or set [antigravity] agy_path in config.toml) and sign in once with `agy`.");
    }

    public static ProcessStartInfo UsageStartInfo(string agyPath)
    {
        var psi = new ProcessStartInfo(agyPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("usage");
        psi.ArgumentList.Add("--json");
        // agy checks for updates at most every 15 minutes, from a detached updater that runs
        // `agy --version`. Started from a process with no console, as here, that check flashes a
        // console window. Reading the quota needs no update: agy run by hand still updates itself.
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        return psi;
    }

    private static async Task<byte[]> RunAgyUsageAsync(string agyPath, CancellationToken ct)
    {
        using var proc = new Process { StartInfo = UsageStartInfo(agyPath) };
        try { proc.Start(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new CredentialsException($"Antigravity: cannot start agy: {e.Message}");
        }

        proc.StandardInput.Close(); // never wait on a prompt
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RunTimeout);

        var stderrTask = DrainAsync(proc.StandardError.BaseStream, 16 * 1024, cts.Token);
        try
        {
            var stdout = await DrainAsync(proc.StandardOutput.BaseStream, MaxOutputBytes, cts.Token);
            await proc.WaitForExitAsync(cts.Token);

            if (proc.ExitCode != 0)
            {
                var err = Encoding.UTF8.GetString(await stderrTask).Trim();
                throw new OtherException($"Antigravity: agy usage exited with {proc.ExitCode}" +
                    (err.Length > 0 ? $": {Truncate(err, 200)}" : ""));
            }
            return stdout;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TransportException("Antigravity: agy usage timed out");
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            }
        }
    }

    /// <summary>Read a stream to the end, refusing to buffer more than <paramref name="max"/> bytes.</summary>
    private static async Task<byte[]> DrainAsync(Stream stream, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) throw new SchemaException($"antigravity: agy output exceeds {max} bytes");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];
}
