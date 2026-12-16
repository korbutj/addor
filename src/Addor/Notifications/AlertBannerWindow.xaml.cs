using Addor.Core.Notifications;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using SizeChangedEventArgs = System.Windows.SizeChangedEventArgs;
using Window = System.Windows.Window;
using WpfSize = System.Windows.Size;

namespace Addor.Notifications;

/// <summary>
/// Borderless, always-on-top WPF corner alert banner that remains visible until acted upon without stealing focus.
/// </summary>
public partial class AlertBannerWindow : Window
{
    private readonly AlertBannerViewModel _viewModel;

    public AlertBannerWindow(AlertBannerViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        InitializeComponent();
        DataContext = _viewModel;
        RetargetClaudeButton.Visibility = _viewModel.CanRetargetToClaude
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Open();
    }

    private void OnSnooze5Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Snooze5Minutes();
    }

    private void OnSnooze15Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Snooze15Minutes();
    }

    private void OnSnooze30Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Snooze30Minutes();
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Dismiss();
    }

    private void OnPeekClick(object sender, RoutedEventArgs e)
    {
        _viewModel.TogglePeek();
    }

    private void OnPreviousCommentClick(object sender, RoutedEventArgs e)
    {
        _viewModel.PreviousComment();
    }

    private void OnNextCommentClick(object sender, RoutedEventArgs e)
    {
        _viewModel.NextComment();
    }

    private void OnRetargetToClaudeClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RetargetToClaude();
    }

    private void OnExpandFullMessageClick(object sender, RoutedEventArgs e)
    {
        var fullMessageWindow = new FullMessageWindow(new FullMessageViewModel(
            _viewModel.SourceBadgeText,
            _viewModel.ItemReference,
            _viewModel.Title,
            _viewModel.AuthorDisplayName,
            _viewModel.FullMessage,
            _viewModel.Open,
            _viewModel.CanRetargetToClaude ? _viewModel.RetargetToClaude : null));
        fullMessageWindow.Show();
        fullMessageWindow.Activate();
    }
}

/// <summary>
/// <see cref="IAlertBannerWindowHandle"/> adapter wrapping an <see cref="AlertBannerWindow"/>.
/// </summary>
public sealed class WpfAlertBannerWindowHandle : IAlertBannerWindowHandle
{
    private readonly AlertBannerWindow _window;
    private bool _isClosed;

    public WpfAlertBannerWindowHandle(AlertBannerWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.Closed += OnWindowClosed;
        _window.SizeChanged += OnWindowSizeChanged;
    }

    public event EventHandler? Closed;

    public event EventHandler? SizeChanged;

    public double Width =>
        _window.ActualWidth > 0
            ? _window.ActualWidth
            : (!double.IsNaN(_window.Width) && _window.Width > 0
                ? _window.Width
                : AlertBannerLayoutCalculator.DefaultBannerWidth);

    public double ActualHeight
    {
        get
        {
            if (_window.ActualHeight > 0)
            {
                return _window.ActualHeight;
            }

            if (!_window.IsLoaded)
            {
                _window.Measure(new WpfSize(Width, double.PositiveInfinity));
                if (_window.DesiredSize.Height > 0)
                {
                    return _window.DesiredSize.Height;
                }
            }

            return AlertBannerLayoutCalculator.DefaultBannerHeight;
        }
    }

    public double Height => ActualHeight;

    public void Show()
    {
        if (_isClosed)
        {
            return;
        }

        _window.Show();
    }

    public void Close()
    {
        if (_isClosed)
        {
            return;
        }

        _isClosed = true;
        _window.Close();
    }

    public void SetPosition(double left, double top)
    {
        if (_isClosed)
        {
            return;
        }

        _window.Left = left;
        _window.Top = top;
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || !e.HeightChanged)
        {
            return;
        }

        SizeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _window.Closed -= OnWindowClosed;
        _window.SizeChanged -= OnWindowSizeChanged;
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
