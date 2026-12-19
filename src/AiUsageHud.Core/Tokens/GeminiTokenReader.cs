using System.Text.Json;

namespace AiUsageHud.Core.TokenTracking;

/// <summary>Active project tokens. Use GeminiUsageStatsReader.ReadDetails for both dashboard sections.</summary>
public sealed class GeminiTokenReader(string? tmpDir = null)
{
    private readonly GeminiUsageStatsReader _reader = new(tmpDir);

    public ProjectTokenUsage? Read() => _reader.ReadDetails().Tokens;
}

/// <summary>
/// Shared parsing for a Gemini chat line's <c>tokens</c> block. A turn is a top-level
/// <c>type:"gemini"</c> object; <c>input</c> already includes the <c>cached</c> portion
/// (so the non-cache input is <c>input − cached</c>), and <c>thoughts</c>/<c>tool</c>
/// are billed reasoning/tool tokens folded into output.
/// </summary>
public static class GeminiTokens
{
    public static bool TryRead(string line, out string model, out TokenTotals totals)
    {
        model = "";
        totals = default;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("type", out var ty) || ty.GetString() != "gemini") return false;
            if (!root.TryGetProperty("tokens", out var tk) || tk.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                model = m.GetString() ?? "";

            totals = ReadTotals(tk);
            return true;
        }
        catch { return false; }
    }

    internal static TokenTotals ReadTotals(JsonElement tk)
    {
        var cached = Long(tk, "cached");
        return new TokenTotals(Math.Max(Long(tk, "input") - cached, 0),
            Long(tk, "output") + Long(tk, "thoughts") + Long(tk, "tool"), 0, cached);
    }

    private static long Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
