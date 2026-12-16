using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Opens the editable Claude Code re-target preview dialog for a notification.
/// </summary>
public interface IClaudeRetargetDialogService
{
    void ShowRetargetDialog(MentionNotification notification);

    void ShowRetargetDialog(IReadOnlyList<MentionNotification> notifications)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        ShowRetargetDialog(notifications[0]);
    }
}
