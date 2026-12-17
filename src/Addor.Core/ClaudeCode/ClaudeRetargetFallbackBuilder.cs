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

        var matched = MatchRepositoryByProject(notification.RepositoryName, mappings)
            ?? MatchRepositoryByProject(notification.Project, mappings);
        var prompt = BuildPrompt(notification);

        return new ClaudeRetargetSuggestion(
            SuggestedRepositoryName: matched?.Name,
            SuggestedLocalPath: matched?.LocalPath,
            SuggestedPrompt: prompt,
            Reasoning: reasoning,
            UsedAi: false,
            FallbackReason: fallbackReason,
            SuggestedModelLevel: null);
    }

    public static ClaudeRetargetSuggestion BuildFallback(
        IReadOnlyList<MentionNotification> notifications,
        IReadOnlyList<RepositoryMapping> mappings,
        string? fallbackReason,
        string? reasoning = null)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        ArgumentNullException.ThrowIfNull(mappings);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        if (notifications.Count == 1)
        {
            return BuildFallback(notifications[0], mappings, fallbackReason, reasoning);
        }

        var repositoryName = FindFirstRepositoryName(notifications);
        var project = FindFirstProject(notifications);
        var matched = MatchRepositoryByProject(repositoryName, mappings)
            ?? MatchRepositoryByProject(project, mappings);
        var prompt = BuildPrompt(notifications);

        return new ClaudeRetargetSuggestion(
            SuggestedRepositoryName: matched?.Name,
            SuggestedLocalPath: matched?.LocalPath,
            SuggestedPrompt: prompt,
            Reasoning: reasoning,
            UsedAi: false,
            FallbackReason: fallbackReason,
            SuggestedModelLevel: null);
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

    public static string BuildPrompt(IReadOnlyList<MentionNotification> notifications)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        if (notifications.Count == 1)
        {
            return BuildPrompt(notifications[0]);
        }

        var primary = notifications[0];
        var sb = new StringBuilder();
        var itemRef = $"{primary.SourceLabel} #{primary.ItemId}: {primary.Title}";
        sb.AppendLine($"Please investigate and address the following {notifications.Count} items for {itemRef}:");

        var project = FindFirstProject(notifications);
        if (!string.IsNullOrWhiteSpace(project))
        {
            sb.AppendLine($"Project: {project.Trim()}");
        }

        sb.AppendLine();
        for (var i = 0; i < notifications.Count; i++)
        {
            var item = notifications[i];
            var priorityTag = item.Priority != NotificationPriority.Unknown ? $"[{item.Priority}] " : string.Empty;
            var author = string.IsNullOrWhiteSpace(item.AuthorDisplayName) ? "Unknown" : item.AuthorDisplayName.Trim();
            var body = !string.IsNullOrWhiteSpace(item.FullMessage)
                ? item.FullMessage.Trim()
                : (item.Snippet ?? string.Empty).Trim();

            sb.Append($"{i + 1}. {priorityTag}{author}");
            if (!string.IsNullOrWhiteSpace(body))
            {
                sb.Append($": {body}");
            }

            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(item.DeepLinkUrl))
            {
                sb.AppendLine($"   URL: {item.DeepLinkUrl.Trim()}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    internal static string? FindFirstProject(IReadOnlyList<MentionNotification> notifications) =>
        notifications
            .Select(n => n.Project)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));

    internal static string? FindFirstRepositoryName(IReadOnlyList<MentionNotification> notifications) =>
        notifications
            .Select(n => n.RepositoryName)
            .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
}
