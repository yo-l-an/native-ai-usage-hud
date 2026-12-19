using System.Text.Json;

namespace AiUsageHud.Core.TokenTracking;

public sealed class CodexUsageStatsReader(string? sessionsDir = null)
{
    public static int HeatmapDays => UsageDayStats.HeatmapDays;

    private readonly TranscriptReader _reader = new(
        sessionsDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex", "sessions"), _ => new Rollout());

    public VendorUsageStats? Read() => ReadDetails().Dashboard;

    public (ProjectTokenUsage? Tokens, VendorUsageStats? Dashboard) ReadDetails(
        CancellationToken cancellationToken = default) => _reader.Read(cancellationToken);

    private sealed class Rollout : TranscriptStats
    {
        private string? _cwd, _model;
        private TokenTotals _last;

        public override string TokenProject => string.IsNullOrEmpty(_cwd) ? "Codex session" : _cwd;

        public override bool SameProject(TranscriptStats other) =>
            this == other || (!string.IsNullOrEmpty(_cwd)
                && string.Equals(_cwd, ((Rollout)other)._cwd, StringComparison.OrdinalIgnoreCase));

        protected override bool Relevant(ReadOnlySpan<byte> line) =>
            line.IndexOf("event_msg"u8) >= 0 || line.IndexOf("turn_context"u8) >= 0
            || line.IndexOf("session_meta"u8) >= 0 || line.IndexOf("token_count"u8) >= 0;

        protected override void Record(JsonElement root)
        {
            if (!root.TryGetProperty("payload"u8, out var payload)
                || payload.ValueKind != JsonValueKind.Object) return;
            switch (Text(root, "type"u8))
            {
                case "session_meta":
                    if (Sessions.Count == 0 && Text(payload, "id"u8) is { Length: > 0 } id)
                        Sessions.Add(id);
                    _cwd ??= Text(payload, "cwd"u8);
                    return;
                case "turn_context":
                    if (Text(payload, "model"u8) is { Length: > 0 } model) _model = model;
                    _cwd ??= Text(payload, "cwd"u8);
                    return;
            }

            switch (Text(payload, "type"u8))
            {
                case "user_message":
                    Message(root);
                    break;
                case "agent_message":
                    Message(root, _model);
                    break;
                case "token_count":
                    if (payload.TryGetProperty("info"u8, out var info) && info.ValueKind == JsonValueKind.Object
                        && info.TryGetProperty("total_token_usage"u8, out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        var input = Long(u, "input_tokens"u8);
                        var cached = Long(u, "cached_input_tokens"u8);
                        _last = new TokenTotals(Math.Max(input - cached, 0), Long(u, "output_tokens"u8), 0, cached);
                    }
                    break;
            }
        }

        public override void Finish()
        {
            Project = string.IsNullOrEmpty(_cwd) ? "Codex" : _cwd;
            // Each snapshot is cumulative for the session. Attribute the last to its final model.
            Total = default;
            ModelTokens.Clear();
            AddTokens(_model, _last);
        }
    }
}
