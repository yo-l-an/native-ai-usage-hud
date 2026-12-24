using System.IO.Enumeration;
using System.Text;

namespace AiUsageHud.Core.Vendors.Anthropic;

public enum ClaudeInstanceKind
{
    /// <summary>A Claude Code profile: <c>~/.claude</c> or another <c>~/.&lt;name&gt;</c> with its own sign-in.</summary>
    Cli,
    /// <summary>A Claude Desktop profile: the default data folder or one under <c>~/.claude-instances</c>.</summary>
    Desktop,
}

/// <summary>One Claude profile found on this machine.</summary>
/// <param name="Name">Command or profile name: "claude", "claude-work", "desktop", "work".</param>
/// <param name="CredentialsPath">Claude Code OAuth credentials; null for Desktop profiles, whose sign-in stays encrypted.</param>
public sealed record ClaudeInstance(
    string Name,
    ClaudeInstanceKind Kind,
    string Dir,
    string? CredentialsPath,
    string? AccountUuid,
    string? OrgUuid,
    string? Email);

/// <summary>Session and weekly utilization from Claude Desktop's <c>plan-usage-history.json</c>. It has no reset times.</summary>
public sealed record DesktopUsageSample(DateTimeOffset At, int SessionPct, int WeeklyPct);

/// <summary>
/// Instances signed in to the same account and organization share one quota, so they are one account.
/// The primary account holds the default <c>~/.claude</c> profile, which the Anthropic tab already shows.
/// </summary>
/// <param name="Sample">Set only for an account no Claude Code profile can fetch: what Claude Desktop recorded.</param>
public sealed record ClaudeAccount(IReadOnlyList<ClaudeInstance> Instances, bool IsPrimary, DesktopUsageSample? Sample = null)
{
    public string? Email => Instances.Select(i => i.Email).FirstOrDefault(e => !string.IsNullOrEmpty(e));

    /// <summary>A Claude Code profile with credentials: the only way to fetch live usage and reset times.</summary>
    public ClaudeInstance? Cli => Instances.FirstOrDefault(i => i.Kind == ClaudeInstanceKind.Cli && i.CredentialsPath is not null);
}

/// <summary>
/// Finds every Claude Code and Claude Desktop profile and merges those signed in to the same account.
///
/// Built to run every refresh at near-zero cost:
/// <list type="bullet">
/// <item>A scan is file metadata only. Files are read when their timestamp or size changes, and then streamed
/// through a small buffer up to the property needed.</item>
/// <item>An account can only change with a sign-in, so <c>.claude.json</c>, which Claude Code rewrites all the time,
/// is read when the credentials file changes, not when it does.</item>
/// <item>With a single profile there is nothing to merge, so no account is read at all.</item>
/// <item>While nothing changed, <see cref="Scan"/> returns the same list instance, so callers can skip their work by
/// reference.</item>
/// </list>
/// </summary>
public sealed class ClaudeAccountScanner
{
    public const string DefaultName = "claude";
    public const string DefaultDesktopName = "desktop";

    private static readonly byte[] ClaudeAiOauth = "claudeAiOauth"u8.ToArray();
    private static readonly byte[] OauthAccount = "oauthAccount"u8.ToArray();
    private static readonly byte[][] CliKeys = ["accountUuid"u8.ToArray(), "organizationUuid"u8.ToArray(), "emailAddress"u8.ToArray()];
    private static readonly byte[][] DesktopKeys = ["lastKnownAccountUuid"u8.ToArray(), "lastActiveOrgUuid"u8.ToArray()];
    private static readonly StringComparer PathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private static readonly EnumerationOptions DirectoryOptions = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    private readonly object _gate = new();
    private readonly string _home;
    private readonly string _defaultDir;
    private readonly string _primaryCredentials;
    private readonly string _primaryDir;
    private readonly string _primaryConfig;
    private readonly string _desktopRoot;
    private readonly IReadOnlyList<string> _desktopDefaults;

