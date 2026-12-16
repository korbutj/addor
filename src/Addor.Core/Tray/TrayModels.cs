namespace Addor.Core.Tray;

/// <summary>
/// Represents the operational state reflected by the system tray icon and tooltip.
/// </summary>
public enum TrayStatus
{
    Healthy,
    Polling,
    Paused,
    AuthExpired,
    Degraded
}

/// <summary>
/// User-initiated actions triggered from the system tray icon or context menu.
/// </summary>
public enum TrayAction
{
    CheckNow,
    RecentMentions,
    NotificationWorkspace,
    Settings,
    RunAzLogin,
    OpenLogs,
    Exit
}

/// <summary>
/// Predefined snooze durations available from the tray Snooze submenu.
/// </summary>
public enum SnoozePreset
{
    FifteenMinutes,
    OneHour,
    UntilTomorrow
}

/// <summary>
/// Event arguments describing a tray status transition.
/// </summary>
public sealed class TrayStatusChangedEventArgs(
    TrayStatus previousStatus,
    TrayStatus currentStatus,
    DateTimeOffset? snoozeUntil) : EventArgs
{
    public TrayStatus PreviousStatus { get; } = previousStatus;

    public TrayStatus CurrentStatus { get; } = currentStatus;

    public DateTimeOffset? SnoozeUntil { get; } = snoozeUntil;
}

/// <summary>
/// Event arguments describing a user action invoked from the system tray.
/// </summary>
public sealed class TrayActionEventArgs(TrayAction action) : EventArgs
{
    public TrayAction Action { get; } = action;
}

/// <summary>
/// Event arguments describing a change to snooze state.
/// </summary>
public sealed class SnoozeChangedEventArgs(bool isSnoozed, DateTimeOffset? snoozeUntil) : EventArgs
{
    public bool IsSnoozed { get; } = isSnoozed;

    public DateTimeOffset? SnoozeUntil { get; } = snoozeUntil;
}
