using Addor.Core.Tray;
using System.Windows.Forms;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Themes;
using Addor.Core.Themes;
using Microsoft.Extensions.Logging;

namespace Addor.Tray;

/// <summary>
/// Manages the Windows system tray icon, status states, snooze timer, and context menu actions.
/// </summary>
public sealed class TrayController : ITrayController
{
    private readonly ILogger<TrayController> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly INotificationService? _notificationService;
    private readonly IThemeService? _themeService;

    private TrayIconSet? _iconSet;
    private NotifyIcon? _notifyIcon;
    private ContextMenuStrip? _contextMenu;
    private ToolStripMenuItem? _resumeMenuItem;
    private ToolStripMenuItem? _runAzLoginMenuItem;
    private TrayAction? _pendingBalloonAction;
    private ITimer? _snoozeTimer;
    private object? _activeSnoozeToken;

    private TrayStatus _currentStatus = TrayStatus.Healthy;
    private TrayStatus _preSnoozeStatus = TrayStatus.Healthy;
    private DateTimeOffset? _snoozeUntil;
    private string? _currentDetail;
    private int? _trackedUnreadCount;
    private string _tooltipText = "Addor - Healthy";
    private int _disposed;

    public TrayController(
        ILogger<TrayController> logger,
        TimeProvider? timeProvider = null,
        IUiThreadDispatcher? uiDispatcher = null,
        INotificationService? notificationService = null,
        IThemeService? themeService = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _uiDispatcher = uiDispatcher ?? new WpfUiThreadDispatcher();
        _notificationService = notificationService;
        _themeService = themeService;

        if (_notificationService is not null)
        {
            _trackedUnreadCount = Math.Max(0, _notificationService.UnreadCount);
            _tooltipText = FormatCurrentTooltip(_timeProvider.GetUtcNow());
            _notificationService.UnreadCountChanged += OnNotificationUnreadCountChanged;
        }

        if (_themeService is not null)
        {
            _themeService.ThemeChanged += OnThemeChanged;
        }
    }

    public TrayStatus CurrentStatus => _currentStatus;

    public DateTimeOffset? SnoozeUntil => _snoozeUntil;

    public string TooltipText => _tooltipText;

    public int UnreadCount => _trackedUnreadCount ?? 0;

    public bool IsInitialized { get; private set; }

    internal NotifyIcon? NotifyIcon => _notifyIcon;

    internal ContextMenuStrip? ContextMenu => _contextMenu;

    public event EventHandler<TrayActionEventArgs>? ActionRequested;

    public event EventHandler? CheckNowRequested;

    public event EventHandler? RecentMentionsRequested;

    public event EventHandler? NotificationWorkspaceRequested;

    public event EventHandler? SettingsRequested;

    public event EventHandler? RunAzLoginRequested;

    public event EventHandler? OpenLogsRequested;

    public event EventHandler? ExitRequested;

    public event EventHandler<TrayStatusChangedEventArgs>? StatusChanged;

    public event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged;

