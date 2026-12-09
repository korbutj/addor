namespace Addor.Core.ClaudeCode;

/// <summary>
/// Suggested target repository and starter prompt for re-targeting a notification to Claude Code.
/// </summary>
public sealed record ClaudeRetargetSuggestion(
    string? SuggestedRepositoryName,
    string? SuggestedLocalPath,
    string SuggestedPrompt,
    string? Reasoning,
    bool UsedAi,
    string? FallbackReason);
