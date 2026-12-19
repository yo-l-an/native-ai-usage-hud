using System.Text.Json;

namespace AiUsageHud.Core.TokenTracking;

public sealed class GeminiUsageStatsReader(string? tmpDir = null)
{
    public static int HeatmapDays => UsageDayStats.HeatmapDays;

    private readonly TranscriptReader _reader = new(
        tmpDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "tmp"), path => new Session(path));

    public VendorUsageStats? Read() => ReadDetails().Dashboard;

    public (ProjectTokenUsage? Tokens, VendorUsageStats? Dashboard) ReadDetails(
        CancellationToken cancellationToken = default) => _reader.Read(cancellationToken);

    private sealed class Session : TranscriptStats
    {
        public Session(string path)
        {
            var parts = path.Split(Path.DirectorySeparatorChar);
            Project = parts[0];
            MainSession = parts.Length == 3 && parts[1] == "chats";
        }

        protected override void Record(JsonElement root)
        {
            if (Sessions.Count == 0 && Text(root, "sessionId"u8) is { Length: > 0 } id)
                Sessions.Add(id);
            switch (Text(root, "type"u8))
            {
                case "user":
                    Message(root);
                    break;
                case "gemini":
                    var model = Text(root, "model"u8);
                    Message(root, model);
                    if (root.TryGetProperty("tokens"u8, out var tk) && tk.ValueKind == JsonValueKind.Object)
                        AddTokens(model, GeminiTokens.ReadTotals(tk));
                    break;
            }
        }
    }
}
