namespace Addor.Core.Notifications;

/// <summary>
/// Abstraction over the full-size Notification Workspace window for lifecycle and layout testability.
/// </summary>
public interface INotificationWorkspaceWindowHandle
{
    event EventHandler? Closed;

    void ApplyBounds(WorkspaceWindowBounds bounds, bool isMaximized);

    WorkspaceWindowState CaptureState();

    void ShowAndActivate();

    void Close();
}

/// <summary>
/// Controls the single-instance full-size Notification Workspace window.
/// </summary>
public interface INotificationWorkspaceService : IDisposable
{
    bool IsOpen { get; }

    void ShowOrActivate(MentionHistoryFilter? initialFilter = null, string? mentionId = null);

    void Close();
}
