using System.Windows.Forms;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class TrayControllerTests
{
    [Fact]
    public void Initialize_CreatesVisibleNotifyIconAndExpectedMenuStructure()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);

        controller.Initialize();
        controller.Initialize(); // Idempotent

        Assert.True(controller.IsInitialized);
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
        Assert.Equal("Addor - Healthy", controller.TooltipText);

        var notifyIcon = controller.NotifyIcon;
        Assert.NotNull(notifyIcon);
        Assert.True(notifyIcon.Visible);
        Assert.NotNull(notifyIcon.Icon);
        Assert.Equal("Addor - Healthy", notifyIcon.Text);

        var menu = controller.ContextMenu;
        Assert.NotNull(menu);
        var menuItems = menu.Items.OfType<ToolStripMenuItem>().ToList();
        Assert.Equal(
            ["CheckNow", "RecentMentions", "NotificationWorkspace", "Snooze", "Settings", "RunAzLogin", "OpenLogs", "Exit"],
            menuItems.Select(x => x.Name ?? string.Empty).ToArray());

        var snoozeMenu = menuItems.Single(x => x.Name == "Snooze");
        var snoozeItems = snoozeMenu.DropDownItems.OfType<ToolStripMenuItem>().ToList();
        Assert.Equal(
            ["Snooze15m", "Snooze1h", "SnoozeUntilTomorrow", "SnoozeResume"],
            snoozeItems.Select(x => x.Name ?? string.Empty).ToArray());

        var resumeItem = snoozeItems.Single(x => x.Name == "SnoozeResume");
        Assert.False(resumeItem.Enabled);
    }

    [Fact]
    public void SetStatus_TransitionsUpdateDistinctIconsTooltipAndEventsImmediately()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var statusEvents = new List<TrayStatusChangedEventArgs>();
        controller.StatusChanged += (_, e) => statusEvents.Add(e);

        var healthyIcon = controller.NotifyIcon!.Icon;

        controller.SetStatus(TrayStatus.Polling);
        var pollingIcon = controller.NotifyIcon.Icon;
        Assert.Equal(TrayStatus.Polling, controller.CurrentStatus);
        Assert.Equal("Addor - Checking for mentions...", controller.NotifyIcon.Text);
        Assert.NotSame(healthyIcon, pollingIcon);

        controller.SetStatus(TrayStatus.Paused);
        var pausedIcon = controller.NotifyIcon.Icon;
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);
        Assert.Equal("Addor - Paused", controller.NotifyIcon.Text);
        Assert.NotSame(pollingIcon, pausedIcon);

        controller.SetStatus(TrayStatus.AuthExpired);
        var authExpiredIcon = controller.NotifyIcon.Icon;
        Assert.Equal(TrayStatus.AuthExpired, controller.CurrentStatus);
        Assert.Equal("Addor - Azure CLI sign-in required", controller.NotifyIcon.Text);
        Assert.NotSame(pausedIcon, authExpiredIcon);

        controller.SetStatus(TrayStatus.Healthy);
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
        Assert.Equal("Addor - Healthy", controller.NotifyIcon.Text);
        Assert.Same(healthyIcon, controller.NotifyIcon.Icon);

        Assert.Equal(4, statusEvents.Count);
        Assert.Equal(TrayStatus.Healthy, statusEvents[0].PreviousStatus);
        Assert.Equal(TrayStatus.Polling, statusEvents[0].CurrentStatus);
        Assert.Equal(TrayStatus.AuthExpired, statusEvents[2].CurrentStatus);
        Assert.Equal(TrayStatus.Healthy, statusEvents[3].CurrentStatus);
    }

    [Fact]
    public void TooltipFormatter_ClampsLongDetailsAndFormatsSameDayVsNextDaySnooze()
    {
        var tz = TimeZoneInfo.Utc;
        var now = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);

        var longTooltip = TrayTooltipFormatter.Format(
            TrayStatus.Healthy,
            snoozeUntil: null,
            tz,
            now,
            detail: new string('x', 120));

        Assert.Equal(TrayTooltipFormatter.MaxTooltipLength, longTooltip.Length);
        Assert.EndsWith("...", longTooltip);

        var sameDay = TrayTooltipFormatter.Format(
            TrayStatus.Paused,
            now.AddMinutes(45),
            tz,
            now);
        Assert.Equal("Addor - Paused (until 15:15)", sameDay);

        var nextDay = TrayTooltipFormatter.Format(
            TrayStatus.Paused,
            new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero),
            tz,
            now);
        Assert.Equal("Addor - Paused (until Dec 8 09:00)", nextDay);
    }

    [Theory]
    [InlineData(SnoozePreset.FifteenMinutes, 15)]
    [InlineData(SnoozePreset.OneHour, 60)]
    public void Snooze_FifteenMinutesAndOneHour_EntersPausedAndAutoResumesOnExpiry(SnoozePreset preset, int expectedMinutes)
    {
        var start = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var snoozeEvents = new List<SnoozeChangedEventArgs>();
        controller.SnoozeChanged += (_, e) => snoozeEvents.Add(e);

        controller.Snooze(preset);

        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);
        Assert.Equal(start.AddMinutes(expectedMinutes), controller.SnoozeUntil);
        Assert.True(FindMenuItem(controller.ContextMenu!, "SnoozeResume").Enabled);
        Assert.Contains("until", controller.NotifyIcon!.Text, StringComparison.Ordinal);

        // Not expired yet
        timeProvider.Advance(TimeSpan.FromMinutes(expectedMinutes - 1));
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);

        // Expires now
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
        Assert.Null(controller.SnoozeUntil);
        Assert.False(FindMenuItem(controller.ContextMenu!, "SnoozeResume").Enabled);
        Assert.Equal("Addor - Healthy", controller.NotifyIcon.Text);

        Assert.Equal(2, snoozeEvents.Count);
        Assert.True(snoozeEvents[0].IsSnoozed);
        Assert.False(snoozeEvents[1].IsSnoozed);
    }

    [Fact]
    public void Snooze_UntilTomorrow_ComputesNextLocalMorningAndAutoResumes()
    {
        var start = new DateTimeOffset(2026, 12, 7, 22, 15, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        controller.Snooze(SnoozePreset.UntilTomorrow);

        var expectedTarget = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);
        Assert.Equal(expectedTarget, controller.SnoozeUntil);
        Assert.Equal("Addor - Paused (until Dec 8 09:00)", controller.NotifyIcon!.Text);

        timeProvider.Advance(expectedTarget - start);
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
        Assert.Null(controller.SnoozeUntil);
    }

    [Fact]
    public void Snooze_FromAuthExpired_AutoResumesBackToAuthExpired()
    {
        var start = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        controller.SetStatus(TrayStatus.AuthExpired);
        controller.Snooze(SnoozePreset.FifteenMinutes);
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);

        timeProvider.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(TrayStatus.AuthExpired, controller.CurrentStatus);
        Assert.Equal("Addor - Azure CLI sign-in required", controller.NotifyIcon!.Text);
    }

    [Fact]
    public void ResumeFromSnooze_CancelsPendingTimerAndRestoresStatusImmediately()
    {
        var start = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        controller.Snooze(SnoozePreset.OneHour);
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);

        controller.ResumeFromSnooze();
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
        Assert.Null(controller.SnoozeUntil);
        Assert.False(FindMenuItem(controller.ContextMenu!, "SnoozeResume").Enabled);

        // Advancing past original snooze expiry should remain Healthy with no stray transitions
        var statusChangeCountAfterResume = 0;
        controller.StatusChanged += (_, _) => statusChangeCountAfterResume++;
        timeProvider.Advance(TimeSpan.FromHours(2));
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
        Assert.Equal(0, statusChangeCountAfterResume);
    }

    [Fact]
    public void ContextMenuActions_InvokeAllExpectedHandlers()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var actions = new List<TrayAction>();
        var checkNowCount = 0;
        var recentMentionsCount = 0;
        var notificationWorkspaceCount = 0;
        var settingsCount = 0;
        var runAzLoginCount = 0;
        var openLogsCount = 0;
        var exitCount = 0;

        controller.ActionRequested += (_, e) => actions.Add(e.Action);
        controller.CheckNowRequested += (_, _) => checkNowCount++;
        controller.RecentMentionsRequested += (_, _) => recentMentionsCount++;
        controller.NotificationWorkspaceRequested += (_, _) => notificationWorkspaceCount++;
        controller.SettingsRequested += (_, _) => settingsCount++;
        controller.RunAzLoginRequested += (_, _) => runAzLoginCount++;
        controller.OpenLogsRequested += (_, _) => openLogsCount++;
        controller.ExitRequested += (_, _) => exitCount++;

        var menu = controller.ContextMenu!;
        FindMenuItem(menu, "CheckNow").PerformClick();
        FindMenuItem(menu, "RecentMentions").PerformClick();
        FindMenuItem(menu, "NotificationWorkspace").PerformClick();
        FindMenuItem(menu, "Settings").PerformClick();
        FindMenuItem(menu, "RunAzLogin").PerformClick();
        FindMenuItem(menu, "OpenLogs").PerformClick();
        FindMenuItem(menu, "Exit").PerformClick();

        Assert.Equal(1, checkNowCount);
        Assert.Equal(1, recentMentionsCount);
        Assert.Equal(1, notificationWorkspaceCount);
        Assert.Equal(1, settingsCount);
        Assert.Equal(1, runAzLoginCount);
        Assert.Equal(1, openLogsCount);
        Assert.Equal(1, exitCount);
        Assert.Equal(
            [TrayAction.CheckNow, TrayAction.RecentMentions, TrayAction.NotificationWorkspace, TrayAction.Settings, TrayAction.RunAzLogin, TrayAction.OpenLogs, TrayAction.Exit],
            actions);

        // Snooze submenu items
        FindMenuItem(menu, "Snooze15m").PerformClick();
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);
        Assert.True(FindMenuItem(menu, "SnoozeResume").Enabled);

        FindMenuItem(menu, "SnoozeResume").PerformClick();
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);

        FindMenuItem(menu, "Snooze1h").PerformClick();
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);
        FindMenuItem(menu, "SnoozeResume").PerformClick();

        FindMenuItem(menu, "SnoozeUntilTomorrow").PerformClick();
        Assert.Equal(TrayStatus.Paused, controller.CurrentStatus);
        FindMenuItem(menu, "SnoozeResume").PerformClick();
        Assert.Equal(TrayStatus.Healthy, controller.CurrentStatus);
    }

    [Fact]
    public async Task SetStatus_FromBackgroundThread_MarshalsThroughUiDispatcher()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var initialInvokeCount = dispatcher.InvokeCount;
        await Task.Run(() => controller.SetStatus(TrayStatus.Polling));

        Assert.Equal(TrayStatus.Polling, controller.CurrentStatus);
        Assert.True(dispatcher.InvokeCount > initialInvokeCount);
    }

    [Fact]
    public void Dispose_HidesAndClearsNotifyIconAndIsIdempotent()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var notifyIcon = controller.NotifyIcon!;
        Assert.True(notifyIcon.Visible);

        controller.Dispose();
        controller.Dispose(); // Idempotent

        Assert.False(notifyIcon.Visible);
        Assert.False(controller.IsInitialized);
        Assert.Null(controller.NotifyIcon);
        Assert.Null(controller.ContextMenu);
    }

    [Fact]
    public void SetAzLoginActionState_UpdatesEnabledAndTextThroughDispatcher()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var menuItem = FindMenuItem(controller.ContextMenu!, "RunAzLogin");
        Assert.True(menuItem.Enabled);
        Assert.Equal("Sign in with Azure CLI (az login)", menuItem.Text);

        var initialInvokes = dispatcher.InvokeCount;
        controller.SetAzLoginActionState(enabled: false, label: "Signing in with Azure CLI...");

        Assert.False(menuItem.Enabled);
        Assert.Equal("Signing in with Azure CLI...", menuItem.Text);
        Assert.True(dispatcher.InvokeCount > initialInvokes);

        controller.SetAzLoginActionState(enabled: true);
        Assert.True(menuItem.Enabled);
        Assert.Equal("Signing in with Azure CLI...", menuItem.Text);

        controller.SetAzLoginActionState(enabled: true, label: "Sign in with Azure CLI (az login)");
        Assert.True(menuItem.Enabled);
        Assert.Equal("Sign in with Azure CLI (az login)", menuItem.Text);
    }

    [Fact]
    public void ShowWarningAlert_MarshalsThroughDispatcherAndHandlesDisposedSafely()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var initialInvokes = dispatcher.InvokeCount;
        controller.ShowWarningAlert("Addor - Sign-in expired", "Click here to sign in.", TrayAction.RunAzLogin);
        Assert.True(dispatcher.InvokeCount > initialInvokes);

        controller.Dispose();
        controller.ShowWarningAlert("Addor - Sign-in expired", "Ignored after dispose.");
        controller.SetAzLoginActionState(enabled: false);
    }

    [Fact]
    public void OpenLogsMenuItem_ExistsAndRaisesActionAndOpenLogsRequested()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var openLogsItem = FindMenuItem(controller.ContextMenu!, "OpenLogs");
        Assert.Equal("Open Logs", openLogsItem.Text);

        var raisedActions = new List<TrayAction>();
        var openLogsEventCount = 0;
        controller.ActionRequested += (_, e) => raisedActions.Add(e.Action);
        controller.OpenLogsRequested += (_, _) => openLogsEventCount++;

        openLogsItem.PerformClick();

        Assert.Equal(1, openLogsEventCount);
        Assert.Equal([TrayAction.OpenLogs], raisedActions);
    }

    private static ToolStripMenuItem FindMenuItem(ContextMenuStrip menu, string name)
    {
        foreach (ToolStripItem item in menu.Items)
        {
            if (item is ToolStripMenuItem menuItem)
            {
                if (menuItem.Name == name)
                {
                    return menuItem;
                }

                var nested = FindMenuItemRecursive(menuItem, name);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        throw new InvalidOperationException($"Menu item '{name}' not found.");
    }

    private static ToolStripMenuItem? FindMenuItemRecursive(ToolStripMenuItem parent, string name)
    {
        foreach (ToolStripItem child in parent.DropDownItems)
        {
            if (child is ToolStripMenuItem childItem)
            {
                if (childItem.Name == name)
                {
                    return childItem;
                }

                var nested = FindMenuItemRecursive(childItem, name);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private sealed class InlineUiThreadDispatcher : IUiThreadDispatcher
    {
        public int InvokeCount { get; private set; }

        public bool CheckAccess() => true;

        public void Invoke(Action action)
        {
            InvokeCount++;
            action();
        }

        public void BeginInvoke(Action action)
        {
            InvokeCount++;
            action();
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow = initialUtcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, _utcNow + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            foreach (var timer in _timers.ToArray())
            {
                timer.FireIfDue(_utcNow);
            }
        }

        private sealed class FakeTimer(
            FakeTimeProvider owner,
            TimerCallback callback,
            object? state,
            DateTimeOffset? triggerAt) : ITimer
        {
            private DateTimeOffset? _triggerAt = triggerAt;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                _triggerAt = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : owner.GetUtcNow() + dueTime;
                return true;
            }

            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || _triggerAt is not { } target || now < target)
                {
                    return;
                }

                _triggerAt = null;
                callback(state);
            }

            public void Dispose()
            {
                _disposed = true;
                _triggerAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
