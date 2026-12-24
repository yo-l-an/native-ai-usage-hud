using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AiUsageHud.Core.Caching;
using AiUsageHud.Core.Errors;
using AiUsageHud.Core.Tests.Support;
using AiUsageHud.Core.Vendors.Anthropic;
using Xunit;

namespace AiUsageHud.Core.Tests;

public sealed class DesktopSignInTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("desktop-signin-test").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static long In(TimeSpan t) => DateTimeOffset.UtcNow.Add(t).ToUnixTimeMilliseconds();

    private static string Cache(long soon, long later, long past) => $$"""
        {
          "acct:id1:ORG:id2:https://claude.ai:user:inference": {"token":"no-profile-scope","expiresAt":{{later + 1000}}},
          "acct:id1:OTHER:id2:https://claude.ai:user:inference:user:profile": {"token":"other-org","expiresAt":{{later + 1000}}},
          "acct:id1:ORG:id2:https://claude.ai:user:inference:user:profile": {"token":"expired","expiresAt":{{past}}},
          "acct:id1:ORG:id2:https://claude.ai:user:profile": {"token":"soon","expiresAt":{{soon}}},
          "acct:id1:ORG:id2:https://claude.ai:user:inference:user:file_upload:user:profile": {"token":"later","expiresAt":{{later}},"subscriptionType":"max","rateLimitTier":"default_claude_max_5x"}
        }
        """;

    [Fact]
    public void Chooses_the_latest_unexpired_token_of_the_organization_that_can_read_usage()
    {
        var json = Cache(In(TimeSpan.FromHours(1)), In(TimeSpan.FromDays(20)), In(TimeSpan.FromHours(-1)));

        var creds = DesktopSignIn.Choose(Encoding.UTF8.GetBytes(json), "ORG");

        Assert.Equal("later", creds?.AccessToken);
        Assert.Equal("Max 5x", creds?.PlanLabel());
    }

    [Fact]
    public void Has_no_token_when_every_usable_one_expired()
    {
        var past = In(TimeSpan.FromHours(-1));
        var json = Cache(past, past, past).Replace("no-profile-scope\",\"expiresAt\":" + (past + 1000), "x\",\"expiresAt\":0");

        Assert.Null(DesktopSignIn.Choose(Encoding.UTF8.GetBytes(json), "ORG"));
    }

    [Fact]
    public void Decrypts_a_windows_profile_the_way_chromium_encrypts_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(Path.Combine(_root, "Local State"),
            "{\"os_crypt\":{\"encrypted_key\":\"" + Convert.ToBase64String([.. "DPAPI"u8, .. Protect(key)]) + "\"}}");
        var plain = Encoding.UTF8.GetBytes(Cache(In(TimeSpan.FromHours(1)), In(TimeSpan.FromDays(20)), In(TimeSpan.FromHours(-1))));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, plain, cipher, tag);
        var blob = Convert.ToBase64String([.. "v10"u8, .. nonce, .. cipher, .. tag]);
        File.WriteAllText(Path.Combine(_root, "config.json"), "{\"locale\":\"en\",\"oauth:tokenCacheV2\":\"" + blob + "\",\"lastActiveOrgUuid\":\"ORG\"}");
        var signIn = new DesktopSignIn();

        var creds = signIn.Read(_root, "ORG");

        Assert.Equal("later", creds?.AccessToken);
        Assert.Same(creds, signIn.Read(_root, "ORG"));   // decrypted again only when the files change
    }

    [Fact]
    public async Task A_read_only_sign_in_is_used_as_is_and_never_refreshed()
    {
        var cache = new Cache(Path.Combine(_root, "cache"));
        var handler = new FakeHttpHandler()
            .On("/api/oauth/usage", HttpStatusCode.OK, """{"five_hour":{"utilization":10,"resets_at":"2026-05-23T17:30:00Z"},"seven_day":{"utilization":42,"resets_at":"2026-05-30T12:00:00Z"}}""")
            .On("/v1/oauth/token", HttpStatusCode.OK, """{"access_token":"new","refresh_token":"new","expires_in":3600}""");
        var creds = new OauthCreds { AccessToken = "desktop", ExpiresAtMs = In(TimeSpan.FromDays(1)), SubscriptionType = "pro" };
        var fetcher = new AnthropicFetcher(handler.Client(), () => creds, cache, TimeSpan.Zero, "https://fake.local/api/oauth/usage");

        var outcome = await fetcher.FetchAsync();
        Assert.Equal(10, ((Core.Models.AnthropicSnapshot)outcome.Snapshot).Session.UtilizationPct);
        Assert.Equal("Bearer desktop", handler.Requests.Single().Headers.GetValues("Authorization").Single());

        // Expired: no refresh request, only the cached figures.
        creds.ExpiresAtMs = In(TimeSpan.FromHours(-1));
        File.SetLastWriteTimeUtc(cache.PayloadPath, DateTime.UtcNow.AddMinutes(-5));
        var stale = await new AnthropicFetcher(handler.Client(), () => creds, cache, TimeSpan.FromSeconds(1), "https://fake.local/api/oauth/usage").FetchAsync();
        Assert.True(stale.Stale);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/token"));
        Assert.Single(handler.Requests);
    }

    private static byte[] Protect(byte[] data)
    {
        var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, input.Data, data.Length);
        try
        {
            if (CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output) == 0)
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            LocalFree(output.Data);
            return result;
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern int CryptProtectData(ref Blob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }
}
