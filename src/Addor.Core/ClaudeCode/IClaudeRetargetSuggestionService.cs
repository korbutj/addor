using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Suggests a target repository and starter prompt for a notification.
/// </summary>
public interface IClaudeRetargetSuggestionService
{
    Task<ClaudeRetargetSuggestion> SuggestAsync(
        MentionNotification notification,
        CancellationToken cancellationToken = default);
}
