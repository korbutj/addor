namespace Addor.Core.Tray;

/// <summary>
/// Manages the Windows system tray icon, status states, snooze lifecycle, and context menu actions.
/// </summary>
public interface ITrayController : IDisposable
{
    TrayStatus CurrentStatus { get; }

    DateTimeOffset? SnoozeUntil { get; }

    string TooltipText { get; }

    int UnreadCount => 0;

    bool IsInitialized { get; }

    event EventHandler<TrayActionEventArgs>? ActionRequested;

    event EventHandler? CheckNowRequested;

    event EventHandler? RecentMentionsRequested;

    event EventHandler? NotificationWorkspaceRequested { add { } remove { } }

    event EventHandler? SettingsRequested;

    event EventHandler? RunAzLoginRequested;

    event EventHandler? OpenLogsRequested;

    event EventHandler? ExitRequested;

    event EventHandler<TrayStatusChangedEventArgs>? StatusChanged;

    event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged;

    void Initialize();

    void SetStatus(TrayStatus status, string? detail = null);

    void SetUnreadCount(int unreadCount) { }

    void Snooze(SnoozePreset preset);

    void SnoozeUntilTime(DateTimeOffset until);

    void ResumeFromSnooze();

    void ShowWarningAlert(string title, string message, TrayAction? clickAction = null);

    void SetAzLoginActionState(bool enabled, string? label = null);
}
