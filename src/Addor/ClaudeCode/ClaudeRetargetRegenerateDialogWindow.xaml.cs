using Addor.Core.Themes;
using Addor.Themes;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Keyboard = System.Windows.Input.Keyboard;
using ModifierKeys = System.Windows.Input.ModifierKeys;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using Window = System.Windows.Window;

namespace Addor.ClaudeCode;

/// <summary>
/// Small themed modal dialog for entering optional extra instructions before regenerating a re-target suggestion.
/// </summary>
public partial class ClaudeRetargetRegenerateDialogWindow : Window
{
    private readonly IThemeService? _themeService;
    private bool _isClosed;

    public ClaudeRetargetRegenerateDialogWindow(
        string? initialExtraContext = null,
        IThemeService? themeService = null)
    {
        _themeService = themeService;

        InitializeComponent();
        ExtraContextTextBox.Text = initialExtraContext ?? string.Empty;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;

        if (_themeService is not null)
        {
            _themeService.ThemeChanged += OnThemeChanged;
        }
    }

    public string ExtraContext { get; private set; } = string.Empty;

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        ExtraContextTextBox.Focus();
        ExtraContextTextBox.CaretIndex = ExtraContextTextBox.Text.Length;
    }

    private void OnRegenerateClick(object sender, RoutedEventArgs e)
    {
        Submit();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
            return;
        }

        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            Submit();
        }
    }

    private void Submit()
    {
        ExtraContext = ExtraContextTextBox.Text ?? string.Empty;
        DialogResult = true;
        Close();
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

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }
    }
}
