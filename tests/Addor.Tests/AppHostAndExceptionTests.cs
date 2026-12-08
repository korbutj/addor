using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Core.PullRequests;
using Addor.Settings;
using Addor.Core.Settings;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Addor.Tests;

public sealed class AppHostAndExceptionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-host-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task BuildHost_ResolvesServicesAndWritesLogs()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var seenMentionsPath = Path.Combine(_tempDir, "seen-mentions.json");
        using var host = AppHostBuilder.BuildHost([], _tempDir, configPath, seenMentionsPath);

        var lifecycle = host.Services.GetRequiredService<IAppLifecycle>();
        var configService = host.Services.GetRequiredService<IConfigService>();
        var seenMentionStore = host.Services.GetRequiredService<ISeenMentionStore>();
        var trayController = host.Services.GetRequiredService<ITrayController>();
        var userIdentityService = host.Services.GetRequiredService<IUserIdentityService>();
        var loginLauncher = host.Services.GetRequiredService<IAzureCliLoginLauncher>();
        var authRecoveryCoordinator = host.Services.GetRequiredService<IAuthRecoveryCoordinator>();
        var workItemApiClient = host.Services.GetRequiredService<IWorkItemApiClient>();
        var workItemPoller = host.Services.GetRequiredService<IWorkItemMentionPoller>();
        var prClient = host.Services.GetRequiredService<IAzureDevOpsPrClient>();
        var prMentionExtractor = host.Services.GetRequiredService<IPullRequestMentionExtractor>();
        var prChangeTracker = host.Services.GetRequiredService<IPullRequestChangeTracker>();
        var prPoller = host.Services.GetRequiredService<IPullRequestPollingService>();
        var startupService = host.Services.GetRequiredService<IStartupRegistrationService>();
        var settingsWindowService = host.Services.GetRequiredService<ISettingsWindowService>();
        var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Addor.Tests.Host");

        await host.StartAsync();
        logger.LogInformation("Host started cleanly");
        await host.StopAsync();

        Assert.Equal(configPath, configService.ConfigFilePath);
        Assert.Equal(seenMentionsPath, seenMentionStore.StateFilePath);
        Assert.False(seenMentionStore.IsInitialized);
        Assert.NotNull(trayController);
        Assert.NotNull(userIdentityService);
        Assert.NotNull(loginLauncher);
        Assert.NotNull(authRecoveryCoordinator);
        Assert.False(authRecoveryCoordinator.IsWarningActive);
        Assert.False(authRecoveryCoordinator.IsLoginInProgress);
        Assert.NotNull(workItemApiClient);
        Assert.NotNull(workItemPoller);
        Assert.NotNull(prClient);
        Assert.NotNull(prMentionExtractor);
        Assert.NotNull(prChangeTracker);
        Assert.NotNull(prPoller);
        Assert.NotNull(startupService);
        Assert.NotNull(settingsWindowService);
        Assert.False(settingsWindowService.IsOpen);
        Assert.False(workItemPoller.IsRunning);
        Assert.False(prPoller.IsRunning);
        Assert.False(trayController.IsInitialized);
        Assert.False(lifecycle.IsShuttingDown);
        lifecycle.RequestShutdown();
        Assert.True(lifecycle.IsShuttingDown);

        var logFiles = Directory.GetFiles(_tempDir, "addor-*.log");
        var logFile = Assert.Single(logFiles);
        var content = await File.ReadAllTextAsync(logFile);
        Assert.Contains("Host started cleanly", content);
    }

    [Fact]
    public async Task LogUnhandledException_WritesExceptionDetailsToLogFile()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        using var host = AppHostBuilder.BuildHost([], _tempDir, configPath);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Addor.Tests.Exceptions");

        var ex = new ApplicationException("Simulated unhandled crash");
        UnhandledExceptionWiring.LogUnhandledException(logger, "TestSource", ex, isTerminating: true);

        var logFiles = Directory.GetFiles(_tempDir, "addor-*.log");
        var logFile = Assert.Single(logFiles);
        var content = await File.ReadAllTextAsync(logFile);
        Assert.Contains("Critical", content);
        Assert.Contains("TestSource", content);
        Assert.Contains("Simulated unhandled crash", content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
