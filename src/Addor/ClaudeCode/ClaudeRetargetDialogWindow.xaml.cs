using System.IO;
using System.Windows.Interop;
using Addor.Core.ClaudeCode;
using Addor.Core.Themes;
using Addor.Themes;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using Window = System.Windows.Window;

namespace Addor.ClaudeCode;

/// <summary>
/// Themed WPF preview/edit dialog for re-targeting a notification to a new Claude Code CLI session.
/// </summary>
public partial class ClaudeRetargetDialogWindow : Window
{
    private readonly ClaudeRetargetDialogViewModel _viewModel;
    private readonly IThemeService? _themeService;
    private CancellationTokenSource? _suggestionCts;
    private bool _isClosed;

    public ClaudeRetargetDialogWindow(
        ClaudeRetargetDialogViewModel viewModel,
        IThemeService? themeService = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeService = themeService;

        InitializeComponent();
        DataContext = _viewModel;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;

        if (_themeService is not null)
        {
            _themeService.ThemeChanged += OnThemeChanged;
        }
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await StartSuggestionLoadAsync(isRegenerate: false);
    }

    private async void OnRegenerateClick(object sender, RoutedEventArgs e)
    {
        var promptDialog = new ClaudeRetargetRegenerateDialogWindow(
            _viewModel.LastRegenerationExtraContext,
            _themeService)
        {
            Owner = this
        };

        if (promptDialog.ShowDialog() != true)
        {
            return;
        }

        await StartSuggestionLoadAsync(isRegenerate: true, extraContext: promptDialog.ExtraContext);
    }

    private async Task StartSuggestionLoadAsync(bool isRegenerate, string? extraContext = null)
    {
        CancelInFlightSuggestion();
        _suggestionCts = new CancellationTokenSource();
        var token = _suggestionCts.Token;

        try
        {
            if (isRegenerate)
            {
                await _viewModel.RegenerateSuggestionAsync(extraContext, token);
            }
            else
            {
                await _viewModel.LoadSuggestionAsync(token);
            }
        }
        catch (OperationCanceledException)
        {
            // Dialog closed or superseded by a newer request.
        }
    }

    private void OnBrowseDirectoryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Target Working Directory"
        };

        if (!string.IsNullOrWhiteSpace(_viewModel.TargetDirectory) &&
            Directory.Exists(_viewModel.TargetDirectory))
        {
            dialog.InitialDirectory = _viewModel.TargetDirectory;
        }

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.TargetDirectory = dialog.FolderName;
        }
    }

    private void OnLaunchClick(object sender, RoutedEventArgs e)
    {
        var result = _viewModel.Launch();
        if (result.Succeeded)
        {
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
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

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyTitleBarTheme();
    }

    private void OnThemeChanged(object? sender, ThemeChangedEventArgs e)
    {
        if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            ApplyTitleBarTheme(e.CurrentTheme);
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                ApplyTitleBarTheme(e.CurrentTheme);
            }
        });
    }

    private void ApplyTitleBarTheme(EffectiveTheme? effectiveTheme = null)
    {
        var theme = effectiveTheme ?? _themeService?.CurrentTheme ?? DetectThemeFromResources();
        WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, theme);
    }

    private static EffectiveTheme DetectThemeFromResources()
    {
        var isDark = System.Windows.Application.Current?.Resources["WindowBackgroundBrush"]
            is System.Windows.Media.SolidColorBrush bg && bg.Color.R < 128;
        return isDark ? EffectiveTheme.Dark : EffectiveTheme.Light;
    }

    private void CancelInFlightSuggestion()
    {
        if (_suggestionCts is null)
        {
            return;
        }

        _suggestionCts.Cancel();
        _suggestionCts.Dispose();
        _suggestionCts = null;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        CancelInFlightSuggestion();
        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }
    }
}
