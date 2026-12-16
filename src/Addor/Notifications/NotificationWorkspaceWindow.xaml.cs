using System.Windows;
using System.Windows.Controls;
using Addor.Core.ClaudeCode;
using Addor.Core.Notifications;
using Addor.Core.Themes;
using Addor.Themes;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Keyboard = System.Windows.Input.Keyboard;
using ModifierKeys = System.Windows.Input.ModifierKeys;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using Window = System.Windows.Window;

namespace Addor.Notifications;

/// <summary>
/// Full-size, resizable master-detail WPF window for browsing, filtering, reading, and acting on notifications.
/// </summary>
public partial class NotificationWorkspaceWindow : Window
{
    private readonly NotificationWorkspaceViewModel _viewModel;
    private readonly IClaudeRetargetDialogService? _retargetDialogService;
    private readonly IThemeService? _themeService;
    private bool _isClosed;

    public NotificationWorkspaceWindow(
        NotificationWorkspaceViewModel viewModel,
        IClaudeRetargetDialogService? retargetDialogService = null,
        IThemeService? themeService = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _retargetDialogService = retargetDialogService;
        _themeService = themeService;

        InitializeComponent();
        DataContext = _viewModel;

        RetargetToClaudeButton.Visibility = _retargetDialogService is not null
            ? Visibility.Visible
            : Visibility.Collapsed;

        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;

        if (_themeService is not null)
        {
            _themeService.ThemeChanged += OnThemeChanged;
        }
    }

    public NotificationWorkspaceViewModel ViewModel => _viewModel;

    public double CurrentListPaneWidth => ListPaneColumn.Width.IsAbsolute
        ? ListPaneColumn.Width.Value
        : ListPaneColumn.ActualWidth;

    public void SetListPaneWidth(double width)
    {
        var clamped = WorkspaceWindowLayoutCalculator.ClampListPaneWidth(
            width,
            ActualWidth > 0 ? ActualWidth : Width);
        ListPaneColumn.Width = new GridLength(clamped, GridUnitType.Pixel);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var theme = _themeService?.CurrentTheme ?? DetectThemeFromResources();
        WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, theme);
    }

    private void OnThemeChanged(object? sender, ThemeChangedEventArgs e)
    {
        if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, e.CurrentTheme);
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, e.CurrentTheme);
            }
        });
    }

    private static EffectiveTheme DetectThemeFromResources()
    {
        var isDark = System.Windows.Application.Current?.Resources["WindowBackgroundBrush"]
            is System.Windows.Media.SolidColorBrush bg && bg.Color.R < 128;
        return isDark ? EffectiveTheme.Dark : EffectiveTheme.Light;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        SourceInitialized -= OnSourceInitialized;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        Closed -= OnWindowClosed;

        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private void OnAllTabClick(object sender, RoutedEventArgs e) =>
        _viewModel.SetTab(NotificationWorkspaceTab.All);

    private void OnUnreadTabClick(object sender, RoutedEventArgs e) =>
        _viewModel.SetTab(NotificationWorkspaceTab.Unread);

    private void OnAiTabClick(object sender, RoutedEventArgs e) =>
        _viewModel.SetTab(NotificationWorkspaceTab.Ai);

    private void OnH00manTabClick(object sender, RoutedEventArgs e) =>
        _viewModel.SetTab(NotificationWorkspaceTab.H00man);

    private void OnArchivedTabClick(object sender, RoutedEventArgs e) =>
        _viewModel.SetTab(NotificationWorkspaceTab.Archived);

    private void OnMasterListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MasterListBox.SelectedItem is not null)
        {
            MasterListBox.ScrollIntoView(MasterListBox.SelectedItem);
        }
    }

    private void OnRetargetToClaudeClick(object sender, RoutedEventArgs e)
    {
        var targets = _viewModel.GetRetargetTargets();
        if (_retargetDialogService is null || targets.Count == 0)
        {
            return;
        }

        _retargetDialogService.ShowRetargetDialog(targets);
    }

    private void OnCommentRowClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideCheckBox(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: WorkspaceCommentSelectionItem item })
        {
            _viewModel.OpenCommentPreview(item.Mention);
            e.Handled = true;
        }
    }

    private static bool IsInsideCheckBox(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is System.Windows.Controls.CheckBox)
            {
                return true;
            }

            current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_viewModel.HasSearchQuery)
            {
                _viewModel.ClearSearch();
                e.Handled = true;
            }
            else if (SearchBox.IsKeyboardFocusWithin)
            {
                MasterListBox.Focus();
                e.Handled = true;
            }

            return;
        }

        if (((e.Key == Key.System && e.SystemKey == Key.Left) || e.Key == Key.Left)
            && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            if (_viewModel.CanNavigateBackToGroupList)
            {
                _viewModel.BackToGroupList();
                e.Handled = true;
            }

            return;
        }

        if (Keyboard.FocusedElement is TextBoxBase)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Up:
                _viewModel.SelectPrevious();
                e.Handled = true;
                break;
            case Key.Down:
                _viewModel.SelectNext();
                e.Handled = true;
                break;
            case Key.Back when Keyboard.Modifiers == ModifierKeys.None:
                if (_viewModel.CanNavigateBackToGroupList)
                {
                    _viewModel.BackToGroupList();
                    e.Handled = true;
                }

                break;
            case Key.Left when Keyboard.Modifiers == ModifierKeys.None:
                if (_viewModel.IsCommentPreviewMode && _viewModel.PreviousComment())
                {
                    e.Handled = true;
                }

                break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.None:
                if (_viewModel.IsCommentPreviewMode && _viewModel.NextComment())
                {
                    e.Handled = true;
                }

                break;
            case Key.Enter:
                if (_viewModel.SelectedMention is not null)
                {
                    _viewModel.OpenSelected();
                    e.Handled = true;
                }

                break;
            case Key.R when Keyboard.Modifiers == ModifierKeys.None:
                if (_viewModel.SelectedMention is not null)
                {
                    _viewModel.ToggleReadSelected();
                    e.Handled = true;
                }

                break;
            case Key.A when Keyboard.Modifiers == ModifierKeys.None:
            case Key.E when Keyboard.Modifiers == ModifierKeys.None:
                if (_viewModel.SelectedMention is not null)
                {
                    _viewModel.ToggleArchiveSelected();
                    e.Handled = true;
                }

                break;
        }
    }
}
