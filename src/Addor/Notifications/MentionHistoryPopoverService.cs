using Addor.Core.ClaudeCode;
using Addor.Core.Notifications;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;

namespace Addor.Notifications;

/// <summary>
/// WPF implementation of <see cref="IMentionHistoryWindowHandle"/> wrapping <see cref="MentionHistoryWindow"/>.
/// </summary>
public sealed class WpfMentionHistoryWindowHandle : IMentionHistoryWindowHandle
{
    private readonly MentionHistoryWindow _window;

    public WpfMentionHistoryWindowHandle(MentionHistoryWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    public event EventHandler? Closed
    {
        add => _window.Closed += value;
        remove => _window.Closed -= value;
    }

    public void SetBounds(PopoverBounds bounds)
    {
        _window.Left = bounds.Left;
        _window.Top = bounds.Top;
        _window.Width = bounds.Width;
        _window.Height = bounds.Height;
    }

    public void ShowAndActivate()
    {
        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (_window.WindowState == System.Windows.WindowState.Minimized)
        {
            _window.WindowState = System.Windows.WindowState.Normal;
        }

        _window.Activate();
        _window.Focus();
    }

    public void Close() => _window.Close();
}

/// <summary>
/// Manages the single-instance tray-anchored mention history popover, including blur-close debounce for tray clicks.
/// </summary>
public sealed class MentionHistoryPopoverService : IMentionHistoryPopoverService
{
    internal static readonly TimeSpan BlurCloseDebounce = TimeSpan.FromMilliseconds(250);

    private readonly INotificationService _notificationService;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly Func<MentionHistoryViewModel, IMentionHistoryWindowHandle> _windowFactory;
    private readonly Func<PopoverBounds> _workAreaProvider;
    private readonly ILogger<MentionHistoryPopoverService>? _logger;
    private readonly INotificationTriageService? _triageService;
    private readonly IClaudeRetargetDialogService? _retargetDialogService;
    private readonly INotificationWorkspaceService? _workspaceService;

    private IMentionHistoryWindowHandle? _activeWindow;
    private MentionHistoryViewModel? _activeViewModel;
    private DateTimeOffset? _lastBlurClosedAtUtc;
    private bool _closingProgrammatically;
    private int _disposed;

    public MentionHistoryPopoverService(
        INotificationService notificationService,
        IUiThreadDispatcher uiDispatcher,
        TimeProvider? timeProvider = null,
        Func<MentionHistoryViewModel, IMentionHistoryWindowHandle>? windowFactory = null,
        Func<PopoverBounds>? workAreaProvider = null,
        ILogger<MentionHistoryPopoverService>? logger = null,
        INotificationTriageService? triageService = null,
        IClaudeRetargetDialogService? retargetDialogService = null,
        INotificationWorkspaceService? workspaceService = null)
    {
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _retargetDialogService = retargetDialogService;
        _workspaceService = workspaceService;
        _windowFactory = windowFactory ?? (viewModel => new WpfMentionHistoryWindowHandle(
            new MentionHistoryWindow(
                viewModel,
                _retargetDialogService,
                _workspaceService is null ? null : filter => _workspaceService.ShowOrActivate(filter))));
        _workAreaProvider = workAreaProvider ?? GetPrimaryWorkAreaBounds;
        _logger = logger;
        _triageService = triageService;
    }

    public bool IsOpen => Volatile.Read(ref _activeWindow) is not null;

    public void Toggle()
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

            if (Volatile.Read(ref _activeWindow) is not null)
            {
                HideCore();
                return;
            }

            if (_lastBlurClosedAtUtc is { } closedAt)
            {
                var elapsed = _timeProvider.GetUtcNow() - closedAt;
                if (elapsed >= TimeSpan.Zero && elapsed < BlurCloseDebounce)
                {
                    _logger?.LogDebug(
                        "Ignoring mention history toggle within {DebounceMs}ms blur-close debounce ({ElapsedMs}ms elapsed).",
                        BlurCloseDebounce.TotalMilliseconds,
                        elapsed.TotalMilliseconds);
                    return;
                }
            }

            ShowCore();
        });
    }

    public void Show()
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

            ShowCore();
        });
    }

    public void Hide()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _uiDispatcher.Invoke(HideCore);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _activeWindow) is not null)
        {
            _uiDispatcher.Invoke(HideCore);
        }
    }

    private void ShowCore()
    {
        _lastBlurClosedAtUtc = null;
        var bounds = CalculatePopoverBounds();

        var existing = Volatile.Read(ref _activeWindow);
        if (existing is not null)
        {
            existing.SetBounds(bounds);
            existing.ShowAndActivate();
            return;
        }

        var viewModel = new MentionHistoryViewModel(_notificationService, _triageService);
        IMentionHistoryWindowHandle window;

        try
        {
            window = _windowFactory(viewModel);
        }
        catch
        {
            viewModel.Dispose();
            throw;
        }

        void OnWindowClosed(object? sender, EventArgs args)
        {
            window.Closed -= OnWindowClosed;
            if (ReferenceEquals(Volatile.Read(ref _activeWindow), window))
            {
                Volatile.Write(ref _activeWindow, null);
                _activeViewModel = null;
            }

            if (!_closingProgrammatically)
            {
                _lastBlurClosedAtUtc = _timeProvider.GetUtcNow();
            }

            viewModel.Dispose();
        }

        window.Closed += OnWindowClosed;
        Volatile.Write(ref _activeWindow, window);
        _activeViewModel = viewModel;

        try
        {
            window.SetBounds(bounds);
            window.ShowAndActivate();
            _logger?.LogDebug("Opened mention history popover at ({Left}, {Top}, {Width}x{Height}).", bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        }
        catch
        {
            window.Closed -= OnWindowClosed;
            if (ReferenceEquals(Volatile.Read(ref _activeWindow), window))
            {
                Volatile.Write(ref _activeWindow, null);
                _activeViewModel = null;
            }

            viewModel.Dispose();
            throw;
        }
    }

    private void HideCore()
    {
        var window = Volatile.Read(ref _activeWindow);
        if (window is null)
        {
            return;
        }

        _lastBlurClosedAtUtc = null;
        _closingProgrammatically = true;
        try
        {
            window.Close();
        }
        finally
        {
            _closingProgrammatically = false;
            if (ReferenceEquals(Volatile.Read(ref _activeWindow), window))
            {
                Volatile.Write(ref _activeWindow, null);
                _activeViewModel?.Dispose();
                _activeViewModel = null;
            }
        }
    }

    private PopoverBounds CalculatePopoverBounds()
    {
        var workArea = _workAreaProvider();
        return MentionHistoryPositionCalculator.CalculateBounds(
            workArea.Left,
            workArea.Top,
            workArea.Width,
            workArea.Height);
    }

    private static PopoverBounds GetPrimaryWorkAreaBounds()
    {
        var workArea = System.Windows.SystemParameters.WorkArea;
        return new PopoverBounds(workArea.Left, workArea.Top, workArea.Width, workArea.Height);
    }
}
