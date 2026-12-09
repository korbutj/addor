using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Opens the editable Claude Code re-target preview dialog for a notification.
/// </summary>
public interface IClaudeRetargetDialogService
{
    void ShowRetargetDialog(MentionNotification notification);
}
