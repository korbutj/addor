using Addor.Core.ClaudeCode;
using Addor.Core.Notifications;
using System.Globalization;
using Binding = System.Windows.Data.Binding;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using DependencyObject = System.Windows.DependencyObject;
using FrameworkElement = System.Windows.FrameworkElement;
using IValueConverter = System.Windows.Data.IValueConverter;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using LogicalTreeHelper = System.Windows.LogicalTreeHelper;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using Visual = System.Windows.Media.Visual;
using Visual3D = System.Windows.Media.Media3D.Visual3D;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;
using Window = System.Windows.Window;

namespace Addor.Notifications;

/// <summary>
/// Lightweight borderless WPF popover displaying mention history anchored above the system tray.
/// </summary>
public partial class MentionHistoryWindow : Window
{
    private readonly MentionHistoryViewModel _viewModel;
    private readonly IClaudeRetargetDialogService? _retargetDialogService;
    private readonly Action<MentionHistoryFilter>? _onExpandToWorkspace;
    private bool _isClosing;

    public MentionHistoryWindow(
        MentionHistoryViewModel viewModel,
        IClaudeRetargetDialogService? retargetDialogService = null,
        Action<MentionHistoryFilter>? onExpandToWorkspace = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _retargetDialogService = retargetDialogService;
        _onExpandToWorkspace = onExpandToWorkspace;

        InitializeComponent();

        ExpandWorkspaceButton.Visibility = _onExpandToWorkspace is not null
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;

        DataContext = _viewModel;
        Deactivated += OnWindowDeactivated;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;
    }

    private void OnAllFilterClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SetFilter(MentionHistoryFilter.All);
    }

    private void OnUnreadFilterClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SetFilter(MentionHistoryFilter.Unread);
    }

    private void OnAiFilterClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SetFilter(MentionHistoryFilter.Ai);
    }

    private void OnH00manFilterClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SetFilter(MentionHistoryFilter.H00man);
    }

    private void OnMarkAllReadClick(object sender, RoutedEventArgs e)
    {
        _viewModel.MarkAllRead();
    }

    private void OnExpandWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (_onExpandToWorkspace is null)
        {
            return;
        }

        var activeFilter = _viewModel.SelectedFilter;
        _onExpandToWorkspace(activeFilter);
        if (!_isClosing)
        {
            _isClosing = true;
            Close();
        }
    }

    private void OnOpenMentionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mentionId })
        {
            _viewModel.OpenMention(mentionId);
        }
    }

    private void OnToggleReadClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mentionId })
        {
            _viewModel.ToggleRead(mentionId);
        }
    }

    private void OnTogglePeekClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mentionId })
        {
            _viewModel.TogglePeek(mentionId);
        }
    }

    private void OnExpandFullMessageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MentionNotificationViewModel mention })
        {
            var fullMessage = string.IsNullOrWhiteSpace(mention.FullMessage)
                ? mention.Snippet
                : mention.FullMessage;
            var fullMessageWindow = new FullMessageWindow(new FullMessageViewModel(
                mention.SourceBadgeText,
                mention.ItemReference,
                mention.Title,
                mention.AuthorDisplayName,
                fullMessage,
                () => _viewModel.OpenMention(mention.Id),
                _retargetDialogService is null
                    ? null
                    : () => _retargetDialogService.ShowRetargetDialog(mention.ToNotification())));
            fullMessageWindow.Show();
            fullMessageWindow.Activate();
        }
    }

    private async void OnRetriageMentionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mentionId })
        {
            await _viewModel.RetriageItemAsync(mentionId);
        }
    }

    private void OnRetargetToClaudeClick(object sender, RoutedEventArgs e)
    {
        if (_retargetDialogService is null)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: MentionNotificationViewModel mention })
        {
            _retargetDialogService.ShowRetargetDialog(mention.ToNotification());
        }
    }

    private void OnMentionCardClick(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOfInteractiveElement(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: MentionNotificationViewModel mention })
        {
            _viewModel.OpenMention(mention.Id);
            e.Handled = true;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        CloseSafe();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSafe();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosing = true;
        Deactivated -= OnWindowDeactivated;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        Closed -= OnWindowClosed;
    }

    private void CloseSafe()
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        Close();
    }

    private static bool IsDescendantOfInteractiveElement(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is Button or TextBoxBase || current is Border { Name: "PeekPanelBorder" })
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }
}

/// <summary>
/// Converts UTC <see cref="DateTimeOffset"/> timestamps into concise local-time labels for mention cards.
/// </summary>
public sealed class UtcToLocalTimestampConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset timestamp)
        {
            return string.Empty;
        }

        var effectiveCulture = culture ?? CultureInfo.CurrentCulture;
        var local = timestamp.ToLocalTime();
        var today = DateTimeOffset.Now.Date;
        var timePart = local.ToString("t", effectiveCulture);

        if (local.Date == today)
        {
            return $"Today {timePart}";
        }

        if (local.Date == today.AddDays(-1))
        {
            return $"Yesterday {timePart}";
        }

        return $"{local.ToString("MMM d", effectiveCulture)}, {timePart}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
