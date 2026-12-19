using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace AiUsageHud.Core.TokenTracking;

/// <summary>One scan supplies both the active project's tokens and the all-history dashboard.</summary>
internal sealed class TranscriptReader(string root, Func<string, TranscriptStats> create)
{
    private readonly Dictionary<string, TranscriptStats> _cache = new();

    public (ProjectTokenUsage? Tokens, VendorUsageStats? Dashboard) Read(CancellationToken cancellationToken)
    {
        lock (_cache)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileInfo[] files;
            try { files = new DirectoryInfo(root).GetFiles("*.jsonl", SearchOption.AllDirectories); }
            catch (DirectoryNotFoundException) { _cache.Clear(); return default; }
            catch (IOException) { return default; }
            catch (UnauthorizedAccessException) { return default; }

            var seen = new HashSet<string>(files.Length);
            var history = new List<TranscriptStats>(files.Length);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                seen.Add(file.FullName);
                try
                {
                    if (!_cache.TryGetValue(file.FullName, out var stats)
                        || stats.Length != file.Length || stats.Mtime != file.LastWriteTimeUtc)
                    {
                        // A cancelled or failed append must never leave a partially updated cache.
                        _cache.Remove(file.FullName);
                        stats = ReadLines(file, stats, cancellationToken);
                        _cache[file.FullName] = stats;
                    }
                    history.Add(stats);
                }
                catch (IOException) { } // Rotated or locked. Retry on the next refresh.
                catch (UnauthorizedAccessException) { }
            }
            foreach (var path in _cache.Keys)
                if (!seen.Contains(path)) _cache.Remove(path);

            return history.Count == 0 ? default : Aggregate(history);
        }
    }

    private static (ProjectTokenUsage, VendorUsageStats) Aggregate(List<TranscriptStats> history)
    {
        // A future timestamp must not pin the active project or its main session.
        var now = DateTime.UtcNow;
        TranscriptStats? Latest(IEnumerable<TranscriptStats> candidates) =>
            candidates.MaxBy(s => (s.Mtime <= now, s.Mtime));
        var active = Latest(history)!;
        var project = history.Where(active.SameProject);
        var session = Latest(project.Where(s => s.MainSession)) ?? active;

        var total = default(TokenTotals);
        var models = new Dictionary<string, TokenTotals>();
        foreach (var s in project)
        {
            total += s.Total;
            foreach (var (model, usage) in s.ModelTokens)
                models[model] = models.GetValueOrDefault(model) + usage;
        }
        var tokens = new ProjectTokenUsage(active.TokenProject, session.Total, total,
            models.Select(kv => new ModelTokens(kv.Key, kv.Value))
                .OrderByDescending(m => m.Totals.NonCache).ToList());

        long messages = 0, nonCache = 0;
        var days = new Dictionary<DateOnly, int>();
        var hours = new int[24];
        var counts = new Dictionary<string, int>();
        var sessions = new HashSet<string>();
        foreach (var s in history)
        {
            messages += s.Messages;
            nonCache += s.DashboardTokens;
            foreach (var (day, n) in s.Days) days[day] = days.GetValueOrDefault(day) + n;
            for (var h = 0; h < 24; h++) hours[h] += s.Hours[h];
            foreach (var (model, n) in s.Models) counts[model] = counts.GetValueOrDefault(model) + n;
            sessions.UnionWith(s.Sessions);
        }
        var dashboard = new VendorUsageStats(active.Project,
            sessions.Count > 0 ? sessions.Count : history.Count, messages, nonCache, days.Count,
            UsageDayStats.CurrentStreak(days.Keys), UsageDayStats.LongestStreak(days.Keys),
            messages > 0 ? Array.IndexOf(hours, hours.Max()) : null,
            counts.Count > 0 ? ModelNames.Friendly(counts.MaxBy(kv => kv.Value).Key) : null,
            UsageDayStats.BuildHeatmap(days));
        return (tokens, dashboard);
    }

    // Parse directly from UTF-8. Only a record crossing the buffer boundary needs copying.
    private TranscriptStats ReadLines(FileInfo file, TranscriptStats? previous, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var length = stream.Length;
        var boundary = Boundary(stream, length);
        var stats = previous;
        if (stats?.Boundary is { } stamp && length > stats.Length
            && file.LastWriteTimeUtc >= stats.Mtime && Boundary(stream, stats.Length) == stamp)
            stream.Position = stats.Length;
        else
            stats = create(Path.GetRelativePath(root, file.FullName));

        stats.Length = length;
        stats.Mtime = file.LastWriteTimeUtc;
        stats.Boundary = boundary;
        var rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var buffer = rented;
            int pending = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = length - stream.Position;
                var read = stream.Read(buffer.AsSpan(pending, (int)Math.Min(remaining, buffer.Length - pending)));
                if (read == 0 && remaining > 0) throw new EndOfStreamException();
                var end = pending + read;
                if (read == 0)
                {
                    if (pending > 0) stats.Parse(buffer.AsMemory(0, pending));
                    break;
                }

                int start = 0, search = pending;
                while (search < end)
                {
                    var i = buffer.AsSpan(search, end - search).IndexOf((byte)'\n');
                    if (i < 0) break;
                    var newline = search + i;
                    stats.Parse(buffer.AsMemory(start, newline - start));
                    start = search = newline + 1;
                }
                pending = end - start;
                if (pending == buffer.Length && stream.Position < length)
                    Array.Resize(ref buffer, checked(buffer.Length * 2));
                else if (start > 0)
                {
                    // Reuse moderately large buffers within this file, release outliers promptly.
                    var next = buffer.Length > 1024 * 1024 && pending < rented.Length ? rented : buffer;
                    buffer.AsSpan(start, pending).CopyTo(next);
                    buffer = next;
                }
            }
            stats.Finish();
            return stats;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    // JSONL writers normally append. Check the header and the old end to detect rotation
    // or rewrites, storing only a fingerprint. Always reparse an unterminated last record.
    private static int? Boundary(FileStream stream, long length)
    {
        if (length == 0) return null;
        Span<byte> sample = stackalloc byte[4096];
        var hash = new HashCode();
        if (length > sample.Length)
        {
            stream.ReadExactly(sample);
            hash.AddBytes(sample);
            stream.Position = length - sample.Length;
        }
        else sample = sample[..(int)length];
        stream.ReadExactly(sample);
        stream.Position = 0;
        if (sample[^1] != '\n') return null;
        hash.AddBytes(sample);
        return hash.ToHashCode();
    }
}

