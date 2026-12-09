using System.Windows;
using System.Windows.Interop;
using Addor.Core.Themes;
using Addor.Themes;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using Window = System.Windows.Window;

namespace Addor.Notifications;

/// <summary>
/// Resizable reader window displaying the entire rendered Markdown comment without truncation.
/// </summary>
public partial class FullMessageWindow : Window
{
    private readonly FullMessageViewModel _viewModel;

    public FullMessageWindow(FullMessageViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        InitializeComponent();
        DataContext = _viewModel;
        OpenInBrowserButton.Visibility = _viewModel.CanOpenInBrowser
            ? Visibility.Visible
            : Visibility.Collapsed;
        RetargetToClaudeButton.Visibility = _viewModel.CanRetargetToClaude
            ? Visibility.Visible
            : Visibility.Collapsed;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var isDark = System.Windows.Application.Current?.Resources["WindowBackgroundBrush"]
            is System.Windows.Media.SolidColorBrush bg && bg.Color.R < 128;
        WindowTitleBarThemeHelper.TryApplyTitleBarTheme(
            handle,
            isDark ? EffectiveTheme.Dark : EffectiveTheme.Light);
    }

    private void OnOpenInBrowserClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenInBrowser();
    }

    private void OnRetargetToClaudeClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RetargetToClaude();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}

/// <summary>
/// View-model for <see cref="FullMessageWindow"/>.
/// </summary>
public sealed class FullMessageViewModel
{
    private readonly Action? _onOpenInBrowser;
    private readonly Action? _onRetargetToClaude;

    public FullMessageViewModel(
        string sourceBadgeText,
        string itemReference,
        string title,
        string authorDisplayName,
        string fullMessage,
        Action? onOpenInBrowser = null,
        Action? onRetargetToClaude = null)
    {
        SourceBadgeText = sourceBadgeText ?? string.Empty;
        ItemReference = itemReference ?? string.Empty;
        Title = title ?? string.Empty;
        AuthorDisplayName = authorDisplayName ?? string.Empty;
        FullMessage = fullMessage ?? string.Empty;
        _onOpenInBrowser = onOpenInBrowser;
        _onRetargetToClaude = onRetargetToClaude;
    }

    public string WindowTitle => string.IsNullOrWhiteSpace(ItemReference)
        ? "Full Message"
        : $"{ItemReference} — Full Message";

    public string SourceBadgeText { get; }

    public string ItemReference { get; }

    public string Title { get; }

    public string AuthorDisplayName { get; }

    public string FullMessage { get; }

    public bool CanOpenInBrowser => _onOpenInBrowser is not null;

    public void OpenInBrowser() => _onOpenInBrowser?.Invoke();

    public bool CanRetargetToClaude => _onRetargetToClaude is not null;

    public void RetargetToClaude() => _onRetargetToClaude?.Invoke();
}
