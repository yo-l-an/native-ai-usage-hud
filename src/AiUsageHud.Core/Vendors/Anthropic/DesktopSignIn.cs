using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiUsageHud.Core.Vendors.Anthropic;

/// <summary>
/// Reads the access token Claude Desktop keeps for a profile, so an account signed in only to Claude Desktop
/// gets live usage. Read only: the token is never refreshed or written back (refreshing would replace
/// Claude Desktop's refresh token and sign it out); when it has expired, Claude Desktop renews it the next
/// time it runs.
///
/// Claude Desktop is an Electron app and stores its sign-ins in <c>config.json</c> under
/// <c>oauth:tokenCacheV2</c>, encrypted the Chromium way ("v10" + payload):
/// <list type="bullet">
/// <item>Windows: AES-256-GCM, with the key in <c>Local State</c> protected by DPAPI for the current user.</item>
/// <item>macOS: AES-128-CBC, with the key derived from the "Claude Safe Storage" Keychain entry (macOS asks
/// once to allow it).</item>
/// </list>
/// The decrypted cache maps <c>acct:&lt;id&gt;:&lt;organization&gt;:&lt;id&gt;:&lt;url&gt;:&lt;scopes&gt;</c> to
/// <c>{token, expiresAt, subscriptionType, rateLimitTier, …}</c>. The format is undocumented: anything
/// unexpected reads as "no token", and the account keeps the figures Claude Desktop recorded.
/// Decrypts only when the profile's files change; the token is kept in memory, never on disk.
/// </summary>
public sealed class DesktopSignIn
{
    private static readonly byte[] V10 = "v10"u8.ToArray();
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _macKey;

    /// <summary>The newest unexpired token of the organization that can read usage, or null.</summary>
    public OauthCreds? Read(string profileDir, string? organization)
    {
        var config = Path.Combine(profileDir, "config.json");
        var localState = Path.Combine(profileDir, "Local State");
        var stamp = (Ticks(config), Ticks(localState));
        lock (_gate)
        {
            if (!_entries.TryGetValue(profileDir, out var entry) || entry.Stamp != stamp)
            {
                entry = new Entry(stamp, Decrypt(config, localState, organization));
                _entries[profileDir] = entry;
            }
            return entry.Creds is { } c && c.ExpiresAtMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ? c : null;
        }
    }

    private OauthCreds? Decrypt(string config, string localState, string? organization)
    {
        byte[]? plain = null;
        try
        {
            if (ReadString(config, "oauth:tokenCacheV2") is not { } encoded) return null;
            var blob = Convert.FromBase64String(encoded);
            if (blob.Length < V10.Length + 16 || !blob.AsSpan(0, 3).SequenceEqual(V10)) return null;
            plain = OperatingSystem.IsWindows() ? DecryptWindows(blob, localState)
                : OperatingSystem.IsMacOS() ? DecryptMac(blob)
                : null;
            return plain is null ? null : Choose(plain, organization);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException
                                      or CryptographicException or JsonException or InvalidOperationException
                                      or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The entry a usage request can use: user:profile scope, this organization, latest expiry.</summary>
    public static OauthCreds? Choose(ReadOnlySpan<byte> cacheJson, string? organization)
    {
        using var doc = JsonDocument.Parse(cacheJson.ToArray());
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        OauthCreds? best = null;
        foreach (var entry in doc.RootElement.EnumerateObject())
        {
            var parts = entry.Name.Split(':');
            if (!entry.Name.Contains("user:profile", StringComparison.Ordinal)) continue;
            if (organization is not null && (parts.Length < 3 || parts[2] != organization)) continue;
            if (entry.Value.ValueKind != JsonValueKind.Object) continue;
            var token = Str(entry.Value, "token");
            var expires = entry.Value.TryGetProperty("expiresAt", out var e) && e.TryGetDouble(out var ms) ? (long)ms : 0;
            if (string.IsNullOrEmpty(token) || expires <= now || (best is not null && expires <= best.ExpiresAtMs)) continue;
            best = new OauthCreds
            {
                AccessToken = token,
                ExpiresAtMs = expires,
                SubscriptionType = Str(entry.Value, "subscriptionType") ?? "",
                RateLimitTier = Str(entry.Value, "rateLimitTier") ?? "",
            };
        }
        return best;
    }

    private static byte[]? DecryptWindows(byte[] blob, string localState)
    {
        var wrapped = Convert.FromBase64String(ReadNestedString(localState, "os_crypt", "encrypted_key") ?? "");
        if (wrapped.Length <= 5 || Encoding.ASCII.GetString(wrapped, 0, 5) != "DPAPI") return null;
        var key = Dpapi.Unprotect(wrapped.AsSpan(5));
        try
        {
            const int nonceLength = 12, tagLength = 16;
            var cipher = blob.AsSpan(3 + nonceLength, blob.Length - 3 - nonceLength - tagLength);
            var plain = new byte[cipher.Length];
            using var gcm = new AesGcm(key, tagLength);
            gcm.Decrypt(blob.AsSpan(3, nonceLength), cipher, blob.AsSpan(blob.Length - tagLength), plain);
            return plain;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private byte[]? DecryptMac(byte[] blob)
    {
        // Kept for the session: a Keychain read asks the user, and the key is the same for every profile.
        _macKey ??= MacKey();
        if (_macKey is null) return null;
        using var aes = Aes.Create();
        aes.Key = _macKey;
        return aes.DecryptCbc(blob.AsSpan(3), "                "u8, PaddingMode.PKCS7);
    }

    private static byte[]? MacKey()
    {
        using var security = Process.Start(new ProcessStartInfo("/usr/bin/security", ["find-generic-password", "-w", "-s", "Claude Safe Storage"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });
        if (security is null) return null;
        var password = security.StandardOutput.ReadToEnd().TrimEnd('\n');
        security.WaitForExit();
        if (security.ExitCode != 0 || password.Length == 0) return null;
        // Chromium's fixed parameters for macOS safe storage.
        return Rfc2898DeriveBytes.Pbkdf2(password, "saltysalt"u8, 1003, HashAlgorithmName.SHA1, 16);
    }

    private static string? ReadString(string path, string name)
    {
        var fields = new StringFields(null, [Encoding.UTF8.GetBytes(name)]);
        JsonStream.Read(path, ref fields);
        return fields.First;
    }

    private static string? ReadNestedString(string path, string container, string name)
    {
        var fields = new StringFields(Encoding.UTF8.GetBytes(container), [Encoding.UTF8.GetBytes(name)]);
        JsonStream.Read(path, ref fields);
        return fields.First;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Ticks(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private sealed record Entry((long Config, long LocalState) Stamp, OauthCreds? Creds);

    /// <summary>DPAPI for the current user, the protection Chromium puts on its key on Windows.</summary>
    private static class Dpapi
    {
        public static byte[] Unprotect(ReadOnlySpan<byte> data)
        {
            var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
            try
            {
                Marshal.Copy(data.ToArray(), 0, input.Data, data.Length);
                if (CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output) == 0)
                    throw new CryptographicException(Marshal.GetLastPInvokeError());
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally
                {
                    ZeroAndFree(output);
                }
            }
            finally { Marshal.FreeHGlobal(input.Data); }
        }

        private static void ZeroAndFree(Blob blob)
        {
            Marshal.Copy(new byte[blob.Size], 0, blob.Data, blob.Size);
            LocalFree(blob.Data);
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern int CryptUnprotectData(ref Blob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [StructLayout(LayoutKind.Sequential)]
        private struct Blob
        {
            public int Size;
            public IntPtr Data;
        }
    }
}
