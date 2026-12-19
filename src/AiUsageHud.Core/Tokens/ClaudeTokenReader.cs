namespace AiUsageHud.Core.TokenTracking;

/// <summary>Active project tokens. Use ClaudeUsageStatsReader.ReadDetails for both dashboard sections.</summary>
public sealed class ClaudeTokenReader(string? projectsDir = null)
{
    private readonly ClaudeUsageStatsReader _reader = new(projectsDir);

    public ProjectTokenUsage? Read() => _reader.ReadDetails().Tokens;
}
