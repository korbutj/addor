using System.Net;
using System.Net.Http;
using System.Text;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class AuthRecoveryCoordinatorTests
{
    private const string OrgUrl = "https://dev.azure.com/contoso";

    [Theory]
    [InlineData(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, TrayAction.RunAzLogin)]
    [InlineData(AuthState.AuthRequired, AuthFailureKind.NotLoggedIn, TrayAction.RunAzLogin)]
    [InlineData(AuthState.Unavailable, AuthFailureKind.AzCliNotFound, null)]
    public void AuthStateChanged_ActionableFailures_ActivateWarningAndSurfaceAlert(
        AuthState failureState,
        AuthFailureKind failureKind,
        TrayAction? expectedClickAction)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider,
            logger: NullLogger<AuthRecoveryCoordinator>.Instance);

        tracker.TransitionTo(failureState, failureKind, $"Failure: {failureKind}");

        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(failureKind, coordinator.ActiveFailureKind);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        Assert.True(tray.AzLoginEnabled);
        Assert.Equal(AuthRecoveryCoordinator.DefaultAzLoginLabel, tray.AzLoginLabel);

        var alert = Assert.Single(tray.Alerts);
        Assert.Equal(expectedClickAction, alert.ClickAction);
        Assert.False(string.IsNullOrWhiteSpace(alert.Title));
        Assert.False(string.IsNullOrWhiteSpace(alert.Message));
    }

    [Fact]
    public void AuthStateChanged_TransientError_DoesNotActivateWarningOrAlert()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        tracker.TransitionTo(AuthState.Unavailable, AuthFailureKind.TransientError, "Temporary network timeout");

        Assert.False(coordinator.IsWarningActive);
        Assert.Null(coordinator.ActiveFailureKind);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);
        Assert.Empty(tray.Alerts);
    }

    [Fact]
    public async Task AzdoAuthDelegatingHandler_Double401_ActivatesMfaOrSessionExpiredTrayWarning()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        using var cachingTokenProvider = new CachingAzdoTokenProvider(
            new StubInnerTokenProvider(_ => Task.FromResult(new AccessTokenResult("tok-1", timeProvider.GetUtcNow().AddHours(1)))),
            timeProvider);
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            cachingTokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        using var authHandler = new AzdoAuthDelegatingHandler(cachingTokenProvider, tracker, timeProvider)
        {
            InnerHandler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)))
        };
        using var httpClient = new HttpClient(authHandler);

        using var response = await httpClient.GetAsync($"{OrgUrl}/_apis/connectionData");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(AuthState.AuthRequired, tracker.CurrentState);
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, coordinator.ActiveFailureKind);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        var alert = Assert.Single(tray.Alerts);
        Assert.Equal(TrayAction.RunAzLogin, alert.ClickAction);
    }

    [Fact]
    public void AlertRateLimiting_SuppressesDuplicatesWithinCooldown_AllowsAfterExpiryOrRecovery()
    {
        var start = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider,
            alertCooldown: TimeSpan.FromMinutes(15));

        // 1. Initial failure alerts immediately
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired #1");
        Assert.Single(tray.Alerts);

        // 2. Oscillate through TransientError back to MfaOrSessionExpired within cooldown -> suppressed
        timeProvider.Advance(TimeSpan.FromMinutes(2));
        tracker.TransitionTo(AuthState.Unavailable, AuthFailureKind.TransientError, "Transient glitch");
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired #2");
        Assert.Single(tray.Alerts);

        // 3. Just before cooldown expiry (14m59s total) -> still suppressed
        timeProvider.Advance(TimeSpan.FromMinutes(11) + TimeSpan.FromSeconds(59));
        tracker.TransitionTo(AuthState.Unavailable, AuthFailureKind.TransientError, "Transient glitch 2");
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired #3");
        Assert.Single(tray.Alerts);

        // 4. Advance past cooldown expiry (15m00s total) -> alerts again
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        tracker.TransitionTo(AuthState.Unavailable, AuthFailureKind.TransientError, "Transient glitch 3");
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired #4");
        Assert.Equal(2, tray.Alerts.Count);

        // 5. Recover to Authenticated, then fail again only 1 minute later -> alerts immediately
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        tracker.TransitionTo(AuthState.Authenticated);
        Assert.False(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);

        timeProvider.Advance(TimeSpan.FromMinutes(1));
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired after recovery");
        Assert.Equal(3, tray.Alerts.Count);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_ConcurrentInvocations_LaunchesSingleProcessAndRejectsSecond()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AzLoginLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginLauncher = new StubAzureCliLoginLauncher(async _ =>
        {
            entered.TrySetResult();
            return await release.Task;
        });

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired");

        var firstTask = coordinator.TriggerAzLoginRecoveryAsync();
        await entered.Task;

        Assert.True(coordinator.IsLoginInProgress);
        Assert.False(tray.AzLoginEnabled);
        Assert.Equal(AuthRecoveryCoordinator.SigningInAzLoginLabel, tray.AzLoginLabel);

        var secondResult = await coordinator.TriggerAzLoginRecoveryAsync();
        Assert.Equal(AuthRecoveryOutcome.AlreadyInProgress, secondResult.Outcome);
        Assert.Equal(1, loginLauncher.CallCount);

        release.SetResult(new AzLoginLaunchResult(Succeeded: true, ExitCode: 0));
        var firstResult = await firstTask;

        Assert.Equal(AuthRecoveryOutcome.Succeeded, firstResult.Outcome);
        Assert.False(coordinator.IsLoginInProgress);
        Assert.True(tray.AzLoginEnabled);
        Assert.Equal(AuthRecoveryCoordinator.DefaultAzLoginLabel, tray.AzLoginLabel);
        Assert.Equal(1, loginLauncher.CallCount);

        // Subsequent launch after completion is allowed
        var thirdResult = await coordinator.TriggerAzLoginRecoveryAsync();
        Assert.Equal(AuthRecoveryOutcome.Succeeded, thirdResult.Outcome);
        Assert.Equal(2, loginLauncher.CallCount);
    }

    [Fact]
    public async Task RunAzLoginRequested_SuccessfulRecovery_InvalidatesCachesReacquiresTokenReResolvesIdentityAndRestoresHealthy()
    {
        var start = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var configService = new StubConfigService(OrgUrl);

        var tokenCall = 0;
        var innerTokenProvider = new StubInnerTokenProvider(_ =>
        {
            var current = Interlocked.Increment(ref tokenCall);
            return Task.FromResult(current == 1
                ? new AccessTokenResult("stale-token", start.AddHours(1))
                : new AccessTokenResult("fresh-token", start.AddHours(2)));
        });
        using var cachingTokenProvider = new CachingAzdoTokenProvider(innerTokenProvider, timeProvider);

        var allowRequests = false;
        var seenAuthHeaders = new List<string?>();
        var recoveredUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        using var authHandler = new AzdoAuthDelegatingHandler(cachingTokenProvider, tracker, timeProvider)
        {
            InnerHandler = new StubHttpMessageHandler((req, _) =>
            {
                seenAuthHeaders.Add(req.Headers.Authorization?.ToString());
                if (!allowRequests)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                var payload = $$"""
                {
                  "authenticatedUser": {
                    "id": "{{recoveredUserId}}",
                    "providerDisplayName": "Ada Recovered",
                    "properties": {
                      "Account": { "$type": "System.String", "$value": "ada@contoso.com" }
                    }
                  }
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
            })
        };
        using var httpClient = new HttpClient(authHandler);
        using var userIdentityService = new UserIdentityService(httpClient, tracker, timeProvider);

        var loginCompletedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginLauncher = new StubAzureCliLoginLauncher(_ =>
        {
            allowRequests = true;
            return Task.FromResult(new AzLoginLaunchResult(Succeeded: true, ExitCode: 0));
        });

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            cachingTokenProvider,
            userIdentityService,
            configService,
            loginLauncher,
            timeProvider);

        // Prime failed auth state via 401 -> AuthRequired / MfaOrSessionExpired
        await Assert.ThrowsAsync<AzdoAuthException>(() => userIdentityService.GetCurrentUserAsync(OrgUrl));
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);

        tray.StatusChanged += (_, e) =>
        {
            if (e.CurrentStatus == TrayStatus.Healthy)
            {
                loginCompletedTcs.TrySetResult();
            }
        };

        // Act: user clicks "Sign in with Azure CLI (az login)" in tray
        tray.RaiseRunAzLoginRequested();
        await loginCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, loginLauncher.CallCount);
        Assert.Equal(AuthState.Authenticated, tracker.CurrentState);
        Assert.False(coordinator.IsWarningActive);
        Assert.Null(coordinator.ActiveFailureKind);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);
        Assert.Equal("Bearer fresh-token", seenAuthHeaders.Last());

        // Identity cache now serves resolved user without another HTTP call
        var headerCountAfterRecovery = seenAuthHeaders.Count;
        var cachedIdentity = await userIdentityService.GetCurrentUserAsync(OrgUrl);
        Assert.Equal(recoveredUserId, cachedIdentity.Id);
        Assert.Equal("Ada Recovered", cachedIdentity.ProviderDisplayName);
        Assert.Equal(headerCountAfterRecovery, seenAuthHeaders.Count);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_InvalidatesBothTokenAndIdentityBeforeReacquiring()
    {
        var start = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.NotLoggedIn, "Not logged in");

        var result = await coordinator.TriggerAzLoginRecoveryAsync();

        Assert.Equal(AuthRecoveryOutcome.Succeeded, result.Outcome);
        Assert.NotNull(result.ResolvedUser);
        Assert.Equal(1, loginLauncher.CallCount);
        Assert.Equal(1, tokenProvider.InvalidateCount);
        Assert.Equal(1, tokenProvider.RefreshCount);
        Assert.Equal(1, identityService.InvalidateCount);
        Assert.Equal(1, identityService.GetCurrentUserCount);
        Assert.Equal(AuthState.Authenticated, tracker.CurrentState);
        Assert.False(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_AzLoginNonZeroExit_LeavesWarningActiveAndAuthExpired()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ =>
            Task.FromResult(new AzLoginLaunchResult(false, ExitCode: 1, FailureKind: AuthFailureKind.NotLoggedIn, ErrorMessage: "az login failed")));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired");

        var result = await coordinator.TriggerAzLoginRecoveryAsync();

        Assert.Equal(AuthRecoveryOutcome.LoginFailed, result.Outcome);
        Assert.Equal(AuthFailureKind.NotLoggedIn, result.FailureKind);
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        Assert.Equal(0, tokenProvider.InvalidateCount);
        Assert.Equal(0, identityService.InvalidateCount);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_AzCliNotFound_TransitionsToUnavailableAndKeepsWarningActive()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var realLauncherWithMissingAz = new AzureCliLoginLauncher(new NullExecutableResolver());

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            realLauncherWithMissingAz,
            timeProvider);

        var result = await coordinator.TriggerAzLoginRecoveryAsync();

        Assert.Equal(AuthRecoveryOutcome.LoginFailed, result.Outcome);
        Assert.Equal(AuthFailureKind.AzCliNotFound, result.FailureKind);
        Assert.Equal(AuthState.Unavailable, tracker.CurrentState);
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(AuthFailureKind.AzCliNotFound, coordinator.ActiveFailureKind);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_TokenReacquisitionFailure_LeavesWarningActiveAndAuthExpired()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider
        {
            RefreshException = new AzdoAuthException(AuthFailureKind.NotLoggedIn, "Still not signed in")
        };
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired");

        var result = await coordinator.TriggerAzLoginRecoveryAsync();

        Assert.Equal(AuthRecoveryOutcome.TokenAcquisitionFailed, result.Outcome);
        Assert.Equal(AuthFailureKind.NotLoggedIn, result.FailureKind);
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        Assert.Equal(0, identityService.GetCurrentUserCount);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_ConnectionData401Failure_LeavesWarningActiveAndAuthExpired()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService
        {
            GetCurrentUserException = new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, "connectionData 401")
        };
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired");

        var result = await coordinator.TriggerAzLoginRecoveryAsync();

        Assert.Equal(AuthRecoveryOutcome.IdentityResolutionFailed, result.Outcome);
        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, result.FailureKind);
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        Assert.Equal(AuthState.AuthRequired, tracker.CurrentState);
    }

    [Fact]
    public async Task TriggerAzLoginRecoveryAsync_Cancellation_ReturnsCancelledAndRestoresButton()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new AzLoginLaunchResult(true, 0);
        });

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        using var cts = new CancellationTokenSource();
        var recoveryTask = coordinator.TriggerAzLoginRecoveryAsync(cts.Token);
        cts.Cancel();

        var result = await recoveryTask;

        Assert.Equal(AuthRecoveryOutcome.Cancelled, result.Outcome);
        Assert.False(coordinator.IsLoginInProgress);
        Assert.True(tray.AzLoginEnabled);
        Assert.Equal(AuthRecoveryCoordinator.DefaultAzLoginLabel, tray.AzLoginLabel);
    }

    [Fact]
    public async Task StartAsync_SyncsPreExistingAuthWarningWithoutInitializingTray()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var tracker = new AuthStateTracker(timeProvider);
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.NotLoggedIn, "Pre-existing failure");

        using var tray = new FakeTrayController();
        var tokenProvider = new FakeCachingTokenProvider();
        var identityService = new FakeUserIdentityService();
        var configService = new StubConfigService(OrgUrl);
        var loginLauncher = new StubAzureCliLoginLauncher(_ => Task.FromResult(new AzLoginLaunchResult(true, 0)));

        using var coordinator = new AuthRecoveryCoordinator(
            tracker,
            tray,
            tokenProvider,
            identityService,
            configService,
            loginLauncher,
            timeProvider);

        await coordinator.StartAsync(CancellationToken.None);

        Assert.False(tray.IsInitialized);
        Assert.True(coordinator.IsWarningActive);
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        Assert.Single(tray.Alerts);
    }

    private sealed record RecordedAlert(string Title, string Message, TrayAction? ClickAction);

    private sealed class FakeTrayController : ITrayController
    {
        public TrayStatus CurrentStatus { get; private set; } = TrayStatus.Healthy;
        public DateTimeOffset? SnoozeUntil => null;
        public string TooltipText { get; private set; } = "Addor - Healthy";
        public bool IsInitialized { get; private set; }
        public bool AzLoginEnabled { get; private set; } = true;
        public string? AzLoginLabel { get; private set; } = AuthRecoveryCoordinator.DefaultAzLoginLabel;
        public List<RecordedAlert> Alerts { get; } = [];

        public event EventHandler<TrayActionEventArgs>? ActionRequested;
        public event EventHandler? CheckNowRequested { add { } remove { } }
        public event EventHandler? RecentMentionsRequested { add { } remove { } }
        public event EventHandler? SettingsRequested { add { } remove { } }
        public event EventHandler? RunAzLoginRequested;
        public event EventHandler? OpenLogsRequested { add { } remove { } }
        public event EventHandler? ExitRequested { add { } remove { } }
        public event EventHandler<TrayStatusChangedEventArgs>? StatusChanged;
        public event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged { add { } remove { } }

        public void Initialize() => IsInitialized = true;

        public void SetStatus(TrayStatus status, string? detail = null)
        {
            var previous = CurrentStatus;
            CurrentStatus = status;
            TooltipText = detail ?? status.ToString();
            if (previous != status)
            {
                StatusChanged?.Invoke(this, new TrayStatusChangedEventArgs(previous, status, null));
            }
        }

        public void Snooze(SnoozePreset preset) { }
        public void SnoozeUntilTime(DateTimeOffset until) { }
        public void ResumeFromSnooze() { }

        public void ShowWarningAlert(string title, string message, TrayAction? clickAction = null)
        {
            Alerts.Add(new RecordedAlert(title, message, clickAction));
        }

        public void SetAzLoginActionState(bool enabled, string? label = null)
        {
            AzLoginEnabled = enabled;
            if (!string.IsNullOrWhiteSpace(label))
            {
                AzLoginLabel = label;
            }
        }

        public void RaiseRunAzLoginRequested()
        {
            ActionRequested?.Invoke(this, new TrayActionEventArgs(TrayAction.RunAzLogin));
            RunAzLoginRequested?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() { }
    }

    private sealed class FakeCachingTokenProvider : ICachingAzdoTokenProvider
    {
        public int InvalidateCount { get; private set; }
        public int RefreshCount { get; private set; }
        public AzdoAuthException? RefreshException { get; set; }

        public Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new AccessTokenResult("tok", DateTimeOffset.UtcNow.AddHours(1)));

        public void Invalidate(string? staleAccessToken = null) => InvalidateCount++;

        public Task<AccessTokenResult> RefreshAccessTokenAsync(
            string? staleAccessToken = null,
            CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            if (RefreshException is not null)
            {
                throw RefreshException;
            }

            return Task.FromResult(new AccessTokenResult("fresh-tok", DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class FakeUserIdentityService : IUserIdentityService
    {
        public int InvalidateCount { get; private set; }
        public int GetCurrentUserCount { get; private set; }
        public AzdoAuthException? GetCurrentUserException { get; set; }

        public Task<AzdoUserIdentity> GetCurrentUserAsync(
            string organizationUrl,
            CancellationToken cancellationToken = default)
        {
            GetCurrentUserCount++;
            if (GetCurrentUserException is not null)
            {
                throw GetCurrentUserException;
            }

            return Task.FromResult(new AzdoUserIdentity(
                Guid.Parse("11111111-2222-3333-4444-555555555555"),
                "Ada Lovelace",
                "ada@contoso.com",
                organizationUrl,
                DateTimeOffset.UtcNow));
        }

        public void Invalidate(string? organizationUrl = null) => InvalidateCount++;
    }

    private sealed class StubConfigService(string organizationUrl) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current { get; } = new() { OrganizationUrl = organizationUrl };
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged { add { } remove { } }
        public AppConfig Load() => Current;
        public AppConfig Save(AppConfig config) => config;
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
    }

    private sealed class StubAzureCliLoginLauncher(
        Func<CancellationToken, Task<AzLoginLaunchResult>> handler) : IAzureCliLoginLauncher
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<AzLoginLaunchResult> LaunchInteractiveLoginAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            return handler(cancellationToken);
        }
    }

    private sealed class NullExecutableResolver : IAzCliExecutableResolver
    {
        public string? ResolveExecutablePath() => null;
    }

    private sealed class StubInnerTokenProvider(
        Func<CancellationToken, Task<AccessTokenResult>> handler) : IAzdoTokenProvider
    {
        public Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
            handler(cancellationToken);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