    private readonly Dictionary<string, Identity> _identities = new(PathComparer);
    // Home folders without a credentials file, by name, with the folder's timestamp when seen.
    private readonly Dictionary<string, long> _withoutCredentials = new(PathComparer);
    private readonly Dictionary<string, long>.AlternateLookup<ReadOnlySpan<char>> _withoutCredentialsByName;
    private readonly FileSystemEnumerable<(string Path, long Ticks)>.FindPredicate _isNewProfileCandidate;
    private readonly Dictionary<string, SampleEntry> _samples = new(PathComparer);
    private readonly List<Candidate> _found = new(4);
    private ClaudeInstance[] _instances = [];
    private IReadOnlyList<ClaudeAccount> _grouped = [];
    private IReadOnlyList<ClaudeAccount> _accounts = [];

    public ClaudeAccountScanner(string home, string primaryCredentialsPath, IEnumerable<string> desktopDefaultDirs, string desktopProfilesRoot)
    {
        _home = home;
        _defaultDir = Path.Combine(home, ".claude");
        _primaryCredentials = Path.GetFullPath(primaryCredentialsPath);
        _primaryDir = Path.GetDirectoryName(_primaryCredentials) ?? _defaultDir;
        // The default profile keeps its account in ~/.claude.json, outside its folder.
        _primaryConfig = SamePath(_primaryDir, _defaultDir) ? Path.Combine(home, ".claude.json") : Path.Combine(_primaryDir, ".claude.json");
        _desktopRoot = desktopProfilesRoot;
        _desktopDefaults = desktopDefaultDirs.ToArray();
        _withoutCredentialsByName = _withoutCredentials.GetAlternateLookup<ReadOnlySpan<char>>();
        // Creating a credentials file touches its folder, so an untouched folder without one still has none:
        // skipped inside the listing, before any path string exists for it.
        _isNewProfileCandidate = (ref FileSystemEntry e) =>
            e.IsDirectory && e.FileName.Length > 1 && e.FileName[0] == '.'
            && !(_withoutCredentialsByName.TryGetValue(e.FileName, out var seen) && seen == e.LastWriteTimeUtc.UtcTicks);
    }

    public static ClaudeAccountScanner ForCurrentUser(string primaryCredentialsPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new ClaudeAccountScanner(home, primaryCredentialsPath, DefaultDesktopDirs(home), Path.Combine(home, ".claude-instances"));
    }

    /// <summary>Every account, primary first. The same instance as last time while nothing changed.</summary>
    public IReadOnlyList<ClaudeAccount> Scan()
    {
        lock (_gate)
        {
            _found.Clear();
            _found.Add(new Candidate(DefaultName, ClaudeInstanceKind.Cli, _primaryDir, _primaryCredentials, null));
            LocateCliProfiles();
            LocateDesktopProfiles();
            // Accounts only matter for merging: a lone profile needs no file read.
            if (_found.Count > 1)
                _found[0] = _found[0] with { Id = ResolveCli(_primaryDir, _primaryCredentials, _primaryConfig, isPrimary: true) };

            if (!SameAsLast())
            {
                _instances = _found.Select(c => new ClaudeInstance(c.Name, c.Kind, c.Dir, c.Credentials, c.Id?.Account, c.Id?.Org, c.Id?.Email)).ToArray();
                _grouped = Group(_instances);
                _accounts = [];
            }
            _accounts = WithSamples(_grouped, _accounts);
            return _accounts;
        }
    }

    /// <summary>Merge instances by account and organization. The primary account comes first.</summary>
    public static IReadOnlyList<ClaudeAccount> Group(IReadOnlyList<ClaudeInstance> instances)
    {
        if (instances.Count == 1) return [new ClaudeAccount(instances, instances[0].Name == DefaultName)];
        var groups = new List<(string Key, List<ClaudeInstance> Members)>();
        foreach (var instance in instances)
        {
            // An instance with no known account cannot be matched with any other.
            var key = instance.AccountUuid is { Length: > 0 } account
                ? account + "/" + instance.OrgUuid
                : "?" + instance.Kind + ":" + instance.Dir;
            var group = groups.FindIndex(g => g.Key == key);
            if (group >= 0) groups[group].Members.Add(instance);
            else groups.Add((key, [instance]));
        }
        return groups
            .Select(g => new ClaudeAccount(g.Members, g.Members.Exists(i => i.Kind == ClaudeInstanceKind.Cli && i.Name == DefaultName)))
            .OrderByDescending(a => a.IsPrimary)
            .ToArray();
    }

