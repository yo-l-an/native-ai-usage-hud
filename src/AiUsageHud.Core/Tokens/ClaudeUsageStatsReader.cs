using System.Text.Json;

namespace AiUsageHud.Core.TokenTracking;

public sealed class ClaudeUsageStatsReader(string? projectsDir = null)
{
    public static int HeatmapDays => UsageDayStats.HeatmapDays;

    private readonly TranscriptReader _reader = new(
        projectsDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude", "projects"), path => new Session(path));

    public VendorUsageStats? Read() => ReadDetails().Dashboard;

    public (ProjectTokenUsage? Tokens, VendorUsageStats? Dashboard) ReadDetails(
        CancellationToken cancellationToken = default) => _reader.Read(cancellationToken);

    private sealed class Session : TranscriptStats
    {
        private long _nonCache;
        public override long DashboardTokens => _nonCache;

        public Session(string path)
        {
            var parts = path.Split(Path.DirectorySeparatorChar);
            Project = parts[0];
            MainSession = parts.Length == 2; // Nested subagents contribute only to the project.
        }

        protected override void Record(JsonElement root)
        {
            if (!root.TryGetProperty("type"u8, out var type)) return;
            if (Text(root, "sessionId"u8) is { } id) Sessions.Add(id);
            if (type.ValueKind != JsonValueKind.String) return;
            if (type.ValueEquals("user"u8))
            {
                Message(root);
                return;
            }
            if (!type.ValueEquals("assistant"u8)) return;

            var hasMessage = root.TryGetProperty("message"u8, out var msg)
                && msg.ValueKind == JsonValueKind.Object;
            var model = hasMessage ? Text(msg, "model"u8) : null;
            if (model == "<synthetic>") model = null;
            Message(root, model);
            if (!hasMessage || !msg.TryGetProperty("usage"u8, out var usage)
                || usage.ValueKind != JsonValueKind.Object) return;

            var input = Long(usage, "input_tokens"u8);
            var output = Long(usage, "output_tokens"u8);
            // The dashboard counts every assistant turn, the project only real models.
            _nonCache += input + output;
            if (!string.IsNullOrEmpty(model))
                AddTokens(model, new TokenTotals(input, output,
                    Long(usage, "cache_creation_input_tokens"u8), Long(usage, "cache_read_input_tokens"u8)));
        }
    }
}