internal abstract class TranscriptStats
{
    public int? Boundary;
    public long Length;
    public DateTime Mtime;
    public string Project = "";
    public virtual string TokenProject => Project;
    public bool MainSession = true;
    public virtual bool SameProject(TranscriptStats other) => Project == other.Project;

    public TokenTotals Total;
    public readonly Dictionary<string, TokenTotals> ModelTokens = new();
    public virtual long DashboardTokens => Total.NonCache;
    public long Messages;
    public readonly Dictionary<DateOnly, int> Days = new();
    public readonly int[] Hours = new int[24];
    public readonly Dictionary<string, int> Models = new();
    public readonly HashSet<string> Sessions = new();

    public void Parse(ReadOnlyMemory<byte> line)
    {
        if (line.Span.StartsWith("\uFEFF"u8)) line = line[3..];
        if (line.IsEmpty || !Relevant(line.Span)) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) Record(doc.RootElement);
        }
        catch (JsonException) { } // A writer may still be completing the final line.
        catch (FormatException) { }
        catch (InvalidOperationException) { }
    }

    protected virtual bool Relevant(ReadOnlySpan<byte> line) => true;
    protected abstract void Record(JsonElement root);
    public virtual void Finish() { }

    protected void Message(JsonElement root, string? model = null)
    {
        Messages++;
        if (!string.IsNullOrEmpty(model)) Models[model] = Models.GetValueOrDefault(model) + 1;
        if (root.TryGetProperty("timestamp"u8, out var ts) && ts.ValueKind == JsonValueKind.String)
        {
            DateTime local;
            if (ts.TryGetDateTime(out var utc) && utc.Kind == DateTimeKind.Utc)
                local = utc.ToLocalTime();
            else if (DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when))
                local = when.LocalDateTime;
            else return;
            var day = DateOnly.FromDateTime(local);
            Days[day] = Days.GetValueOrDefault(day) + 1;
            Hours[local.Hour]++;
        }
    }

    protected void AddTokens(string? model, TokenTotals usage)
    {
        Total += usage;
        if (!string.IsNullOrEmpty(model))
            ModelTokens[model] = ModelTokens.GetValueOrDefault(model) + usage;
    }

    protected static string? Text(JsonElement obj, ReadOnlySpan<byte> key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    protected static long Long(JsonElement obj, ReadOnlySpan<byte> key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
