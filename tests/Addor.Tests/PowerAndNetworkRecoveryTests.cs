using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.PullRequests;
using Addor.Reliability;
using Addor.Core.Reliability;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class PowerAndNetworkRecoveryTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherAuthorId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string OrgUrl = "https://dev.azure.com/contoso";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-power-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task Suspend_PausesBothPollersAndCancelsInFlightPollRequestsCleanly()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var systemEvents = new FakeSystemPowerAndNetworkEvents();
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl, PollIntervalSeconds = 30 });
        var identityService = new StubUserIdentityService(CreateIdentity());

        var workItemInFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workItemCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workItemClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = async (_, _, ct) =>
            {
                workItemInFlightStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    workItemCancelled.TrySetResult();
                    throw;
                }

                return [];
            }
        };

        var prInFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = async (_, _, _, ct) =>
            {
                prInFlightStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    prCancelled.TrySetResult();
                    throw;
                }

                return [];
            }
        };

        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        using var workItemPoller = new WorkItemMentionPoller(
            configService,
            identityService,
            workItemClient,
            new WorkItemMentionExtractor(),
            seenStore,
            timeProvider);

        var prChangeTracker = new PullRequestChangeTracker(seenStore, new PullRequestMentionExtractor());
        using var prPoller = new PullRequestPollingService(
            configService,
            identityService,
            prClient,
            prChangeTracker,
            timeProvider);

        var workItemResults = new ConcurrentQueue<WorkItemPollResult>();
        var workItemSignals = new SignalQueue();
        workItemPoller.PollCompleted += (_, e) =>
        {
            workItemResults.Enqueue(e.Result);
            workItemSignals.Release();
        };

        var prResults = new ConcurrentQueue<PullRequestPollResult>();
        var prSignals = new SignalQueue();
        prPoller.PollCompleted += (_, e) =>
        {
            prResults.Enqueue(e.Result);
            prSignals.Release();
        };

        using var recovery = new PowerAndNetworkRecoveryService(
            systemEvents,
            workItemPoller,
            prPoller,
            timeProvider: timeProvider,
            logger: NullLogger<PowerAndNetworkRecoveryService>.Instance);

        await recovery.StartAsync();
        await workItemPoller.StartAsync();
        await prPoller.StartAsync();

        await Task.WhenAll(
            workItemInFlightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            prInFlightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(workItemPoller.IsPolling);
        Assert.True(prPoller.IsPolling);

        systemEvents.RaisePowerMode(SystemPowerMode.Suspend);

        await Task.WhenAll(
            workItemCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            prCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5)),
            prSignals.WaitNextAsync(TimeSpan.FromSeconds(5)));

        Assert.True(workItemResults.TryDequeue(out var wiResult));
        Assert.Equal(WorkItemPollOutcome.Cancelled, wiResult.Outcome);
        Assert.True(prResults.TryDequeue(out var prResult));
        Assert.Equal(PullRequestPollOutcome.Cancelled, prResult.Outcome);

        // Advancing time while suspended must not trigger any polling ticks or timers.
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);

        Assert.Equal(0, workItemSignals.AvailableCount);
        Assert.Equal(0, prSignals.AvailableCount);
        Assert.Equal(0, timeProvider.ActiveTimerCount);

        await workItemPoller.StopAsync();
        await prPoller.StopAsync();
        await recovery.StopAsync();
    }

    [Fact]
    public async Task Resume_WaitsSettleDelay_ResetsBackoff_AndTriggersSingleCatchUpPoll()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var systemEvents = new FakeSystemPowerAndNetworkEvents();
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl, PollIntervalSeconds = 30 });
        var identityService = new StubUserIdentityService(CreateIdentity());
        using var tray = new FakeTrayController();
        var healthReporter = new PollingHealthCoordinator(tray);

        var workItemCallCount = 0;
        var shouldFailWorkItems = true;
        var workItemClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = (_, _, _) =>
            {
                Interlocked.Increment(ref workItemCallCount);
                if (shouldFailWorkItems)
                {
                    throw new HttpRequestException("Offline", null, HttpStatusCode.ServiceUnavailable);
                }

                return Task.FromResult<IReadOnlyList<int>>([]);
            }
        };

        var prCallCount = 0;
        var shouldFailPrs = true;
        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
            {
                Interlocked.Increment(ref prCallCount);
                if (shouldFailPrs)
                {
                    throw new HttpRequestException("Offline", null, HttpStatusCode.ServiceUnavailable);
                }

                return Task.FromResult<IReadOnlyList<PullRequestInfo>>([]);
            }
        };

        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        using var workItemPoller = new WorkItemMentionPoller(
            configService,
            identityService,
            workItemClient,
            new WorkItemMentionExtractor(),
            seenStore,
            timeProvider,
            backoffState: new PollingBackoffState(jitterFactor: 0.0),
            healthReporter: healthReporter);

        var prChangeTracker = new PullRequestChangeTracker(seenStore, new PullRequestMentionExtractor());
        using var prPoller = new PullRequestPollingService(
            configService,
            identityService,
            prClient,
            prChangeTracker,
            timeProvider,
            backoffState: new PollingBackoffState(jitterFactor: 0.0),
            healthReporter: healthReporter);

        var workItemSignals = new SignalQueue();
        workItemPoller.PollCompleted += (_, _) => workItemSignals.Release();
        var prSignals = new SignalQueue();
        prPoller.PollCompleted += (_, _) => prSignals.Release();

        using var recovery = new PowerAndNetworkRecoveryService(
            systemEvents,
            workItemPoller,
            prPoller,
            healthReporter,
            timeProvider,
            settleDelay: TimeSpan.FromSeconds(7));

        await recovery.StartAsync();
        await workItemPoller.StartAsync();
        await prPoller.StartAsync();

        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, workItemPoller.ConsecutiveTransientFailures);
        Assert.Equal(1, prPoller.ConsecutiveTransientFailures);
        Assert.True(healthReporter.IsDegraded);

        systemEvents.RaisePowerMode(SystemPowerMode.Suspend);
        await Task.Delay(30);

        shouldFailWorkItems = false;
        shouldFailPrs = false;

        systemEvents.RaisePowerMode(SystemPowerMode.Resume);

        // Before 7s settle delay elapses, no catch-up poll occurs.
        timeProvider.Advance(TimeSpan.FromSeconds(6));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref workItemCallCount));
        Assert.Equal(1, Volatile.Read(ref prCallCount));

        // Completing the 7s settle delay resets backoff and fires a single catch-up poll.
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref workItemCallCount));
        Assert.Equal(2, Volatile.Read(ref prCallCount));
        Assert.Equal(0, workItemPoller.ConsecutiveTransientFailures);
        Assert.Equal(0, prPoller.ConsecutiveTransientFailures);
        Assert.Null(workItemPoller.CurrentBackoffDelay);
        Assert.Null(prPoller.CurrentBackoffDelay);
        Assert.False(healthReporter.IsDegraded);

        // No extra duplicate catch-up poll fires right after.
        await Task.Delay(50);
        Assert.Equal(2, Volatile.Read(ref workItemCallCount));
        Assert.Equal(2, Volatile.Read(ref prCallCount));

        await workItemPoller.StopAsync();
        await prPoller.StopAsync();
        await recovery.StopAsync();
    }

    [Fact]
    public async Task RapidResumeAndNetworkRestore_CoalescesIntoSingleCatchUpPollWithNoDuplicateAlertsOrLeakedTimers()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var systemEvents = new FakeSystemPowerAndNetworkEvents();
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl, PollIntervalSeconds = 30 });
        var identityService = new StubUserIdentityService(CreateIdentity());

        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        seenStore.MarkInitialized();

        var workItemCallCount = 0;
        var emitMentionNow = false;
        var workItemClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = (_, _, _) =>
            {
                Interlocked.Increment(ref workItemCallCount);
                return Task.FromResult<IReadOnlyList<int>>(emitMentionNow ? [501] : []);
            },
            OnGetWorkItemMetadataAsync = (_, _, _, _) => Task.FromResult<IReadOnlyList<WorkItemMetadata>>(
                [new WorkItemMetadata
                {
                    Id = 501,
                    Title = "Fix wake recovery",
                    WorkItemType = "Task",
                    TeamProject = "Alpha",
                    HtmlUrl = "https://dev.azure.com/contoso/Alpha/_workitems/edit/501"
                }]),
            OnGetWorkItemCommentsAsync = (_, _, _, _) => Task.FromResult<IReadOnlyList<WorkItemComment>>(
                [new WorkItemComment
                {
                    Id = 9001,
                    WorkItemId = 501,
                    Text = $"@<{CurrentUserId}> check after wake",
                    AuthorId = OtherAuthorId.ToString(),
                    AuthorDisplayName = "Other",
                    CreatedAt = timeProvider.GetUtcNow(),
                    Mentions = [new WorkItemCommentMention { TargetId = CurrentUserId.ToString() }]
                }])
        };

        var prCallCount = 0;
        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
            {
                Interlocked.Increment(ref prCallCount);
                return Task.FromResult<IReadOnlyList<PullRequestInfo>>([]);
            }
        };

        using var workItemPoller = new WorkItemMentionPoller(
            configService,
            identityService,
            workItemClient,
            new WorkItemMentionExtractor(),
            seenStore,
            timeProvider);

        var prChangeTracker = new PullRequestChangeTracker(seenStore, new PullRequestMentionExtractor());
        using var prPoller = new PullRequestPollingService(
            configService,
            identityService,
            prClient,
            prChangeTracker,
            timeProvider);

        var detectedBatches = new ConcurrentQueue<IReadOnlyList<WorkItemMention>>();
        workItemPoller.MentionsDetected += (_, e) => detectedBatches.Enqueue(e.Mentions);

        var workItemSignals = new SignalQueue();
        workItemPoller.PollCompleted += (_, _) => workItemSignals.Release();
        var prSignals = new SignalQueue();
        prPoller.PollCompleted += (_, _) => prSignals.Release();

        using var recovery = new PowerAndNetworkRecoveryService(
            systemEvents,
            workItemPoller,
            prPoller,
            timeProvider: timeProvider,
            settleDelay: TimeSpan.FromSeconds(7));

        await recovery.StartAsync();
        await workItemPoller.StartAsync();
        await prPoller.StartAsync();

        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref workItemCallCount));
        Assert.Equal(1, Volatile.Read(ref prCallCount));

        systemEvents.RaisePowerMode(SystemPowerMode.Suspend);
        await Task.Delay(30);

        emitMentionNow = true;
        systemEvents.RaisePowerMode(SystemPowerMode.Resume);
        Assert.Equal(1, timeProvider.ActiveTimerCount);

        // 2s later, Windows reports network availability restored; settle timer must coalesce (still 1 timer).
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        systemEvents.RaiseNetworkAvailability(true);
        Assert.Equal(1, timeProvider.ActiveTimerCount);

        // At +5s (7s after initial Resume, only 5s after NetworkAvailabilityChanged), still no poll fires.
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref workItemCallCount));
        Assert.Equal(1, Volatile.Read(ref prCallCount));

        // At +2s more (7s after NetworkAvailabilityChanged), exactly one catch-up poll fires.
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref workItemCallCount));
        Assert.Equal(2, Volatile.Read(ref prCallCount));
        var batch = Assert.Single(detectedBatches);
        Assert.Single(batch);

        await workItemPoller.StopAsync();
        await prPoller.StopAsync();
        await recovery.StopAsync();

        Assert.Equal(0, timeProvider.ActiveTimerCount);
    }

    [Fact]
    public async Task NetworkDropAndRestore_CancelsInFlightPollAndResumesNormalPeriodicPollingAfterSettle()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var systemEvents = new FakeSystemPowerAndNetworkEvents();
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl, PollIntervalSeconds = 30 });
        var identityService = new StubUserIdentityService(CreateIdentity());

        var blockFirstPoll = true;
        var inFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workItemCallCount = 0;

        var workItemClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = async (_, _, ct) =>
            {
                Interlocked.Increment(ref workItemCallCount);
                if (blockFirstPoll)
                {
                    inFlightStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        inFlightCancelled.TrySetResult();
                        throw;
                    }
                }

                return [];
            }
        };

        var prCallCount = 0;
        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
            {
                Interlocked.Increment(ref prCallCount);
                return Task.FromResult<IReadOnlyList<PullRequestInfo>>([]);
            }
        };

        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        using var workItemPoller = new WorkItemMentionPoller(
            configService,
            identityService,
            workItemClient,
            new WorkItemMentionExtractor(),
            seenStore,
            timeProvider);

        var prChangeTracker = new PullRequestChangeTracker(seenStore, new PullRequestMentionExtractor());
        using var prPoller = new PullRequestPollingService(
            configService,
            identityService,
            prClient,
            prChangeTracker,
            timeProvider);

        var workItemSignals = new SignalQueue();
        workItemPoller.PollCompleted += (_, _) => workItemSignals.Release();
        var prSignals = new SignalQueue();
        prPoller.PollCompleted += (_, _) => prSignals.Release();

        using var recovery = new PowerAndNetworkRecoveryService(
            systemEvents,
            workItemPoller,
            prPoller,
            timeProvider: timeProvider,
            settleDelay: TimeSpan.FromSeconds(7));

        await recovery.StartAsync();
        await workItemPoller.StartAsync();
        await prPoller.StartAsync();

        await inFlightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));

        systemEvents.RaiseNetworkAvailability(false);

        await inFlightCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));

        // While network is down, advancing time does not poll.
        timeProvider.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref workItemCallCount));
        Assert.Equal(1, Volatile.Read(ref prCallCount));

        blockFirstPoll = false;
        systemEvents.RaiseNetworkAvailability(true);

        // Advance settle delay (7s) -> single catch-up poll.
        timeProvider.Advance(TimeSpan.FromSeconds(7));
        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref workItemCallCount));
        Assert.Equal(2, Volatile.Read(ref prCallCount));

        // Wait until both pollers arm their normal 30s interval wait timers, then advance 30s.
        await timeProvider.WaitForTimersAsync(2, TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromSeconds(30));

        await workItemSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        await prSignals.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref workItemCallCount));
        Assert.Equal(3, Volatile.Read(ref prCallCount));

        await workItemPoller.StopAsync();
        await prPoller.StopAsync();
        await recovery.StopAsync();
    }

    [Fact]
    public async Task RapidSuspendResumeSuspend_CancelsPendingSettleTimerAndDoesNotPollWhileAsleep()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var systemEvents = new FakeSystemPowerAndNetworkEvents();
        var workItemPoller = new RecordingWorkItemPoller();
        var prPoller = new RecordingPrPoller();

        using var recovery = new PowerAndNetworkRecoveryService(
            systemEvents,
            workItemPoller,
            prPoller,
            timeProvider: timeProvider,
            settleDelay: TimeSpan.FromSeconds(7));

        await recovery.StartAsync();

        systemEvents.RaisePowerMode(SystemPowerMode.Suspend);
        Assert.Equal(1, workItemPoller.SuspendCount);
        Assert.Equal(1, prPoller.SuspendCount);

        systemEvents.RaisePowerMode(SystemPowerMode.Resume);
        Assert.Equal(1, timeProvider.ActiveTimerCount);

        timeProvider.Advance(TimeSpan.FromSeconds(3));
        systemEvents.RaisePowerMode(SystemPowerMode.Suspend);
        Assert.Equal(2, workItemPoller.SuspendCount);
        Assert.Equal(2, prPoller.SuspendCount);
        Assert.Equal(0, timeProvider.ActiveTimerCount);

        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(50);

        Assert.Equal(0, workItemPoller.ResumeCount);
        Assert.Equal(0, prPoller.ResumeCount);

        await recovery.StopAsync();
    }

    [Fact]
    public async Task StopAndDispose_UnsubscribesHandlersCleanlyAndIgnoresSubsequentEvents()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var systemEvents = new FakeSystemPowerAndNetworkEvents();
        var workItemPoller = new RecordingWorkItemPoller();
        var prPoller = new RecordingPrPoller();

        var recovery = new PowerAndNetworkRecoveryService(
            systemEvents,
            workItemPoller,
            prPoller,
            timeProvider: timeProvider,
            settleDelay: TimeSpan.FromSeconds(7));

        await recovery.StartAsync();
        Assert.Equal(1, systemEvents.PowerSubscriberCount);
        Assert.Equal(1, systemEvents.NetworkSubscriberCount);

        systemEvents.RaisePowerMode(SystemPowerMode.Resume);
        Assert.Equal(1, timeProvider.ActiveTimerCount);

        await recovery.StopAsync();
        Assert.Equal(0, systemEvents.PowerSubscriberCount);
        Assert.Equal(0, systemEvents.NetworkSubscriberCount);
        Assert.Equal(0, timeProvider.ActiveTimerCount);

        // Subsequent events after StopAsync are ignored.
        systemEvents.RaisePowerMode(SystemPowerMode.Suspend);
        systemEvents.RaisePowerMode(SystemPowerMode.Resume);
        systemEvents.RaiseNetworkAvailability(false);
        systemEvents.RaiseNetworkAvailability(true);
        timeProvider.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(0, workItemPoller.SuspendCount);
        Assert.Equal(0, workItemPoller.ResumeCount);
        Assert.Equal(0, prPoller.SuspendCount);
        Assert.Equal(0, prPoller.ResumeCount);

        recovery.Dispose();
        recovery.Dispose(); // idempotent
        Assert.Equal(1, systemEvents.DisposeCount);

        // StopAsync after Dispose does not throw.
        await recovery.StopAsync();
    }

    [Fact]
    public async Task ResumePolling_WhenRunningAndNotSuspended_ResetsBackoffAndTriggersImmediateCatchUpPoll()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl, PollIntervalSeconds = 60 });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);

        var workItemCalls = 0;
        var shouldFail = true;
        var workItemClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = (_, _, _) =>
            {
                Interlocked.Increment(ref workItemCalls);
                if (shouldFail)
                {
                    throw new HttpRequestException("Transient", null, HttpStatusCode.ServiceUnavailable);
                }

                return Task.FromResult<IReadOnlyList<int>>([]);
            }
        };

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            workItemClient,
            new WorkItemMentionExtractor(),
            seenStore,
            timeProvider,
            backoffState: new PollingBackoffState(jitterFactor: 0.0));

        var signals = new SignalQueue();
        poller.PollCompleted += (_, _) => signals.Release();

        await poller.StartAsync();
        await signals.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, poller.ConsecutiveTransientFailures);

        await timeProvider.WaitForTimersAsync(1, TimeSpan.FromSeconds(5));
        shouldFail = false;

        poller.ResumePolling(triggerImmediateCatchUp: true);

        await signals.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref workItemCalls));
        Assert.Equal(0, poller.ConsecutiveTransientFailures);
        Assert.Null(poller.CurrentBackoffDelay);

        await poller.StopAsync();
    }

    [Fact]
    public async Task AppHostBuilder_ResolvesPowerAndNetworkRecoveryServiceAndSystemEvents()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var notificationPath = Path.Combine(_tempDir, "notifications.json");

        using var host = AppHostBuilder.BuildHost([], _tempDir, configPath, seenPath, notificationPath);

        var systemEvents = host.Services.GetRequiredService<ISystemPowerAndNetworkEvents>();
        var recoveryService = host.Services.GetRequiredService<PowerAndNetworkRecoveryService>();

        Assert.IsType<WindowsSystemPowerAndNetworkEvents>(systemEvents);
        Assert.NotNull(recoveryService);

        await host.StartAsync();
        await host.StopAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static AzdoUserIdentity CreateIdentity() =>
        new(CurrentUserId, "Current User", "current@contoso.com", OrgUrl, DateTimeOffset.UtcNow);

    private sealed class FakeSystemPowerAndNetworkEvents : ISystemPowerAndNetworkEvents
    {
        private EventHandler<SystemPowerModeEventArgs>? _powerModeChanged;
        private EventHandler<NetworkAvailabilityEventArgs>? _networkAvailabilityChanged;

        public event EventHandler<SystemPowerModeEventArgs>? PowerModeChanged
        {
            add
            {
                _powerModeChanged += value;
                PowerSubscriberCount++;
            }
            remove
            {
                _powerModeChanged -= value;
                PowerSubscriberCount = Math.Max(0, PowerSubscriberCount - 1);
            }
        }

        public event EventHandler<NetworkAvailabilityEventArgs>? NetworkAvailabilityChanged
        {
            add
            {
                _networkAvailabilityChanged += value;
                NetworkSubscriberCount++;
            }
            remove
            {
                _networkAvailabilityChanged -= value;
                NetworkSubscriberCount = Math.Max(0, NetworkSubscriberCount - 1);
            }
        }

        public bool IsNetworkAvailable { get; set; } = true;

        public int PowerSubscriberCount { get; private set; }

        public int NetworkSubscriberCount { get; private set; }

        public int DisposeCount { get; private set; }

        public void RaisePowerMode(SystemPowerMode mode) =>
            _powerModeChanged?.Invoke(this, new SystemPowerModeEventArgs(mode));

        public void RaiseNetworkAvailability(bool isAvailable)
        {
            IsNetworkAvailable = isAvailable;
            _networkAvailabilityChanged?.Invoke(this, new NetworkAvailabilityEventArgs(isAvailable));
        }

        public void Dispose() => DisposeCount++;
    }

    private sealed class RecordingWorkItemPoller : IWorkItemMentionPoller
    {
        public bool IsRunning => true;
        public bool IsPolling => false;
        public int SuspendCount { get; private set; }
        public int ResumeCount { get; private set; }
        public bool? LastTriggerImmediateCatchUp { get; private set; }

        public event EventHandler<WorkItemMentionsDetectedEventArgs>? MentionsDetected { add { } remove { } }
        public event EventHandler<WorkItemAssignmentAlertsDetectedEventArgs>? AssignmentAlertsDetected { add { } remove { } }
        public event EventHandler<WorkItemPollCompletedEventArgs>? PollCompleted { add { } remove { } }

        public Task<WorkItemPollResult> PollOnceAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void SuspendPolling() => SuspendCount++;

        public void ResumePolling(bool triggerImmediateCatchUp = true)
        {
            ResumeCount++;
            LastTriggerImmediateCatchUp = triggerImmediateCatchUp;
        }
    }

    private sealed class RecordingPrPoller : IPullRequestPollingService
    {
        public bool IsRunning => true;
        public bool IsPolling => false;
        public int SuspendCount { get; private set; }
        public int ResumeCount { get; private set; }
        public bool? LastTriggerImmediateCatchUp { get; private set; }

        public event EventHandler<PullRequestMentionsDetectedEventArgs>? MentionsDetected { add { } remove { } }
        public event EventHandler<PullRequestReviewerAlertsDetectedEventArgs>? ReviewerAlertsDetected { add { } remove { } }
        public event EventHandler<PullRequestOwnedCommentAlertsDetectedEventArgs>? OwnedPrCommentAlertsDetected { add { } remove { } }
        public event EventHandler<PullRequestPollCompletedEventArgs>? PollCompleted { add { } remove { } }

        public Task<PullRequestPollResult> PollOnceAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void SuspendPolling() => SuspendCount++;

        public void ResumePolling(bool triggerImmediateCatchUp = true)
        {
            ResumeCount++;
            LastTriggerImmediateCatchUp = triggerImmediateCatchUp;
        }
    }

    private sealed class StubConfigService(AppConfig initialConfig) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current { get; } = initialConfig;
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged { add { } remove { } }
        public AppConfig Load() => Current;
        public AppConfig Save(AppConfig config) => config;
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
    }

    private sealed class StubUserIdentityService(AzdoUserIdentity identity) : IUserIdentityService
    {
        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(identity);

        public void Invalidate(string? organizationUrl = null) { }
    }

    private sealed class DelegateWorkItemApiClient : IWorkItemApiClient
    {
        public Func<string, string?, CancellationToken, Task<IReadOnlyList<int>>>? OnQueryRecentMentionWorkItemIdsAsync { get; init; }
        public Func<string, string?, IEnumerable<int>, CancellationToken, Task<IReadOnlyList<WorkItemMetadata>>>? OnGetWorkItemMetadataAsync { get; init; }
        public Func<string, string, int, CancellationToken, Task<IReadOnlyList<WorkItemComment>>>? OnGetWorkItemCommentsAsync { get; init; }

        public Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
            string organizationUrl,
            string? project,
            CancellationToken cancellationToken = default) =>
            OnQueryRecentMentionWorkItemIdsAsync is not null
                ? OnQueryRecentMentionWorkItemIdsAsync(organizationUrl, project, cancellationToken)
                : Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
            string organizationUrl,
            string? project,
            IEnumerable<int> workItemIds,
            CancellationToken cancellationToken = default) =>
            OnGetWorkItemMetadataAsync is not null
                ? OnGetWorkItemMetadataAsync(organizationUrl, project, workItemIds, cancellationToken)
                : Task.FromResult<IReadOnlyList<WorkItemMetadata>>([]);

        public Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
            string organizationUrl,
            string project,
            int workItemId,
            CancellationToken cancellationToken = default) =>
            OnGetWorkItemCommentsAsync is not null
                ? OnGetWorkItemCommentsAsync(organizationUrl, project, workItemId, cancellationToken)
                : Task.FromResult<IReadOnlyList<WorkItemComment>>([]);
    }

    private sealed class DelegatePrClient : IAzureDevOpsPrClient
    {
        public Func<string, string?, string?, CancellationToken, Task<IReadOnlyList<PullRequestInfo>>>? OnGetActivePullRequestsAsync { get; init; }

        public Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
            string organizationUrl,
            string? project = null,
            string? repositoryId = null,
            CancellationToken cancellationToken = default) =>
            OnGetActivePullRequestsAsync is not null
                ? OnGetActivePullRequestsAsync(organizationUrl, project, repositoryId, cancellationToken)
                : Task.FromResult<IReadOnlyList<PullRequestInfo>>([]);

        public Task<IReadOnlyList<PullRequestThread>> GetPullRequestThreadsAsync(
            string organizationUrl,
            string? project,
            string repositoryId,
            int pullRequestId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PullRequestThread>>([]);
    }

    private sealed class FakeTrayController : ITrayController
    {
        public TrayStatus CurrentStatus { get; private set; } = TrayStatus.Healthy;
        public DateTimeOffset? SnoozeUntil => null;
        public string TooltipText { get; private set; } = string.Empty;
        public int UnreadCount { get; private set; }
        public bool IsInitialized => false;

        public event EventHandler<TrayActionEventArgs>? ActionRequested { add { } remove { } }
        public event EventHandler? CheckNowRequested { add { } remove { } }
        public event EventHandler? RecentMentionsRequested { add { } remove { } }
        public event EventHandler? SettingsRequested { add { } remove { } }
        public event EventHandler? RunAzLoginRequested { add { } remove { } }
        public event EventHandler? OpenLogsRequested { add { } remove { } }
        public event EventHandler? ExitRequested { add { } remove { } }
        public event EventHandler<TrayStatusChangedEventArgs>? StatusChanged;
        public event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged { add { } remove { } }

        public void Initialize() { }
        public void SetUnreadCount(int count) => UnreadCount = count;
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
        public void ShowWarningAlert(string title, string message, TrayAction? clickAction = null) { }
        public void SetAzLoginActionState(bool enabled, string? label = null) { }
        public void Dispose() { }
    }

    private sealed class SignalQueue
    {
        private readonly SemaphoreSlim _semaphore = new(0);

        public int AvailableCount => _semaphore.CurrentCount;

        public void Release() => _semaphore.Release();

        public async Task WaitNextAsync(TimeSpan timeout)
        {
            var acquired = await _semaphore.WaitAsync(timeout);
            Assert.True(acquired, $"Timed out waiting {timeout} for completion signal.");
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private readonly SemaphoreSlim _timerArmedSignal = new(0);
        private DateTimeOffset _utcNow = initialUtcNow;

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock)
                {
                    return _timers.Count;
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public async Task WaitForTimersAsync(int expectedCount, TimeSpan timeout)
        {
            var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (ActiveTimerCount < expectedCount)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    Assert.Fail($"Timed out waiting for {expectedCount} active timer(s); actual: {ActiveTimerCount}.");
                }

                await _timerArmedSignal.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(remaining, 100)));
            }
        }

        public void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

            List<(TimerCallback Callback, object? State)> dueCallbacks = [];
            lock (_lock)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    if (timer.TryFireLocked(_utcNow, out var cb, out var st))
                    {
                        dueCallbacks.Add((cb!, st));
                    }
                }
            }

            foreach (var (callback, state) in dueCallbacks)
            {
                ThreadPool.QueueUserWorkItem(static tuple =>
                {
                    var (cb, st) = ((TimerCallback, object?))tuple!;
                    cb(st);
                }, (callback, state));
            }
        }

        private void SignalTimerArmed() => _timerArmedSignal.Release();

        private void RemoveTimer(FakeTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _nextFireUtc;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var fireImmediately = false;
                var signalArmed = false;

                lock (owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        _nextFireUtc = null;
                    }
                    else if (dueTime <= TimeSpan.Zero)
                    {
                        _nextFireUtc = period != Timeout.InfiniteTimeSpan && period > TimeSpan.Zero
                            ? owner._utcNow + period
                            : null;
                        fireImmediately = true;
                    }
                    else
                    {
                        _nextFireUtc = owner._utcNow + dueTime;
                        signalArmed = true;
                    }
                }

                if (signalArmed)
                {
                    owner.SignalTimerArmed();
                }

                if (fireImmediately)
                {
                    ThreadPool.QueueUserWorkItem(static tuple =>
                    {
                        var (cb, st) = ((TimerCallback, object?))tuple!;
                        cb(st);
                    }, (callback, state));
                }

                return true;
            }

            public bool TryFireLocked(DateTimeOffset now, out TimerCallback? cb, out object? st)
            {
                if (_disposed || _nextFireUtc is null || now < _nextFireUtc.Value)
                {
                    cb = null;
                    st = null;
                    return false;
                }

                _nextFireUtc = _period != Timeout.InfiniteTimeSpan && _period > TimeSpan.Zero
                    ? _nextFireUtc.Value + _period
                    : null;

                cb = callback;
                st = state;
                return true;
            }

            public void Dispose()
            {
                lock (owner._lock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    _nextFireUtc = null;
                }

                owner.RemoveTimer(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
