using Addor.Core.Configuration;
using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Optional current-draft and user-instruction context passed when regenerating a re-target suggestion.
/// </summary>
public sealed record ClaudeRetargetRegenerationContext(
    string? ExtraContext,
    string? CurrentRepositoryName = null,
    RetargetModelLevel? CurrentModelLevel = null,
    string? CurrentPrompt = null);

/// <summary>
/// Suggests a target repository and starter prompt for a notification.
/// </summary>
public interface IClaudeRetargetSuggestionService
{
    Task<ClaudeRetargetSuggestion> SuggestAsync(
        MentionNotification notification,
        CancellationToken cancellationToken = default);

    Task<ClaudeRetargetSuggestion> SuggestAsync(
        MentionNotification notification,
        ClaudeRetargetRegenerationContext? regenerationContext,
        CancellationToken cancellationToken = default) =>
        SuggestAsync(notification, cancellationToken);

    Task<ClaudeRetargetSuggestion> SuggestAsync(
        IReadOnlyList<MentionNotification> notifications,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        return SuggestAsync(notifications[0], cancellationToken);
    }

    Task<ClaudeRetargetSuggestion> SuggestAsync(
        IReadOnlyList<MentionNotification> notifications,
        ClaudeRetargetRegenerationContext? regenerationContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        return SuggestAsync(notifications[0], regenerationContext, cancellationToken);
    }
}
