using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using Addor.Core.ClaudeCode;
using Addor.Core.Notifications;
using Addor.Core.Themes;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;

namespace Addor.Notifications;

/// <summary>
/// WPF implementation of <see cref="INotificationWorkspaceWindowHandle"/> wrapping <see cref="NotificationWorkspaceWindow"/>.
/// </summary>
public sealed class WpfNotificationWorkspaceWindowHandle : INotificationWorkspaceWindowHandle
{
    private readonly NotificationWorkspaceWindow _window;

    public WpfNotificationWorkspaceWindowHandle(NotificationWorkspaceWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    public event EventHandler? Closed
    {
        add => _window.Closed += value;
        remove => _window.Closed -= value;
    }

    public void ApplyBounds(WorkspaceWindowBounds bounds, bool isMaximized)
    {
        _window.WindowStartupLocation = WindowStartupLocation.Manual;
        _window.Left = bounds.Left;
        _window.Top = bounds.Top;
        _window.Width = bounds.Width;
        _window.Height = bounds.Height;
        _window.SetListPaneWidth(bounds.ListPaneWidth);
        _window.WindowState = isMaximized ? WindowState.Maximized : WindowState.Normal;
    }

    public WorkspaceWindowState CaptureState()
    {
        var isMaximized = _window.WindowState == WindowState.Maximized;
        var restoreBounds = _window.RestoreBounds;

        double? left = isMaximized && double.IsFinite(restoreBounds.Left)
            ? restoreBounds.Left
            : double.IsFinite(_window.Left) ? _window.Left : null;
        double? top = isMaximized && double.IsFinite(restoreBounds.Top)
            ? restoreBounds.Top
            : double.IsFinite(_window.Top) ? _window.Top : null;
        var width = isMaximized && double.IsFinite(restoreBounds.Width) && restoreBounds.Width > 0
            ? restoreBounds.Width
            : double.IsFinite(_window.ActualWidth) && _window.ActualWidth > 0
                ? _window.ActualWidth
                : _window.Width;
        var height = isMaximized && double.IsFinite(restoreBounds.Height) && restoreBounds.Height > 0
            ? restoreBounds.Height
            : double.IsFinite(_window.ActualHeight) && _window.ActualHeight > 0
                ? _window.ActualHeight
                : _window.Height;

        return new WorkspaceWindowState
        {
            Left = left,
            Top = top,
            Width = width,
            Height = height,
            IsMaximized = isMaximized,
            ListPaneWidth = WorkspaceWindowLayoutCalculator.ClampListPaneWidth(
                _window.CurrentListPaneWidth,
                width)
        };
    }

    public void ShowAndActivate()
    {
        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
        _window.Focus();
    }

    public void Close() => _window.Close();
}

/// <summary>
/// Manages the single-instance full-size Notification Workspace window, persisting bounds and splitter width.
/// </summary>
public sealed class NotificationWorkspaceService : INotificationWorkspaceService
{
    private readonly INotificationService _notificationService;
    private readonly IWorkspaceWindowStateStore _stateStore;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly INotificationTriageService? _triageService;
    private readonly IClaudeRetargetDialogService? _retargetDialogService;
    private readonly IThemeService? _themeService;
    private readonly Func<NotificationWorkspaceViewModel, INotificationWorkspaceWindowHandle> _windowFactory;
    private readonly Func<WorkspaceWindowState, Rect> _workAreaProvider;
    private readonly ILogger<NotificationWorkspaceService>? _logger;

    private INotificationWorkspaceWindowHandle? _activeWindow;
    private NotificationWorkspaceViewModel? _activeViewModel;
    private int _disposed;