    private void LocateCliProfiles()
    {
        // Names and timestamps straight from the directory listing: no extra file system call per folder.
        var dotDirs = new FileSystemEnumerable<(string Path, long Ticks)>(_home,
            static (ref FileSystemEntry e) => (e.ToFullPath(), e.LastWriteTimeUtc.UtcTicks), DirectoryOptions)
        {
            ShouldIncludePredicate = _isNewProfileCandidate,
        };
        try
        {
            foreach (var (dir, ticks) in dotDirs)
                AddCliProfile(dir, ticks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _found.Sort(1, _found.Count - 1, CandidateOrder.Instance);
    }

    private void AddCliProfile(string dir, long ticks)
    {
        if (SamePath(dir, _primaryDir) || SamePath(dir, _defaultDir)) return;
        var credentials = Path.Combine(dir, ".credentials.json");
        if (!File.Exists(credentials))
        {
            _withoutCredentials[Path.GetFileName(dir)] = ticks;
            return;
        }
        _withoutCredentials.Remove(Path.GetFileName(dir));
        var id = ResolveCli(dir, credentials, Path.Combine(dir, ".claude.json"), isPrimary: false);
        if (id.Valid)
            _found.Add(new Candidate(Path.GetFileName(dir).TrimStart('.'), ClaudeInstanceKind.Cli, dir, credentials, id));
    }

    private void LocateDesktopProfiles()
    {
        foreach (var dir in _desktopDefaults)
            AddDesktop(dir, DefaultDesktopName);
        var start = _found.Count;
        try
        {
            if (Directory.Exists(_desktopRoot))
                foreach (var dir in Directory.EnumerateDirectories(_desktopRoot, "*", DirectoryOptions))
                    AddDesktop(dir, Path.GetFileName(dir));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _found.Sort(start, _found.Count - start, CandidateOrder.Instance);
    }

    private void AddDesktop(string dir, string name)
    {
        var config = Path.Combine(dir, "config.json");
        var stamp = Stamp.Of(config);
        if (!stamp.Exists) return;
        foreach (var c in _found)
            if (SamePath(c.Dir, dir)) return;
        if (!_identities.TryGetValue(dir, out var id) || id.Source != stamp)
        {
            var fields = new StringFields(null, DesktopKeys);
            JsonStream.Read(config, ref fields);
            id = new Identity(stamp, default, true, true, fields.First, fields.Second, null);
            _identities[dir] = id;
        }
        _found.Add(new Candidate(name, ClaudeInstanceKind.Desktop, dir, null, id));
    }

    private Identity ResolveCli(string dir, string credentials, string config, bool isPrimary)
    {
        var source = Stamp.Of(credentials);
        _identities.TryGetValue(dir, out var known);
        var sameSignIn = known is not null && known.Source == source;
        if (sameSignIn && known!.Settled) return known;

        var configStamp = Stamp.Of(config);
        if (sameSignIn && configStamp == known!.Config) return known;

        var valid = isPrimary || (sameSignIn ? known!.Valid : ProbeCredentials(credentials));
        string? account = null, org = null, email = null;
        if (valid)
        {
            var fields = new StringFields(OauthAccount, CliKeys);
            JsonStream.Read(config, ref fields);
            (account, org, email) = (fields.First, fields.Second, fields.Third);
        }
        // Claude Code records the account after it signs in: once .claude.json is newer than the
        // credentials, the account read from it is final until the next sign-in.
        var settled = configStamp.Exists && configStamp.Ticks >= source.Ticks;
        known = new Identity(source, configStamp, settled, valid, account, org, email);
        _identities[dir] = known;
        return known;
    }

    private static bool ProbeCredentials(string path)
    {
        var probe = new HasObject(ClaudeAiOauth);
        return JsonStream.Read(path, ref probe) && probe.Found;
    }

    private bool SameAsLast()
    {
        if (_found.Count != _instances.Length) return false;
        for (var i = 0; i < _found.Count; i++)
        {
            var (c, last) = (_found[i], _instances[i]);
            if (c.Name != last.Name || c.Kind != last.Kind || c.Dir != last.Dir || c.Credentials != last.CredentialsPath
                || c.Id?.Account != last.AccountUuid || c.Id?.Org != last.OrgUuid || c.Id?.Email != last.Email)
                return false;
        }
        return true;
    }

    /// <summary>Attach Claude Desktop's own record to accounts no Claude Code profile can fetch.</summary>
    private IReadOnlyList<ClaudeAccount> WithSamples(IReadOnlyList<ClaudeAccount> grouped, IReadOnlyList<ClaudeAccount> last)
    {
        // `last` is empty after the instances changed, else the result of the same grouping.
        var baseline = last.Count == grouped.Count ? last : grouped;
        ClaudeAccount[]? updated = null;
        for (var i = 0; i < grouped.Count; i++)
        {
            var account = grouped[i];
            DesktopUsageSample? sample = null;
            if (account.Cli is null)
                foreach (var instance in account.Instances)
                    if (instance.Kind == ClaudeInstanceKind.Desktop && ReadSample(instance) is { } s && (sample is null || s.At > sample.At))
                        sample = s;
            if (ReferenceEquals(baseline[i].Instances, account.Instances) && baseline[i].Sample == sample) continue;
            updated ??= baseline.ToArray();
            updated[i] = account with { Sample = sample };
        }
        return updated ?? baseline;
    }

    private DesktopUsageSample? ReadSample(ClaudeInstance instance)
    {
        var path = Path.Combine(instance.Dir, "plan-usage-history.json");
        var stamp = Stamp.Of(path);
        if (!stamp.Exists) return null;
        if (_samples.TryGetValue(path, out var known) && known.Stamp == stamp && known.Org == instance.OrgUuid) return known.Sample;

        var newest = new NewestSample(instance.OrgUuid is { } org ? Encoding.UTF8.GetBytes(org) : null);
        JsonStream.Read(path, ref newest);
        var sample = newest.Found
            ? new DesktopUsageSample(DateTimeOffset.FromUnixTimeMilliseconds(newest.BestT), newest.BestFh, newest.BestSd)
            : null;
        _samples[path] = new SampleEntry(stamp, instance.OrgUuid, sample);
        return sample;
    }

    private static IEnumerable<string> DefaultDesktopDirs(string home)
    {
        if (OperatingSystem.IsMacOS())
            return [Path.Combine(home, "Library", "Application Support", "Claude")];
        if (!OperatingSystem.IsWindows())
            return [Path.Combine(home, ".config", "Claude")];
        var dirs = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude") };
        // The Microsoft Store build redirects its data into its package folder. Packages holds hundreds of
        // folders, so it is listed once, when the app starts.
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        try
        {
            if (Directory.Exists(packages))
                dirs.AddRange(Directory.EnumerateDirectories(packages, "Claude_*", DirectoryOptions)
                    .Select(p => Path.Combine(p, "LocalCache", "Roaming", "Claude")));
        }
        catch (IOException) { }
        return dirs;
    }

    private static bool SamePath(string a, string b) =>
        PathComparer.Equals(a.TrimEnd(Path.DirectorySeparatorChar), b.TrimEnd(Path.DirectorySeparatorChar));

    /// <summary>
    /// A file's last write time: while it is unchanged, so is what was read from it. NTFS, APFS and ext4 keep
    /// sub-microsecond times, so the time alone tells writes apart, and reading it allocates nothing.
    /// </summary>
    private readonly record struct Stamp(long Ticks)
    {
        // What the file system reports for a missing file.
        private static readonly long Missing = DateTime.FromFileTimeUtc(0).Ticks;

        public bool Exists => Ticks > Missing;

        public static Stamp Of(string path)
        {
            try { return new Stamp(File.GetLastWriteTimeUtc(path).Ticks); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return default; }
        }
    }

    /// <param name="Source">The credentials file (Claude Code) or <c>config.json</c> (Claude Desktop) it was read for.</param>
    /// <param name="Settled">The account cannot change until <paramref name="Source"/> does.</param>
    /// <param name="Valid">The credentials file holds a Claude sign-in.</param>
    private sealed record Identity(Stamp Source, Stamp Config, bool Settled, bool Valid, string? Account, string? Org, string? Email);

    private sealed record SampleEntry(Stamp Stamp, string? Org, DesktopUsageSample? Sample);

    private readonly record struct Candidate(string Name, ClaudeInstanceKind Kind, string Dir, string? Credentials, Identity? Id);

    private sealed class CandidateOrder : IComparer<Candidate>
    {
        public static readonly CandidateOrder Instance = new();
        public int Compare(Candidate x, Candidate y) => StringComparer.OrdinalIgnoreCase.Compare(x.Dir, y.Dir);
    }
}
