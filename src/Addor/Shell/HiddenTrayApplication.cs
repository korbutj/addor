using Addor.Core.Shell;
using Addor.Core.Configuration;
using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Core.Logging;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Settings;
using Addor.Core.Settings;
using Addor.Themes;
using Addor.Core.Themes;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Addor.Shell;

/// <summary>
/// Headless WPF application shell that runs without a startup taskbar window.
/// </summary>
public sealed class HiddenTrayApplication : System.Windows.Application
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly IHost _host;
    private readonly ILogger<HiddenTrayApplication> _logger;
    private readonly IAppLifecycle _lifecycle;
    private readonly ITrayController _trayController;
    private IWorkItemMentionPoller? _workItemPoller;
    private IPullRequestPollingService? _pullRequestPoller;
    private ISettingsWindowService? _settingsWindowService;
    private IMentionHistoryPopoverService? _mentionHistoryPopoverService;
    private INotificationWorkspaceService? _notificationWorkspaceService;
    private IAlertBannerManager? _alertBannerManager;
    private ILogDirectoryOpener? _logDirectoryOpener;
    private IWpfThemeApplicator? _wpfThemeApplicator;

    public HiddenTrayApplication(
        IHost host,
        ILogger<HiddenTrayApplication> logger,
        IAppLifecycle lifecycle,
        ITrayController trayController)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _trayController = trayController ?? throw new ArgumentNullException(nameof(trayController));

        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
    }

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        _workItemPoller = _host.Services.GetService<IWorkItemMentionPoller>();
        _pullRequestPoller = _host.Services.GetService<IPullRequestPollingService>();
        _settingsWindowService = _host.Services.GetService<ISettingsWindowService>();
        _mentionHistoryPopoverService = _host.Services.GetService<IMentionHistoryPopoverService>();
        _notificationWorkspaceService = _host.Services.GetService<INotificationWorkspaceService>();
        _alertBannerManager = _host.Services.GetService<IAlertBannerManager>();
        _logDirectoryOpener = _host.Services.GetService<ILogDirectoryOpener>();
        _wpfThemeApplicator = _host.Services.GetService<IWpfThemeApplicator>();
        _wpfThemeApplicator?.Initialize();
        _lifecycle.ShutdownRequested += OnShutdownRequested;
        _trayController.CheckNowRequested += OnTrayCheckNowRequested;
        _trayController.RecentMentionsRequested += OnTrayRecentMentionsRequested;
        _trayController.NotificationWorkspaceRequested += OnTrayNotificationWorkspaceRequested;
        _trayController.SettingsRequested += OnTraySettingsRequested;
        _trayController.OpenLogsRequested += OnTrayOpenLogsRequested;
        _trayController.ExitRequested += OnTrayExitRequested;
        _trayController.Initialize();

        _host.StartAsync().GetAwaiter().GetResult();

        var configService = _host.Services.GetService<IConfigService>();
        var startupService = _host.Services.GetService<IStartupRegistrationService>();
        if (configService is not null && startupService is not null)
        {
            startupService.Reconcile(configService.Current.StartWithWindows);
        }

        _settingsWindowService?.OpenIfFirstRun();

        _logger.LogInformation("Addor shell started in hidden tray mode");
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _lifecycle.ShutdownRequested -= OnShutdownRequested;
        _trayController.CheckNowRequested -= OnTrayCheckNowRequested;
        _trayController.RecentMentionsRequested -= OnTrayRecentMentionsRequested;
        _trayController.NotificationWorkspaceRequested -= OnTrayNotificationWorkspaceRequested;
        _trayController.SettingsRequested -= OnTraySettingsRequested;
        _trayController.OpenLogsRequested -= OnTrayOpenLogsRequested;
        _trayController.ExitRequested -= OnTrayExitRequested;
        _mentionHistoryPopoverService?.Hide();
        _notificationWorkspaceService?.Close();
        _alertBannerManager?.DismissAll();
        _wpfThemeApplicator?.Dispose();
        _trayController.Dispose();

        _logger.LogInformation("Addor shell shutting down");

        try
        {
            _host.StopAsync(ShutdownTimeout).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while stopping host during shutdown");
        }

        base.OnExit(e);
    }

    private void OnTrayCheckNowRequested(object? sender, EventArgs e)
    {
        if (_workItemPoller is not null)
        {
            _ = TriggerManualWorkItemPollAsync(_workItemPoller);
        }

        if (_pullRequestPoller is not null)
        {
            _ = TriggerManualPullRequestPollAsync(_pullRequestPoller);
        }
    }

    private async Task TriggerManualWorkItemPollAsync(IWorkItemMentionPoller poller)
    {
        try
        {
            await poller.PollOnceAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception during manual tray Check Now work item poll.");
        }
    }

    private async Task TriggerManualPullRequestPollAsync(IPullRequestPollingService poller)
    {
        try
        {
            await poller.PollOnceAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception during manual tray Check Now PR poll.");
        }
    }

    private void OnTrayRecentMentionsRequested(object? sender, EventArgs e)
    {
        _mentionHistoryPopoverService?.Toggle();
    }

    private void OnTrayNotificationWorkspaceRequested(object? sender, EventArgs e)
    {
        _notificationWorkspaceService?.ShowOrActivate();
    }

    private void OnTraySettingsRequested(object? sender, EventArgs e)
    {
        _settingsWindowService?.ShowOrActivate();
    }

    private void OnTrayOpenLogsRequested(object? sender, EventArgs e)
    {
        _logDirectoryOpener?.OpenLogsDirectory();
    }

    private void OnTrayExitRequested(object? sender, EventArgs e)
    {
        _lifecycle.RequestShutdown();
    }

    private void OnShutdownRequested(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted)
        {
            Dispatcher.BeginInvoke(new Action(Shutdown));
        }
    }
}
