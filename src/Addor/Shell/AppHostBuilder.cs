using System.Net.Http;
using Addor.Auth;
using Addor.Configuration;
using Addor.Infrastructure;
using Addor.Logging;
using Addor.Notifications;
using Addor.PullRequests;
using Addor.Reliability;
using Addor.Settings;
using Addor.Themes;
using Addor.Tray;
using Addor.Triage;
using Addor.WorkItems;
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
        string? workItemAssignmentsFilePath = null)
    {
        var resolvedLogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? AppPaths.DefaultLogsDirectory
            : logDirectory;
        var resolvedConfigFilePath = string.IsNullOrWhiteSpace(configFilePath)
            ? AppPaths.DefaultConfigFilePath
            : configFilePath;
        var resolvedSeenMentionsFilePath = string.IsNullOrWhiteSpace(seenMentionsFilePath)
            ? AppPaths.DefaultSeenMentionsFilePath
            : seenMentionsFilePath;
        var resolvedNotificationStateFilePath = string.IsNullOrWhiteSpace(notificationStateFilePath)
            ? AppPaths.DefaultNotificationStateFilePath
            : notificationStateFilePath;
        var resolvedWorkItemAssignmentsFilePath = string.IsNullOrWhiteSpace(workItemAssignmentsFilePath)
            ? AppPaths.DefaultWorkItemAssignmentsFilePath
            : workItemAssignmentsFilePath;

        return Host.CreateDefaultBuilder(args)
            .ConfigureLogging(logging =>
            {
                logging.AddStructuredFileLogger(resolvedLogDirectory);
            })
            .ConfigureServices((_, services) =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<IProcessRunner, HiddenProcessRunner>();
                services.AddSingleton<IAzCliExecutableResolver, AzCliExecutableResolver>();
                services.AddSingleton<IAzureTenantService, AzureTenantService>();
                services.AddSingleton<IAzureCliLoginLauncher>(sp => new AzureCliLoginLauncher(
                    sp.GetRequiredService<IAzCliExecutableResolver>(),
                    sp.GetRequiredService<ILogger<AzureCliLoginLauncher>>(),
                    sp.GetRequiredService<IConfigService>()));
                services.AddSingleton<AzureCliTokenProvider>(sp => new AzureCliTokenProvider(
                    sp.GetRequiredService<IProcessRunner>(),
                    sp.GetRequiredService<IAzCliExecutableResolver>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<ILogger<AzureCliTokenProvider>>(),
                    configService: sp.GetRequiredService<IConfigService>()));
                services.AddSingleton<CachingAzdoTokenProvider>(sp => new CachingAzdoTokenProvider(
                    sp.GetRequiredService<AzureCliTokenProvider>(),
                    sp.GetRequiredService<TimeProvider>(),
                    logger: sp.GetRequiredService<ILogger<CachingAzdoTokenProvider>>(),
                    configService: sp.GetRequiredService<IConfigService>()));
                services.AddSingleton<ICachingAzdoTokenProvider>(sp => sp.GetRequiredService<CachingAzdoTokenProvider>());
                services.AddSingleton<IAzdoTokenProvider>(sp => sp.GetRequiredService<CachingAzdoTokenProvider>());
                services.AddSingleton<IAuthStateTracker, AuthStateTracker>();
                services.AddSingleton<AuthRecoveryCoordinator>();
                services.AddSingleton<IAuthRecoveryCoordinator>(sp => sp.GetRequiredService<AuthRecoveryCoordinator>());
                services.AddHostedService(sp => sp.GetRequiredService<AuthRecoveryCoordinator>());
                services.AddTransient<AzdoAuthDelegatingHandler>();
                services.AddTransient<ResilientHttpDelegatingHandler>();
                services.AddSingleton(sp =>
                {
                    var authHandler = sp.GetRequiredService<AzdoAuthDelegatingHandler>();
                    var resilientHandler = sp.GetRequiredService<ResilientHttpDelegatingHandler>();
                    resilientHandler.InnerHandler = new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                        AllowAutoRedirect = false
                    };
                    authHandler.InnerHandler = resilientHandler;
                    return new HttpClient(authHandler);
                });
                services.AddSingleton<IUserIdentityService, UserIdentityService>();
                services.AddSingleton<IWorkItemApiClient, WorkItemApiClient>();
                services.AddSingleton<IWorkItemMentionExtractor, WorkItemMentionExtractor>();
                services.AddSingleton<WorkItemMentionPoller>();
                services.AddSingleton<IWorkItemMentionPoller>(sp => sp.GetRequiredService<WorkItemMentionPoller>());
                services.AddHostedService(sp => sp.GetRequiredService<WorkItemMentionPoller>());
                services.AddSingleton<IAzureDevOpsPrClient>(sp => new AzureDevOpsPrClient(
                    sp.GetRequiredService<HttpClient>(),
                    sp.GetRequiredService<TimeProvider>(),
                    logger: sp.GetRequiredService<ILogger<AzureDevOpsPrClient>>()));
                services.AddSingleton<IPullRequestMentionExtractor, PullRequestMentionExtractor>();
                services.AddSingleton<IPullRequestOwnedCommentExtractor, PullRequestOwnedCommentExtractor>();
                services.AddSingleton<IPullRequestChangeTracker, PullRequestChangeTracker>();
                services.AddSingleton(sp => new PullRequestPollingService(
                    sp.GetRequiredService<IConfigService>(),
                    sp.GetRequiredService<IUserIdentityService>(),
                    sp.GetRequiredService<IAzureDevOpsPrClient>(),
                    sp.GetRequiredService<IPullRequestChangeTracker>(),
                    sp.GetRequiredService<TimeProvider>(),
                    logger: sp.GetRequiredService<ILogger<PullRequestPollingService>>(),
                    healthReporter: sp.GetRequiredService<IPollingHealthReporter>()));
                services.AddSingleton<IPullRequestPollingService>(sp => sp.GetRequiredService<PullRequestPollingService>());
                services.AddHostedService(sp => sp.GetRequiredService<PullRequestPollingService>());
                services.AddSingleton<IUiThreadDispatcher, WpfUiThreadDispatcher>();
                services.AddSingleton<IBrowserLauncher, ShellBrowserLauncher>();
                services.AddSingleton<ILogDirectoryOpener>(sp =>
                    new ShellLogDirectoryOpener(
                        resolvedLogDirectory,
                        logger: sp.GetRequiredService<ILogger<ShellLogDirectoryOpener>>()));
                services.AddSingleton<INotificationStateStore>(sp =>
                    new JsonNotificationStateStore(
                        resolvedNotificationStateFilePath,
                        logger: sp.GetRequiredService<ILogger<JsonNotificationStateStore>>()));
                services.AddSingleton<INotificationService>(sp =>
                    new NotificationService(
                        sp.GetRequiredService<INotificationStateStore>(),
                        sp.GetRequiredService<IBrowserLauncher>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        sp.GetRequiredService<ILogger<NotificationService>>()));
                services.AddSingleton<IAlertBannerManager>(sp =>
                    new AlertBannerManager(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<TimeProvider>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        logger: sp.GetRequiredService<ILogger<AlertBannerManager>>()));
                services.AddSingleton<IAlertSoundPlayer>(sp =>
                    new AlertSoundPlayer(
                        sp.GetRequiredService<IConfigService>(),
                        sp.GetRequiredService<TimeProvider>(),
                        logger: sp.GetRequiredService<ILogger<AlertSoundPlayer>>()));
                services.AddSingleton<INativeToastAdapter>(sp =>
                    new WindowsNativeToastAdapter(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<ILogger<WindowsNativeToastAdapter>>()));
                services.AddSingleton<INotificationDispatcher, NotificationDispatcher>();
                services.AddSingleton<INotificationTriageService>(sp => new NotificationTriageService(
                    sp.GetRequiredService<INotificationService>(),
                    sp.GetRequiredService<INotificationTriageClassifier>(),
                    sp.GetRequiredService<IConfigService>(),
                    sp.GetRequiredService<IUiThreadDispatcher>(),
                    sp.GetRequiredService<ILogger<NotificationTriageService>>()));
                services.AddSingleton<IMentionHistoryPopoverService>(sp =>
                    new MentionHistoryPopoverService(
                        sp.GetRequiredService<INotificationService>(),
                        sp.GetRequiredService<IUiThreadDispatcher>(),
                        sp.GetRequiredService<TimeProvider>(),
                        logger: sp.GetRequiredService<ILogger<MentionHistoryPopoverService>>(),
                        triageService: sp.GetRequiredService<INotificationTriageService>()));
                services.AddSingleton<ITrayController, TrayController>();
                services.AddSingleton<IPollingHealthReporter, PollingHealthCoordinator>();
                services.AddSingleton<ISystemPowerAndNetworkEvents, WindowsSystemPowerAndNetworkEvents>();
                services.AddSingleton<PowerAndNetworkRecoveryService>();
                services.AddHostedService(sp => sp.GetRequiredService<PowerAndNetworkRecoveryService>());
                services.AddSingleton<INotificationTriageClassifier>(sp =>
                {
                    var triageHttpClient = new HttpClient(new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                        AllowAutoRedirect = false
                    })
                    {
                        Timeout = Timeout.InfiniteTimeSpan
                    };

                    return new OpenAiCompatibleTriageClassifier(
                        triageHttpClient,
                        sp.GetRequiredService<ILogger<OpenAiCompatibleTriageClassifier>>());
                });
                services.AddSingleton(sp => new NotificationCoordinator(
                    sp.GetRequiredService<INotificationService>(),
                    sp.GetRequiredService<INotificationDispatcher>(),
                    sp.GetRequiredService<ITrayController>(),
                    sp.GetRequiredService<IWorkItemMentionPoller>(),
                    sp.GetRequiredService<IPullRequestPollingService>(),
                    sp.GetRequiredService<ILogger<NotificationCoordinator>>(),
                    sp.GetRequiredService<IConfigService>(),
                    sp.GetRequiredService<INotificationTriageClassifier>()));
                services.AddHostedService(sp => sp.GetRequiredService<NotificationCoordinator>());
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
                services.AddSingleton<IAppLifecycle, AppLifecycle>();
                services.AddSingleton<IConfigService>(sp =>
                {
                    var configService = new JsonConfigService(
                        resolvedConfigFilePath,
                        sp.GetRequiredService<ILogger<JsonConfigService>>());
                    configService.Load();
                    return configService;
                });
                services.AddSingleton<ISeenMentionStore>(sp =>
                    new JsonSeenMentionStore(
                        resolvedSeenMentionsFilePath,
                        sp.GetRequiredService<TimeProvider>(),
                        logger: sp.GetRequiredService<ILogger<JsonSeenMentionStore>>()));
                services.AddSingleton<IWorkItemAssignmentStateStore>(sp =>
                    new JsonWorkItemAssignmentStateStore(
                        resolvedWorkItemAssignmentsFilePath,
                        sp.GetRequiredService<TimeProvider>(),
                        logger: sp.GetRequiredService<ILogger<JsonWorkItemAssignmentStateStore>>()));
                services.AddSingleton<IRegistryRunKeyStore, WindowsRegistryRunKeyStore>();
                services.AddSingleton<IStartupRegistrationService>(sp => new StartupRegistrationService(
                    sp.GetRequiredService<IRegistryRunKeyStore>(),
                    sp.GetRequiredService<ILogger<StartupRegistrationService>>()));
                services.AddSingleton<ISystemThemeProvider, WindowsSystemThemeProvider>();
                services.AddSingleton<IThemeService, ThemeService>();
                services.AddSingleton<IWpfThemeApplicator>(sp => new WpfThemeApplicator(
                    sp.GetRequiredService<IThemeService>(),
                    sp.GetRequiredService<IUiThreadDispatcher>(),
                    logger: sp.GetRequiredService<ILogger<WpfThemeApplicator>>()));
            })
            .Build();
    }
}
