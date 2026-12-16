using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.Themes;
using Addor.Core.Tray;

namespace Addor.ClaudeCode;

/// <summary>
/// Opens <see cref="ClaudeRetargetDialogWindow"/> on the WPF UI thread.
/// </summary>
public sealed class ClaudeRetargetDialogService : IClaudeRetargetDialogService
{
    private readonly IConfigService _configService;
    private readonly IClaudeRetargetSuggestionService _suggestionService;
    private readonly IClaudeSessionLauncher _sessionLauncher;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly IThemeService? _themeService;

    public ClaudeRetargetDialogService(
        IConfigService configService,
        IClaudeRetargetSuggestionService suggestionService,
        IClaudeSessionLauncher sessionLauncher,
        IUiThreadDispatcher uiDispatcher,
        IThemeService? themeService = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _suggestionService = suggestionService ?? throw new ArgumentNullException(nameof(suggestionService));
        _sessionLauncher = sessionLauncher ?? throw new ArgumentNullException(nameof(sessionLauncher));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _themeService = themeService;
    }

    public void ShowRetargetDialog(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ShowRetargetDialog([notification]);
    }

    public void ShowRetargetDialog(IReadOnlyList<MentionNotification> notifications)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        var snapshot = notifications.ToArray();
        _uiDispatcher.Invoke(() =>
        {
            var viewModel = new ClaudeRetargetDialogViewModel(
                snapshot,
                _configService,
                _suggestionService,
                _sessionLauncher);
            var window = new ClaudeRetargetDialogWindow(viewModel, _themeService);
            window.Show();
            window.Activate();
        });
    }
}
