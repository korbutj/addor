using System.Collections.Concurrent;
using Addor.Core.Configuration;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests.Triage;

public sealed class NotificationCoordinatorTriageTests
{
    private static readonly TimeSpan AsyncWaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task TriageDisabled_DispatchesSynchronouslyWithoutCallingClassifierAndLeavesCategoryUnknown()
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher();
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = false
        });
        var classifier = new DelegateTriageClassifier((_, _, _) =>
            throw new InvalidOperationException("Classifier must not be called when triage is disabled."));

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier);

        await coordinator.StartAsync(CancellationToken.None);

        wiPoller.RaiseMentions(CreateWorkItemMention(101, 1, "@me please check"));

        Assert.Equal(0, classifier.TotalCalls);
        var added = Assert.Single(notificationService.Mentions);
        var dispatched = Assert.Single(dispatcher.DispatchedMentions);
        Assert.Equal(NotificationTriageCategory.Unknown, added.TriageCategory);
        Assert.Equal(NotificationTriageCategory.Unknown, dispatched.TriageCategory);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TriageEnabled_ClassifiesBeforeAddMentionsAndDispatch()
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 2);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 8,
            TriageFallbackCategory = NotificationTriageCategory.H00man
        });

        var bothStarted = new SemaphoreSlim(0, 2);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var classifier = new DelegateTriageClassifier(async (notification, _, ct) =>
        {
            bothStarted.Release();
            await releaseGate.Task.WaitAsync(ct);
            return notification.SourceKind == NotificationSourceKind.PullRequest
                ? NotificationTriageCategory.Ai
                : NotificationTriageCategory.H00man;
        });

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier);

        await coordinator.StartAsync(CancellationToken.None);

        prPoller.RaiseMentions(CreatePrMention(201, 1, 10, "Fix typo 'teh'"));
        wiPoller.RaiseMentions(CreateWorkItemMention(102, 2, "Approve architecture decision"));

        Assert.True(await bothStarted.WaitAsync(AsyncWaitTimeout));
        Assert.True(await bothStarted.WaitAsync(AsyncWaitTimeout));

        // Pre-dispatch invariant: neither AddMentions nor Dispatch has fired while classification is in flight.
        Assert.Empty(notificationService.Mentions);
        Assert.Empty(dispatcher.DispatchedMentions);

        releaseGate.SetResult();
        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);

        Assert.Equal(2, notificationService.Mentions.Count);
        Assert.Equal(2, dispatcher.DispatchedMentions.Count);

        var prVm = Assert.Single(dispatcher.DispatchedMentions, m => m.SourceKind == NotificationSourceKind.PullRequest);
        var wiVm = Assert.Single(dispatcher.DispatchedMentions, m => m.SourceKind == NotificationSourceKind.WorkItem);
        Assert.Equal(NotificationTriageCategory.Ai, prVm.TriageCategory);
        Assert.Equal(NotificationTriageCategory.H00man, wiVm.TriageCategory);
        Assert.Equal(NotificationTriageCategory.Ai, notificationService.FindById(prVm.Id)?.TriageCategory);
        Assert.Equal(NotificationTriageCategory.H00man, notificationService.FindById(wiVm.Id)?.TriageCategory);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(NotificationTriageCategory.H00man)]
    [InlineData(NotificationTriageCategory.Ai)]
    public async Task TriageEnabled_WhenClassifierThrowsOrTimesOut_FallsBackAndNeverDropsNotifications(
        NotificationTriageCategory fallbackCategory)
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 2);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageFallbackCategory = fallbackCategory
        });

        var classifier = new DelegateTriageClassifier((notification, _, _) =>
        {
            if (notification.ItemId == 101)
            {
                throw new InvalidOperationException("Simulated classifier failure");
            }

            // Simulate per-item timeout cancellation while coordinator shutdown token remains uncancelled.
            throw new OperationCanceledException("Simulated item timeout");
        });

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier);

        await coordinator.StartAsync(CancellationToken.None);

        wiPoller.RaiseMentions(
            CreateWorkItemMention(101, 1, "Throwing item"),
            CreateWorkItemMention(102, 2, "Timed out item"));

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);

        Assert.Equal(2, notificationService.Mentions.Count);
        Assert.Equal(2, dispatcher.DispatchedMentions.Count);
        Assert.All(dispatcher.DispatchedMentions, m => Assert.Equal(fallbackCategory, m.TriageCategory));

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TriageEnabled_EnforcesBoundedConcurrencyOnLargeBatch()
    {
        const int maxConcurrency = 2;
        const int batchSize = 6;

        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: batchSize);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true
        });

        var enteredSignal = new SemaphoreSlim(0, batchSize);
        var pendingGates = new ConcurrentQueue<TaskCompletionSource<NotificationTriageCategory>>();
        var currentConcurrency = 0;
        var maxObservedConcurrency = 0;

        var classifier = new DelegateTriageClassifier(async (notification, _, ct) =>
        {
            var active = Interlocked.Increment(ref currentConcurrency);
            UpdateMax(ref maxObservedConcurrency, active);

            var tcs = new TaskCompletionSource<NotificationTriageCategory>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingGates.Enqueue(tcs);
            enteredSignal.Release();

            try
            {
                return await tcs.Task.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref currentConcurrency);
            }
        });

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier,
            maxTriageConcurrency: maxConcurrency);

        await coordinator.StartAsync(CancellationToken.None);

        var batch = Enumerable.Range(1, batchSize)
            .Select(i => CreateWorkItemMention(300 + i, i, $"Comment {i}"))
            .ToArray();
        wiPoller.RaiseMentions(batch);

        // First wave: exactly maxConcurrency calls enter; remaining calls wait on the semaphore.
        for (var i = 0; i < maxConcurrency; i++)
        {
            Assert.True(await enteredSignal.WaitAsync(AsyncWaitTimeout));
        }

        Assert.Equal(maxConcurrency, Volatile.Read(ref currentConcurrency));
        Assert.Equal(maxConcurrency, classifier.TotalCalls);

        // Complete pending calls in waves as new slots open until all batchSize complete.
        var completed = 0;
        while (completed < batchSize)
        {
            if (pendingGates.TryDequeue(out var gate))
            {
                gate.SetResult(completed % 2 == 0
                    ? NotificationTriageCategory.Ai
                    : NotificationTriageCategory.H00man);
                completed++;
                if (completed + maxConcurrency <= batchSize)
                {
                    Assert.True(await enteredSignal.WaitAsync(AsyncWaitTimeout));
                }
            }
            else
            {
                Assert.True(await enteredSignal.WaitAsync(AsyncWaitTimeout));
            }
        }

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);

        Assert.Equal(maxConcurrency, Volatile.Read(ref maxObservedConcurrency));
        Assert.Equal(batchSize, classifier.TotalCalls);
        Assert.Equal(batchSize, dispatcher.DispatchedMentions.Count);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsyncOrDispose_CancelsInFlightClassificationCleanlyWithoutDispatch(bool disposeDirectly)
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher();
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true
        });

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var classifier = new DelegateTriageClassifier(async (_, _, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                throw;
            }
            return NotificationTriageCategory.Ai;
        });

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier);

        await coordinator.StartAsync(CancellationToken.None);

        wiPoller.RaiseMentions(CreateWorkItemMention(501, 1, "In-flight triage"));
        await started.Task.WaitAsync(AsyncWaitTimeout);

        if (disposeDirectly)
        {
            coordinator.Dispose();
        }
        else
        {
            await coordinator.StopAsync(CancellationToken.None);
        }

        await cancelled.Task.WaitAsync(AsyncWaitTimeout);

        Assert.Empty(notificationService.Mentions);
        Assert.Empty(dispatcher.DispatchedMentions);
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, candidate, current) != current);
    }

    private static WorkItemMention CreateWorkItemMention(int workItemId, int commentId, string snippet) => new()
    {
        MentionKey = WorkItemMention.CreateMentionKey(workItemId, commentId),
        WorkItemId = workItemId,
        WorkItemType = "Bug",
        Title = $"Work item {workItemId}",
        Project = "Core",
        CommentId = commentId,
        AuthorDisplayName = "Alice",
        MentionedAt = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
        Snippet = snippet,
        FullMessage = snippet,
        DeepLinkUrl = $"https://dev.azure.com/contoso/Core/_workitems/edit/{workItemId}"
    };

    private static PullRequestMention CreatePrMention(int prId, int threadId, int commentId, string snippet) => new()
    {
        MentionKey = PullRequestMention.CreateMentionKey("repo1", prId, threadId, commentId),
        PullRequestId = prId,
        RepositoryId = "repo1",
        RepositoryName = "addor",
        ProjectName = "Core",
        PullRequestTitle = $"PR {prId}",
        ThreadId = threadId,
        CommentId = commentId,
        AuthorDisplayName = "Bob",
        Snippet = snippet,
        FullMessage = snippet,
        CommentTimestamp = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
        DeepLinkUrl = $"https://dev.azure.com/contoso/Core/_git/addor/pullrequest/{prId}"
    };

    private sealed class DelegateTriageClassifier(
        Func<MentionNotification, TriageEndpointSettings, CancellationToken, Task<NotificationTriageCategory>> classify)
        : INotificationTriageClassifier
    {
        private int _totalCalls;

        public int TotalCalls => Volatile.Read(ref _totalCalls);

        public Task<NotificationTriageCategory> ClassifyAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _totalCalls);
            return classify(notification, settings, cancellationToken);
        }

        public Task<TriageConnectionTestResult> TestConnectionAsync(
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TriageConnectionTestResult(true, "OK", TimeSpan.FromMilliseconds(1)));
    }

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current { get; private set; } = current;
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged { add { } remove { } }
        public AppConfig Load() => Current;
        public AppConfig Save(AppConfig config)
        {
            Current = config;
            return Current;
        }
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            AppConfigValidator.Validate(config, allowEmptyOrganizationUrl);
    }

    private sealed class InMemoryStateStore : INotificationStateStore
    {
        private List<NotificationStateEntry> _entries = [];
        public IReadOnlyList<NotificationStateEntry> Load() => _entries.ToList();
        public void Save(IReadOnlyList<NotificationStateEntry> entries) => _entries = entries.ToList();
    }

    private sealed class StubBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class InlineDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;
        public void Invoke(Action action) => action();
        public void BeginInvoke(Action action) => action();
    }

    private sealed class RecordingNotificationDispatcher(int expectedCount = 0) : INotificationDispatcher
    {
        private readonly TaskCompletionSource _expectedReached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<MentionNotificationViewModel> DispatchedMentions { get; } = [];

        public void Dispatch(IReadOnlyList<MentionNotificationViewModel> mentions)
        {
            DispatchedMentions.AddRange(mentions);
            if (expectedCount > 0 && DispatchedMentions.Count >= expectedCount)
            {
                _expectedReached.TrySetResult();
            }
        }

        public Task WaitForExpectedAsync(TimeSpan timeout) => _expectedReached.Task.WaitAsync(timeout);
    }

    private sealed class StubTrayController : ITrayController
    {
        public TrayStatus CurrentStatus { get; private set; } = TrayStatus.Healthy;
        public DateTimeOffset? SnoozeUntil => null;
        public string TooltipText => string.Empty;
        public bool IsInitialized => true;
        public int UnreadCount { get; private set; }

        public event EventHandler<TrayActionEventArgs>? ActionRequested { add { } remove { } }
        public event EventHandler? CheckNowRequested { add { } remove { } }
        public event EventHandler? RecentMentionsRequested { add { } remove { } }
        public event EventHandler? SettingsRequested { add { } remove { } }
        public event EventHandler? RunAzLoginRequested { add { } remove { } }
        public event EventHandler? OpenLogsRequested { add { } remove { } }
        public event EventHandler? ExitRequested { add { } remove { } }
        public event EventHandler<TrayStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged { add { } remove { } }

        public void Initialize() { }
        public void SetStatus(TrayStatus status, string? detail = null) => CurrentStatus = status;
        public void SetUnreadCount(int unreadCount) => UnreadCount = unreadCount;
        public void Snooze(SnoozePreset preset) => CurrentStatus = TrayStatus.Paused;
        public void SnoozeUntilTime(DateTimeOffset until) => CurrentStatus = TrayStatus.Paused;
        public void ResumeFromSnooze() => CurrentStatus = TrayStatus.Healthy;
        public void ShowWarningAlert(string title, string message, TrayAction? clickAction = null) { }
        public void SetAzLoginActionState(bool enabled, string? label = null) { }
        public void Dispose() { }
    }

    private sealed class StubWorkItemPoller : IWorkItemMentionPoller
    {
        public bool IsRunning => false;
        public bool IsPolling => false;
        public event EventHandler<WorkItemMentionsDetectedEventArgs>? MentionsDetected;
        public event EventHandler<WorkItemAssignmentAlertsDetectedEventArgs>? AssignmentAlertsDetected { add { } remove { } }
        public event EventHandler<WorkItemPollCompletedEventArgs>? PollCompleted { add { } remove { } }
        public Task<WorkItemPollResult> PollOnceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkItemPollResult
            {
                Outcome = WorkItemPollOutcome.Succeeded,
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow
            });
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void RaiseMentions(params WorkItemMention[] mentions) =>
            MentionsDetected?.Invoke(this, new WorkItemMentionsDetectedEventArgs(mentions, DateTimeOffset.UtcNow));
    }

    private sealed class StubPullRequestPoller : IPullRequestPollingService
    {
        public bool IsRunning => false;
        public bool IsPolling => false;
        public event EventHandler<PullRequestMentionsDetectedEventArgs>? MentionsDetected;
        public event EventHandler<PullRequestReviewerAlertsDetectedEventArgs>? ReviewerAlertsDetected { add { } remove { } }
        public event EventHandler<PullRequestOwnedCommentAlertsDetectedEventArgs>? OwnedPrCommentAlertsDetected { add { } remove { } }
        public event EventHandler<PullRequestPollCompletedEventArgs>? PollCompleted { add { } remove { } }
        public Task<PullRequestPollResult> PollOnceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PullRequestPollResult
            {
                Outcome = PullRequestPollOutcome.Succeeded,
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow
            });
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void RaiseMentions(params PullRequestMention[] mentions) =>
            MentionsDetected?.Invoke(this, new PullRequestMentionsDetectedEventArgs(mentions, DateTimeOffset.UtcNow));
    }
}
