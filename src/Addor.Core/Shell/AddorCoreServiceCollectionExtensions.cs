using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Logging;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Reliability;
using Addor.Core.Themes;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Shell;

/// <summary>
/// Registers UI-agnostic Addor core services into an <see cref="IServiceCollection"/>.
/// </summary>
public static class AddorCoreServiceCollectionExtensions
{
    public static IServiceCollection AddAddorCore(
        this IServiceCollection services,
        string? logDirectory = null,
        string? configFilePath = null,
        string? seenMentionsFilePath = null,
        string? notificationStateFilePath = null,
        string? workItemAssignmentsFilePath = null,
        string? workspaceWindowStateFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(services);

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
        var resolvedWorkspaceWindowStateFilePath = string.IsNullOrWhiteSpace(workspaceWindowStateFilePath)
            ? AppPaths.DefaultWorkspaceWindowStateFilePath
            : workspaceWindowStateFilePath;

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IUiThreadDispatcher, SynchronousUiThreadDispatcher>();

        // Auth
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

        // Configuration
        services.AddSingleton<IConfigService>(sp =>
        {
            var configService = new JsonConfigService(
                resolvedConfigFilePath,
                sp.GetRequiredService<ILogger<JsonConfigService>>());
            configService.Load();
            return configService;
        });

        // Logging
        services.AddSingleton<ILogDirectoryOpener>(sp =>
            new ShellLogDirectoryOpener(
                resolvedLogDirectory,
                logger: sp.GetRequiredService<ILogger<ShellLogDirectoryOpener>>()));

        // WorkItems
        services.AddSingleton<IWorkItemApiClient, WorkItemApiClient>();
        services.AddSingleton<IWorkItemMentionExtractor, WorkItemMentionExtractor>();
        services.AddSingleton<WorkItemMentionPoller>();
        services.AddSingleton<IWorkItemMentionPoller>(sp => sp.GetRequiredService<WorkItemMentionPoller>());
        services.AddHostedService(sp => sp.GetRequiredService<WorkItemMentionPoller>());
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

        // PullRequests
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

        // Reliability
        services.AddSingleton<IPollingHealthReporter, PollingHealthCoordinator>();
        services.AddSingleton<PowerAndNetworkRecoveryService>();
        services.AddHostedService(sp => sp.GetRequiredService<PowerAndNetworkRecoveryService>());

        // Notifications pipeline
        services.AddSingleton<IBrowserLauncher, ShellBrowserLauncher>();
        services.AddSingleton<INotificationStateStore>(sp =>
            new JsonNotificationStateStore(
                resolvedNotificationStateFilePath,
                logger: sp.GetRequiredService<ILogger<JsonNotificationStateStore>>()));
        services.AddSingleton<IWorkspaceWindowStateStore>(sp =>
            new JsonWorkspaceWindowStateStore(
                resolvedWorkspaceWindowStateFilePath,
                logger: sp.GetRequiredService<ILogger<JsonWorkspaceWindowStateStore>>()));
        services.AddSingleton<INotificationService>(sp =>
            new NotificationService(
                sp.GetRequiredService<INotificationStateStore>(),
                sp.GetRequiredService<IBrowserLauncher>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<IUiThreadDispatcher>(),
                sp.GetRequiredService<ILogger<NotificationService>>()));
        services.AddSingleton<INotificationDispatcher, NotificationDispatcher>();
        services.AddSingleton(sp => new NotificationCoordinator(
            sp.GetRequiredService<INotificationService>(),
            sp.GetRequiredService<INotificationDispatcher>(),
            sp.GetRequiredService<ITrayController>(),
            sp.GetRequiredService<IWorkItemMentionPoller>(),
            sp.GetRequiredService<IPullRequestPollingService>(),
            sp.GetRequiredService<ILogger<NotificationCoordinator>>(),
            sp.GetRequiredService<IConfigService>(),
            sp.GetRequiredService<INotificationTriageClassifier>(),
            autoLaunchService: sp.GetRequiredService<IClaudeAutoLaunchService>()));
        services.AddHostedService(sp => sp.GetRequiredService<NotificationCoordinator>());

        // Triage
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
                sp.GetRequiredService<ILogger<OpenAiCompatibleTriageClassifier>>(),
                sp.GetRequiredService<IProcessRunner>());
        });
        services.AddSingleton<INotificationTriageService>(sp => new NotificationTriageService(
            sp.GetRequiredService<INotificationService>(),
            sp.GetRequiredService<INotificationTriageClassifier>(),
            sp.GetRequiredService<IConfigService>(),
            sp.GetRequiredService<IUiThreadDispatcher>(),
            sp.GetRequiredService<ILogger<NotificationTriageService>>()));

        // StartupRegistration, Themes, AppLifecycle
        services.AddSingleton<IStartupRegistrationService>(sp => new StartupRegistrationService(
            sp.GetRequiredService<IRegistryRunKeyStore>(),
            sp.GetRequiredService<ILogger<StartupRegistrationService>>()));
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IAppLifecycle, AppLifecycle>();

        // Claude Code
        services.AddSingleton<ITerminalProcessStarter, SystemTerminalProcessStarter>();
        services.AddSingleton<IClaudeSessionLauncher>(sp => new ClaudeSessionLauncher(
            sp.GetRequiredService<ITerminalProcessStarter>(),
            sp.GetRequiredService<ILogger<ClaudeSessionLauncher>>()));
        services.AddSingleton<IClaudeRetargetSuggestionService>(sp =>
        {
            var suggestionHttpClient = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false
            })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            return new OpenAiCompatibleClaudeRetargetSuggestionService(
                suggestionHttpClient,
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<ILogger<OpenAiCompatibleClaudeRetargetSuggestionService>>(),
                sp.GetRequiredService<IProcessRunner>());
        });
        services.AddSingleton<IClaudeAutoLaunchEligibilityPolicy>(sp =>
            new ClaudeAutoLaunchEligibilityPolicy(sp.GetRequiredService<IConfigService>()));
        services.AddSingleton<IClaudeAutoLaunchService>(sp => new ClaudeAutoLaunchService(
            sp.GetRequiredService<IConfigService>(),
            sp.GetRequiredService<IClaudeRetargetSuggestionService>(),
            sp.GetRequiredService<IClaudeSessionLauncher>(),
            sp.GetRequiredService<IClaudeAutoLaunchEligibilityPolicy>(),
            sp.GetRequiredService<ILogger<ClaudeAutoLaunchService>>(),
            directoryExists: sp.GetRequiredService<ITerminalProcessStarter>().DirectoryExists));

        return services;
    }
}
