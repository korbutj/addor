using System.Text;
using Addor.Core.Configuration;
using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Deterministic fallback builder for Claude Code re-target suggestions when local AI is unavailable.
/// </summary>
public static class ClaudeRetargetFallbackBuilder
{
    public static ClaudeRetargetSuggestion BuildFallback(
        MentionNotification notification,
        IReadOnlyList<RepositoryMapping> mappings,
        string? fallbackReason,
        string? reasoning = null)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(mappings);

        var matched = MatchRepositoryByProject(notification.Project, mappings);
        var prompt = BuildPrompt(notification);

        return new ClaudeRetargetSuggestion(
            SuggestedRepositoryName: matched?.Name,
            SuggestedLocalPath: matched?.LocalPath,
            SuggestedPrompt: prompt,
            Reasoning: reasoning,
            UsedAi: false,
            FallbackReason: fallbackReason);
    }

    public static RepositoryMapping? MatchRepositoryByProject(
        string? project,
        IReadOnlyList<RepositoryMapping> mappings)
    {
        if (string.IsNullOrWhiteSpace(project) || mappings.Count == 0)
        {
            return null;
        }

        var trimmedProject = project.Trim();
        RepositoryMapping? matched = null;
        foreach (var mapping in mappings)
        {
            if (string.Equals(mapping.Name, trimmedProject, StringComparison.OrdinalIgnoreCase))
            {
                if (matched is not null)
                {
                    return null;
                }

                matched = mapping;
            }
        }

        return matched;
    }

    public static string BuildPrompt(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var sb = new StringBuilder();
        var itemRef = $"{notification.SourceLabel} #{notification.ItemId}";
        sb.AppendLine($"Please investigate and address {itemRef}: {notification.Title}");

        if (!string.IsNullOrWhiteSpace(notification.Project))
        {
            sb.AppendLine($"Project: {notification.Project.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(notification.AuthorDisplayName))
        {
            sb.AppendLine($"Author: {notification.AuthorDisplayName.Trim()}");
        }

        var body = !string.IsNullOrWhiteSpace(notification.FullMessage)
            ? notification.FullMessage.Trim()
            : notification.Snippet.Trim();
        if (!string.IsNullOrWhiteSpace(body))
        {
            sb.AppendLine();
            sb.AppendLine("Context:");
            sb.AppendLine(body);
        }

        if (!string.IsNullOrWhiteSpace(notification.DeepLinkUrl))
        {
            sb.AppendLine();
            sb.AppendLine($"Reference URL: {notification.DeepLinkUrl.Trim()}");
        }

        return sb.ToString().TrimEnd();
    }
}
