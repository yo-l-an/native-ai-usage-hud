namespace AiUsageHud.Core.TokenTracking;

/// <summary>Active project tokens. Use CodexUsageStatsReader.ReadDetails for both dashboard sections.</summary>
public sealed class CodexTokenReader(string? sessionsDir = null)
{
    private readonly CodexUsageStatsReader _reader = new(sessionsDir);

    public ProjectTokenUsage? Read() => _reader.ReadDetails().Tokens;
}