    public NotificationWorkspaceService(
        INotificationService notificationService,
        IWorkspaceWindowStateStore stateStore,
        IUiThreadDispatcher uiDispatcher,
        INotificationTriageService? triageService = null,
        IClaudeRetargetDialogService? retargetDialogService = null,
        IThemeService? themeService = null,
        Func<NotificationWorkspaceViewModel, INotificationWorkspaceWindowHandle>? windowFactory = null,
        Func<WorkspaceWindowState, Rect>? workAreaProvider = null,
        ILogger<NotificationWorkspaceService>? logger = null)
    {
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _triageService = triageService;
        _retargetDialogService = retargetDialogService;
        _themeService = themeService;
        _windowFactory = windowFactory ?? (vm => new WpfNotificationWorkspaceWindowHandle(
            new NotificationWorkspaceWindow(vm, _retargetDialogService, _themeService)));
        _workAreaProvider = workAreaProvider ?? GetWorkAreaForSavedState;
        _logger = logger;
    }

    public bool IsOpen => Volatile.Read(ref _activeWindow) is not null;

    public void ShowOrActivate(MentionHistoryFilter? initialFilter = null, string? mentionId = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_activeWindow is not null && _activeViewModel is not null)
            {
                if (initialFilter.HasValue)
                {
                    _activeViewModel.InitializeFrom(initialFilter.Value, mentionId);
                }
                else if (!string.IsNullOrWhiteSpace(mentionId))
                {
                    _activeViewModel.SelectById(mentionId);
                }

                _activeWindow.ShowAndActivate();
                return;
            }

            var viewModel = new NotificationWorkspaceViewModel(
                _notificationService,
                _triageService,
                initialFilter ?? MentionHistoryFilter.All,
                mentionId);
            var window = _windowFactory(viewModel);

            var savedState = _stateStore.Load();
            var workArea = _workAreaProvider(savedState);
            var clampedBounds = WorkspaceWindowLayoutCalculator.CalculateBounds(
                workArea.Left,
                workArea.Top,
                workArea.Width,
                workArea.Height,
                savedState);
            window.ApplyBounds(clampedBounds, savedState.IsMaximized);

            void OnClosed(object? sender, EventArgs args)
            {
                window.Closed -= OnClosed;
                try
                {
                    var captured = window.CaptureState();
                    _stateStore.Save(captured);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to persist Notification Workspace window state.");
                }

                if (ReferenceEquals(_activeWindow, window))
                {
                    _activeWindow = null;
                }

                if (ReferenceEquals(_activeViewModel, viewModel))
                {
                    _activeViewModel = null;
                }

                viewModel.Dispose();
            }

            window.Closed += OnClosed;
            _activeViewModel = viewModel;
            _activeWindow = window;
            window.ShowAndActivate();
        });
    }

    public void Close()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            _activeWindow?.Close();
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            _activeWindow?.Close();
            _activeWindow = null;
            _activeViewModel?.Dispose();
            _activeViewModel = null;
        });
    }

    private static Rect GetWorkAreaForSavedState(WorkspaceWindowState savedState)
    {
        try
        {
            using var graphics = Graphics.FromHwnd(IntPtr.Zero);
            var scaleX = graphics.DpiX > 0 ? graphics.DpiX / 96.0 : 1.0;
            var scaleY = graphics.DpiY > 0 ? graphics.DpiY / 96.0 : 1.0;

            Screen? screen = null;
            if (savedState.Left is { } left && savedState.Top is { } top
                && double.IsFinite(left) && double.IsFinite(top))
            {
                var pxX = (int)Math.Round((left + (savedState.Width / 2.0)) * scaleX);
                var pxY = (int)Math.Round((top + (savedState.Height / 2.0)) * scaleY);
                screen = Screen.FromPoint(new System.Drawing.Point(pxX, pxY));
            }

            screen ??= Screen.PrimaryScreen;
            if (screen is not null)
            {
                var wa = screen.WorkingArea;
                return new Rect(
                    wa.Left / scaleX,
                    wa.Top / scaleY,
                    wa.Width / scaleX,
                    wa.Height / scaleY);
            }
        }
        catch
        {
            // Fall back to SystemParameters.WorkArea if WinForms Screen lookup is unavailable.
        }

        return SystemParameters.WorkArea;
    }
}
