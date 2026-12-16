using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Triage;

public sealed class NotificationCoordinatorPriorityTests
{
    private static readonly TimeSpan AsyncWaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task TriageEnabled_PropagatesPriorityToNotificationServiceAndPersistedStore()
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

        var classifier = new DelegateTriageClassifier((notification, _, _) =>
            Task.FromResult(notification.SourceKind == NotificationSourceKind.PullRequest
                ? new NotificationTriageResult(NotificationTriageCategory.Ai, ["Alice"], NotificationPriority.P2)
                : new NotificationTriageResult(NotificationTriageCategory.H00man, ["Bob"], NotificationPriority.P1)));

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

        prPoller.RaiseMentions(new PullRequestMention
        {
            MentionKey = PullRequestMention.CreateMentionKey("repo1", 10, 1, 2),
            PullRequestId = 10,
            RepositoryId = "repo1",
            RepositoryName = "addor",
            ProjectName = "Core",
            PullRequestTitle = "Rename variable",
            ThreadId = 1,
            CommentId = 2,
            AuthorDisplayName = "Alice",
            Snippet = "Minor nitpick: rename x",
            CommentTimestamp = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor/pullrequest/10"
        });

        wiPoller.RaiseMentions(new WorkItemMention
        {
            MentionKey = WorkItemMention.CreateMentionKey(20, 3),
            WorkItemId = 20,
            WorkItemType = "Bug",
            Title = "Auth token leak",
            Project = "Core",
            CommentId = 3,
            AuthorDisplayName = "Bob",
            MentionedAt = DateTimeOffset.UtcNow,
            Snippet = "@me security concern",
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/20"
        });

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);

        var prVm = Assert.Single(dispatcher.DispatchedMentions, m => m.SourceKind == NotificationSourceKind.PullRequest);
        var wiVm = Assert.Single(dispatcher.DispatchedMentions, m => m.SourceKind == NotificationSourceKind.WorkItem);

        Assert.Equal(NotificationPriority.P2, prVm.Priority);
        Assert.True(prVm.IsMinorFix);
        Assert.Equal("P2", prVm.PriorityBadgeText);

        Assert.Equal(NotificationPriority.P1, wiVm.Priority);
        Assert.False(wiVm.IsMinorFix);
        Assert.Equal("P1", wiVm.PriorityBadgeText);

        var persisted = store.Load();
        Assert.Equal(NotificationPriority.P2, persisted.Single(e => e.Id == prVm.Id).Priority);
        Assert.Equal(NotificationPriority.P1, persisted.Single(e => e.Id == wiVm.Id).Priority);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TriageEnabled_WhenClassifierThrows_FallsBackToUnknownPriority()
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 1);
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

        var classifier = new DelegateTriageClassifier((_, _, _) =>
            throw new HttpRequestException("Endpoint unavailable"));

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

        wiPoller.RaiseMentions(new WorkItemMention
        {
            MentionKey = WorkItemMention.CreateMentionKey(30, 1),
            WorkItemId = 30,
            WorkItemType = "Bug",
            Title = "Check logs",
            Project = "Core",
            CommentId = 1,
            AuthorDisplayName = "Alice",
            MentionedAt = DateTimeOffset.UtcNow,
            Snippet = "@me please check",
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/30"
        });

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);

        var vm = Assert.Single(dispatcher.DispatchedMentions);
        Assert.Equal(NotificationTriageCategory.H00man, vm.TriageCategory);
        Assert.Equal(NotificationPriority.Unknown, vm.Priority);
        Assert.False(vm.HasPriority);
        Assert.False(vm.IsMinorFix);
        Assert.Equal(string.Empty, vm.PriorityBadgeText);
        Assert.Equal(NotificationPriority.Unknown, Assert.Single(store.Load()).Priority);

        await coordinator.StopAsync(CancellationToken.None);
    }

    private sealed class DelegateTriageClassifier(
        Func<MentionNotification, TriageEndpointSettings, CancellationToken, Task<NotificationTriageResult>> handler)
        : INotificationTriageClassifier
    {
        public async Task<NotificationTriageCategory> ClassifyAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            (await handler(notification, settings, cancellationToken).ConfigureAwait(false)).Category;

        public Task<NotificationTriageResult> ClassifyAndTagAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            handler(notification, settings, cancellationToken);

        public Task<TriageConnectionTestResult> TestConnectionAsync(
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TriageConnectionTestResult(true, "OK"));
    }

    private sealed class StubConfigService(AppConfig initial) : IConfigService
    {
        public string ConfigFilePath => "test-config.json";
        public AppConfig Current { get; } = initial;
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged { add { } remove { } }
        public AppConfig Load() => Current;
        public AppConfig Save(AppConfig config) => config;
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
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

    private sealed class RecordingNotificationDispatcher(int expectedCount) : INotificationDispatcher
    {
        private readonly TaskCompletionSource _expectedReached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<MentionNotificationViewModel> DispatchedMentions { get; } = [];

        public void Dispatch(IReadOnlyList<MentionNotificationViewModel> mentions)
        {
            DispatchedMentions.AddRange(mentions);
            if (DispatchedMentions.Count >= expectedCount)
            {
                _expectedReached.TrySetResult();
            }
        }

        public Task WaitForExpectedAsync(TimeSpan timeout) => _expectedReached.Task.WaitAsync(timeout);
    }

    private sealed class StubTrayController : ITrayController
    {
        public TrayStatus CurrentStatus => TrayStatus.Healthy;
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
        public void SetStatus(TrayStatus status, string? detail = null) { }
        public void SetUnreadCount(int unreadCount) => UnreadCount = unreadCount;
        public void Snooze(SnoozePreset preset) { }
        public void SnoozeUntilTime(DateTimeOffset until) { }
        public void ResumeFromSnooze() { }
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
