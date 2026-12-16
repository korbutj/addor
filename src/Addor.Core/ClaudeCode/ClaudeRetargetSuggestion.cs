using Addor.Core.Configuration;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Suggested target repository, starter prompt, and preferred model level for re-targeting a notification.
/// </summary>
public sealed record ClaudeRetargetSuggestion(
    string? SuggestedRepositoryName,
    string? SuggestedLocalPath,
    string SuggestedPrompt,
    string? Reasoning,
    bool UsedAi,
    string? FallbackReason,
    RetargetModelLevel? SuggestedModelLevel = null);