    public void Initialize()
    {
        if (IsDisposed)
        {
            throw new ObjectDisposedException(nameof(TrayController));
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed || IsInitialized)
            {
                return;
            }

            _iconSet = new TrayIconSet();
            _contextMenu = BuildContextMenu();

            _tooltipText = FormatCurrentTooltip(_timeProvider.GetUtcNow());

            _notifyIcon = new NotifyIcon
            {
                Icon = _iconSet.GetIcon(_currentStatus, UnreadCount),
                Text = _tooltipText,
                ContextMenuStrip = _contextMenu,
                Visible = true
            };
            _notifyIcon.MouseClick += OnNotifyIconMouseClick;
            _notifyIcon.BalloonTipClicked += OnNotifyIconBalloonTipClicked;

            IsInitialized = true;
            _logger.LogInformation("System tray initialized with status {Status}", _currentStatus);
        });
    }

    public void SetStatus(TrayStatus status, string? detail = null)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var previousStatus = _currentStatus;
            var previousSnoozeUntil = _snoozeUntil;
            var wasSnoozed = _snoozeUntil.HasValue;

            if (status != TrayStatus.Paused && wasSnoozed)
            {
                CancelSnoozeTimer();
                _snoozeUntil = null;
                UpdateResumeMenuItemState(enabled: false);
            }

            if (status != TrayStatus.Paused)
            {
                _preSnoozeStatus = status == TrayStatus.Polling ? TrayStatus.Healthy : status;
            }

            _currentStatus = status;
            _currentDetail = detail;
            UpdateResumeMenuItemState(enabled: _currentStatus == TrayStatus.Paused || _snoozeUntil.HasValue);

            var now = _timeProvider.GetUtcNow();
            _tooltipText = FormatCurrentTooltip(now);

            ApplyTrayVisuals();

            if (wasSnoozed && status != TrayStatus.Paused)
            {
                SnoozeChanged?.Invoke(this, new SnoozeChangedEventArgs(isSnoozed: false, snoozeUntil: null));
            }

            if (previousStatus != _currentStatus || previousSnoozeUntil != _snoozeUntil)
            {
                _logger.LogInformation("Tray status changed from {PreviousStatus} to {CurrentStatus}", previousStatus, _currentStatus);
                StatusChanged?.Invoke(this, new TrayStatusChangedEventArgs(previousStatus, _currentStatus, _snoozeUntil));
            }
        });
    }

    public void SetUnreadCount(int unreadCount)
    {
        if (IsDisposed)
        {
            return;
        }

        var clamped = Math.Max(0, unreadCount);
        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            _trackedUnreadCount = clamped;
            _tooltipText = FormatCurrentTooltip(_timeProvider.GetUtcNow());
            ApplyTrayVisuals();
        });
    }

    public void Snooze(SnoozePreset preset)
    {
        if (IsDisposed)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        DateTimeOffset until = preset switch
        {
            SnoozePreset.FifteenMinutes => now.AddMinutes(15),
            SnoozePreset.OneHour => now.AddHours(1),
            SnoozePreset.UntilTomorrow => CalculateTomorrowMorning(now, _timeProvider.LocalTimeZone),
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported snooze preset.")
        };

        SnoozeUntilTime(until);
    }

    public void SnoozeUntilTime(DateTimeOffset until)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            if (until <= now)
            {
                return;
            }

            var previousStatus = _currentStatus;
            var previousSnoozeUntil = _snoozeUntil;

            if (_currentStatus != TrayStatus.Paused)
            {
                _preSnoozeStatus = _currentStatus == TrayStatus.Polling ? TrayStatus.Healthy : _currentStatus;
            }

            CancelSnoozeTimer();

            _snoozeUntil = until;
            _currentStatus = TrayStatus.Paused;
            _currentDetail = null;
            UpdateResumeMenuItemState(enabled: true);

            _tooltipText = FormatCurrentTooltip(now);

            ApplyTrayVisuals();

            var token = new object();
            _activeSnoozeToken = token;
            var delay = until - now;
            _snoozeTimer = _timeProvider.CreateTimer(OnSnoozeTimerTick, token, delay, Timeout.InfiniteTimeSpan);

            _logger.LogInformation("Notifications snoozed until {SnoozeUntil}", until);
            SnoozeChanged?.Invoke(this, new SnoozeChangedEventArgs(isSnoozed: true, snoozeUntil: until));

            if (previousStatus != _currentStatus || previousSnoozeUntil != _snoozeUntil)
            {
                StatusChanged?.Invoke(this, new TrayStatusChangedEventArgs(previousStatus, _currentStatus, _snoozeUntil));
            }
        });
    }

    public void ResumeFromSnooze()
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            if (!_snoozeUntil.HasValue && _currentStatus != TrayStatus.Paused)
            {
                return;
            }

            var previousStatus = _currentStatus;
            var wasSnoozed = _snoozeUntil.HasValue;

            CancelSnoozeTimer();
            _snoozeUntil = null;
            _currentStatus = _preSnoozeStatus;
            _currentDetail = null;
            UpdateResumeMenuItemState(enabled: false);

            _tooltipText = FormatCurrentTooltip(_timeProvider.GetUtcNow());

            ApplyTrayVisuals();

            _logger.LogInformation("Tray resumed from snooze/pause to {CurrentStatus}", _currentStatus);

            if (wasSnoozed)
            {
                SnoozeChanged?.Invoke(this, new SnoozeChangedEventArgs(isSnoozed: false, snoozeUntil: null));
            }

            if (previousStatus != _currentStatus)
            {
                StatusChanged?.Invoke(this, new TrayStatusChangedEventArgs(previousStatus, _currentStatus, null));
            }
        });
    }

    public void ShowWarningAlert(string title, string message, TrayAction? clickAction = null)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed || _notifyIcon is null)
            {
                return;
            }

            _pendingBalloonAction = clickAction;
            _notifyIcon.ShowBalloonTip(5000, title, message, ToolTipIcon.Warning);
        });
    }

    public void SetAzLoginActionState(bool enabled, string? label = null)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed || _runAzLoginMenuItem is null)
            {
                return;
            }

            _runAzLoginMenuItem.Enabled = enabled;
            if (!string.IsNullOrWhiteSpace(label))
            {
                _runAzLoginMenuItem.Text = label;
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_notificationService is not null)
        {
            _notificationService.UnreadCountChanged -= OnNotificationUnreadCountChanged;
        }

        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }

        CancelSnoozeTimer();

        try
        {
            _uiDispatcher.Invoke(DisposeUiResources);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            DisposeUiResources();
        }

        IsInitialized = false;
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();

        var checkNowItem = new ToolStripMenuItem("Check Now") { Name = "CheckNow" };
        checkNowItem.Click += (_, _) => DispatchAction(TrayAction.CheckNow);

        var recentMentionsItem = new ToolStripMenuItem("Recent Mentions") { Name = "RecentMentions" };
        recentMentionsItem.Click += (_, _) => DispatchAction(TrayAction.RecentMentions);

        var notificationWorkspaceItem = new ToolStripMenuItem("Notification Workspace") { Name = "NotificationWorkspace" };
        notificationWorkspaceItem.Click += (_, _) => DispatchAction(TrayAction.NotificationWorkspace);

        var snooze15mItem = new ToolStripMenuItem("15 minutes") { Name = "Snooze15m" };
        snooze15mItem.Click += (_, _) => Snooze(SnoozePreset.FifteenMinutes);

        var snooze1hItem = new ToolStripMenuItem("1 hour") { Name = "Snooze1h" };
        snooze1hItem.Click += (_, _) => Snooze(SnoozePreset.OneHour);

        var snoozeTomorrowItem = new ToolStripMenuItem("Until tomorrow") { Name = "SnoozeUntilTomorrow" };
        snoozeTomorrowItem.Click += (_, _) => Snooze(SnoozePreset.UntilTomorrow);

        var resumeItem = new ToolStripMenuItem("Resume")
        {
            Name = "SnoozeResume",
            Enabled = false
        };
        resumeItem.Click += (_, _) => ResumeFromSnooze();
        _resumeMenuItem = resumeItem;

        var snoozeMenu = new ToolStripMenuItem("Snooze") { Name = "Snooze" };
        snoozeMenu.DropDownItems.AddRange(
            [
                snooze15mItem,
                snooze1hItem,
                snoozeTomorrowItem,
                new ToolStripSeparator(),
                resumeItem
            ]);

        var settingsItem = new ToolStripMenuItem("Settings...") { Name = "Settings" };
        settingsItem.Click += (_, _) => DispatchAction(TrayAction.Settings);

        var runAzLoginItem = new ToolStripMenuItem("Sign in with Azure CLI (az login)") { Name = "RunAzLogin" };
        runAzLoginItem.Click += (_, _) => DispatchAction(TrayAction.RunAzLogin);
        _runAzLoginMenuItem = runAzLoginItem;

        var openLogsItem = new ToolStripMenuItem("Open Logs") { Name = "OpenLogs" };
        openLogsItem.Click += (_, _) => DispatchAction(TrayAction.OpenLogs);

        var exitItem = new ToolStripMenuItem("Exit") { Name = "Exit" };
        exitItem.Click += (_, _) => DispatchAction(TrayAction.Exit);

        menu.Items.AddRange(
            [
                checkNowItem,
                recentMentionsItem,
                notificationWorkspaceItem,
                new ToolStripSeparator(),
                snoozeMenu,
                new ToolStripSeparator(),
                settingsItem,
                runAzLoginItem,
                openLogsItem,
                new ToolStripSeparator(),
                exitItem
            ]);

        ApplyContextMenuTheme(menu, _themeService?.CurrentTheme ?? EffectiveTheme.Light);

        return menu;
    }

    internal void OnNotifyIconMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            DispatchAction(TrayAction.RecentMentions);
        }
    }

    private void OnNotifyIconBalloonTipClicked(object? sender, EventArgs e)
    {
        if (_pendingBalloonAction is { } action)
        {
            _pendingBalloonAction = null;
            DispatchAction(action);
        }
    }

    private void DispatchAction(TrayAction action)
    {
        if (IsDisposed)
        {
            return;
        }

        _logger.LogDebug("Tray action requested: {Action}", action);
        ActionRequested?.Invoke(this, new TrayActionEventArgs(action));

        switch (action)
        {
            case TrayAction.CheckNow:
                CheckNowRequested?.Invoke(this, EventArgs.Empty);
                break;
            case TrayAction.RecentMentions:
                RecentMentionsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case TrayAction.NotificationWorkspace:
                NotificationWorkspaceRequested?.Invoke(this, EventArgs.Empty);
                break;
            case TrayAction.Settings:
                SettingsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case TrayAction.RunAzLogin:
                RunAzLoginRequested?.Invoke(this, EventArgs.Empty);
                break;
            case TrayAction.OpenLogs:
                OpenLogsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case TrayAction.Exit:
                ExitRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void OnSnoozeTimerTick(object? state)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed || !ReferenceEquals(state, _activeSnoozeToken))
            {
                return;
            }

            ResumeFromSnooze();
        });
    }

    private void CancelSnoozeTimer()
    {
        _activeSnoozeToken = null;
        var timer = Interlocked.Exchange(ref _snoozeTimer, null);
        timer?.Dispose();
    }

    private void ApplyTrayVisuals()
    {
        if (_notifyIcon is null || _iconSet is null)
        {
            return;
        }

        _notifyIcon.Icon = _iconSet.GetIcon(_currentStatus, UnreadCount);
        _notifyIcon.Text = _tooltipText;
    }

    private string FormatCurrentTooltip(DateTimeOffset now)
    {
        return TrayTooltipFormatter.Format(
            _currentStatus,
            _snoozeUntil,
            _timeProvider.LocalTimeZone,
            now,
            _currentDetail,
            _trackedUnreadCount);
    }

    private void OnNotificationUnreadCountChanged(object? sender, UnreadCountChangedEventArgs e)
    {
        SetUnreadCount(e.CurrentCount);
    }

    private void OnThemeChanged(object? sender, ThemeChangedEventArgs e)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            ApplyContextMenuTheme(e.CurrentTheme);
        });
    }

    private void ApplyContextMenuTheme(EffectiveTheme theme)
    {
        if (_contextMenu is null)
        {
            return;
        }

        ApplyContextMenuTheme(_contextMenu, theme);
    }

    private static void ApplyContextMenuTheme(ContextMenuStrip menu, EffectiveTheme theme)
    {
        var renderer = new ThemedTrayMenuRenderer(theme);
        ApplyDropDownTheme(menu, renderer);
    }

    private static void ApplyDropDownTheme(ToolStripDropDown dropDown, ThemedTrayMenuRenderer renderer)
    {
        dropDown.Renderer = renderer;
        dropDown.BackColor = renderer.ColorTable.ToolStripDropDownBackground;
        dropDown.ForeColor = renderer.ColorTable.MenuTextColor;

        foreach (ToolStripItem item in dropDown.Items)
        {
            item.BackColor = renderer.ColorTable.ToolStripDropDownBackground;
            item.ForeColor = renderer.ColorTable.MenuTextColor;

            if (item is ToolStripDropDownItem { HasDropDownItems: true } dropDownItem)
            {
                ApplyDropDownTheme(dropDownItem.DropDown, renderer);
            }
        }
    }

    private void UpdateResumeMenuItemState(bool enabled)
    {
        if (_resumeMenuItem is not null)
        {
            _resumeMenuItem.Enabled = enabled;
        }
    }

    private static DateTimeOffset CalculateTomorrowMorning(DateTimeOffset now, TimeZoneInfo localTimeZone)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, localTimeZone);
        var tomorrow9 = localNow.Date.AddDays(1).AddHours(9);
        var offset = localTimeZone.GetUtcOffset(tomorrow9);
        return new DateTimeOffset(tomorrow9, offset);
    }

    private void DisposeUiResources()
    {
        if (_notifyIcon is not null)
        {
            _notifyIcon.MouseClick -= OnNotifyIconMouseClick;
            _notifyIcon.BalloonTipClicked -= OnNotifyIconBalloonTipClicked;
            _notifyIcon.Visible = false;
            _notifyIcon.Icon = null;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _pendingBalloonAction = null;
        _resumeMenuItem = null;
        _runAzLoginMenuItem = null;

        if (_contextMenu is not null)
        {
            _contextMenu.Dispose();
            _contextMenu = null;
        }

        if (_iconSet is not null)
        {
            _iconSet.Dispose();
            _iconSet = null;
        }
    }
}
