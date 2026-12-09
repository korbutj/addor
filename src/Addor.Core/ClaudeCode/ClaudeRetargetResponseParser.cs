using System.Text.Json;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Triage;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Parses local LLM JSON responses into <see cref="ClaudeRetargetSuggestion"/> instances.
/// </summary>
public static class ClaudeRetargetResponseParser
{
    public static ClaudeRetargetSuggestion Parse(
        string? rawContent,
        MentionNotification notification,
        IReadOnlyList<RepositoryMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(mappings);

        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI returned an empty response.");
        }

        var stripped = TriageResponseParser.StripThinkBlocks(rawContent);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI returned an empty response.");
        }

        var withoutFences = TriageResponseParser.StripCodeFences(stripped);
        var jsonCandidate = TriageResponseParser.ExtractJsonObject(withoutFences);
        if (jsonCandidate is null)
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI response did not contain a valid JSON object.");
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonCandidate);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ClaudeRetargetFallbackBuilder.BuildFallback(
                    notification,
                    mappings,
                    "Local AI response was not a JSON object.");
            }

            RepositoryMapping? matchedRepo = null;
            if (doc.RootElement.TryGetProperty("repository", out var repoProp) &&
                repoProp.ValueKind == JsonValueKind.String)
            {
                var repoName = repoProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(repoName) &&
                    !string.Equals(repoName, "null", StringComparison.OrdinalIgnoreCase))
                {
                    matchedRepo = mappings.FirstOrDefault(m =>
                        string.Equals(m.Name, repoName, StringComparison.OrdinalIgnoreCase));
                }
            }

            string? promptText = null;
            if (doc.RootElement.TryGetProperty("prompt", out var promptProp) &&
                promptProp.ValueKind == JsonValueKind.String)
            {
                var candidate = promptProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    promptText = candidate;
                }
            }

            string? reasoning = null;
            if (doc.RootElement.TryGetProperty("reasoning", out var reasoningProp) &&
                reasoningProp.ValueKind == JsonValueKind.String)
            {
                var candidate = reasoningProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    reasoning = candidate;
                }
            }

            var finalPrompt = promptText ?? ClaudeRetargetFallbackBuilder.BuildPrompt(notification);

            return new ClaudeRetargetSuggestion(
                SuggestedRepositoryName: matchedRepo?.Name,
                SuggestedLocalPath: matchedRepo?.LocalPath,
                SuggestedPrompt: finalPrompt,
                Reasoning: reasoning,
                UsedAi: true,
                FallbackReason: null);
        }
        catch (JsonException)
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI returned invalid JSON.");
        }
    }
}
