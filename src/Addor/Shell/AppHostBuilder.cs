using Addor.ClaudeCode;
using Addor.Core.Auth;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Logging;
using Addor.Core.Notifications;
using Addor.Core.Reliability;
using Addor.Core.Settings;
using Addor.Core.Shell;
using Addor.Core.Themes;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Addor.Infrastructure;
using Addor.Notifications;
using Addor.Reliability;
using Addor.Settings;
using Addor.Themes;
using Addor.Tray;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Addor.Shell;

/// <summary>
/// Configures the application dependency injection container and logging host.
/// </summary>
public static class AppHostBuilder
{
    public static IHost BuildHost(
        string[] args,
        string? logDirectory = null,
        string? configFilePath = null,
        string? seenMentionsFilePath = null,
        string? notificationStateFilePath = null,
        string? workItemAssignmentsFilePath = null,
        string? workspaceWindowStateFilePath = null)
    {
        var resolvedLogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? AppPaths.DefaultLogsDirectory
            : logDirectory;

        return Host.CreateDefaultBuilder(args)
            .ConfigureLogging(logging =>
            {
                logging.AddStructuredFileLogger(resolvedLogDirectory);
            })
            .ConfigureServices((_, services) =>
            {
                services.AddAddorCore(
                    logDirectory: resolvedLogDirectory,
                    configFilePath: configFilePath,
                    seenMentionsFilePath: seenMentionsFilePath,
                    notificationStateFilePath: notificationStateFilePath,
                    workItemAssignmentsFilePath: workItemAssignmentsFilePath,
                    workspaceWindowStateFilePath: workspaceWindowStateFilePath);

                // Windows / WPF / WinForms / UWP implementations
                services.AddSingleton<IUiThreadDispatcher, WpfUiThreadDispatcher>();
                services.AddSingleton<IClaudeRetargetDialogService>(sp =>
                    new ClaudeRetargetDialogService(
                        sp.GetRequiredService<IConfigService>(),
                        sp.GetRequiredService<IClaudeRetargetSuggestionService>(),
                        sp.GetRequiredService<IClaudeSessionLauncher>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        sp.GetRequiredService<IThemeService>()));
                services.AddSingleton<ITrayController, TrayController>();
                services.AddSingleton<IAlertBannerManager>(sp =>
                    new AlertBannerManager(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        logger: sp.GetRequiredService<ILogger<AlertBannerManager>>(),
                        retargetDialogService: sp.GetRequiredService<IClaudeRetargetDialogService>()));
                services.AddSingleton<IAlertSoundPlayer>(sp =>
                    new AlertSoundPlayer(
                        sp.GetRequiredService<IConfigService>(),
                        sp.GetRequiredService<TimeProvider>(),
                        logger: sp.GetRequiredService<ILogger<AlertSoundPlayer>>()));
                services.AddSingleton<INativeToastAdapter>(sp =>
                    new WindowsNativeToastAdapter(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<ILogger<WindowsNativeToastAdapter>>()));
                services.AddSingleton<INotificationWorkspaceService>(sp =>
                    new NotificationWorkspaceService(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<IWorkspaceWindowStateStore>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        triageService: sp.GetRequiredService<INotificationTriageService>(),
                        retargetDialogService: sp.GetRequiredService<IClaudeRetargetDialogService>(),
                        themeService: sp.GetRequiredService<IThemeService>(),
                        logger: sp.GetRequiredService<ILogger<NotificationWorkspaceService>>()));
                services.AddSingleton<IMentionHistoryPopoverService>(sp =>
                    new MentionHistoryPopoverService(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        sp.GetRequiredService<TimeProvider>(),
                        logger: sp.GetRequiredService<ILogger<MentionHistoryPopoverService>>(),
                        triageService: sp.GetRequiredService<INotificationTriageService>(),
                        retargetDialogService: sp.GetRequiredService<IClaudeRetargetDialogService>(),
                        workspaceService: sp.GetRequiredService<INotificationWorkspaceService>()));
                services.AddSingleton<ISettingsWindowService>(sp => new SettingsWindowService(
                    sp.GetRequiredService<IConfigService>(),
                    sp.GetRequiredService<IStartupRegistrationService>(),
                    sp.GetRequiredService<IUiThreadDispatcher>(),
                    sp.GetRequiredService<ILogger<SettingsWindowService>>(),
                    sp.GetService<ILoggerFactory>(),
                    tenantService: sp.GetRequiredService<IAzureTenantService>(),
                    themeService: sp.GetRequiredService<IThemeService>(),
                    triageClassifier: sp.GetRequiredService<INotificationTriageClassifier>(),
                    triageService: sp.GetRequiredService<INotificationTriageService>()));
                services.AddSingleton<IRegistryRunKeyStore, WindowsRegistryRunKeyStore>();
                services.AddSingleton<ISystemPowerAndNetworkEvents, WindowsSystemPowerAndNetworkEvents>();
                services.AddSingleton<ISystemThemeProvider, WindowsSystemThemeProvider>();
                services.AddSingleton<IWpfThemeApplicator>(sp => new WpfThemeApplicator(
                    sp.GetRequiredService<IThemeService>(),
                    sp.GetRequiredService<IUiThreadDispatcher>(),
                    logger: sp.GetRequiredService<ILogger<WpfThemeApplicator>>()));
            })
            .Build();
    }
}
