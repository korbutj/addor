using System.IO;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests.Notifications;

public sealed class NotificationCoordinatorTests
{
    [Fact]
    public async Task Coordinator_RoutesWorkItemPrAndReviewerEventsToServiceDispatcherAndTray()
    {
        var store = new InMemoryStateStore();
        var browser = new StubBrowserLauncher();
        using var notificationService = new NotificationService(
            store,
            browser,
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher();
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);
        Assert.Equal(0, tray.UnreadCount);

        wiPoller.RaiseMentions(
            new WorkItemMention
            {
                MentionKey = WorkItemMention.CreateMentionKey(101, 1),
                WorkItemId = 101,
                WorkItemType = "Bug",
                Title = "Fix auth retry",
                Project = "Core",
                CommentId = 1,
                AuthorDisplayName = "Alice",
                MentionedAt = DateTimeOffset.UtcNow,
                Snippet = "@me please check",
                DeepLinkUrl = "https://dev.azure.com/org/Core/_workitems/edit/101"
            });

        prPoller.RaiseMentions(
            new PullRequestMention
            {
                MentionKey = PullRequestMention.CreateMentionKey("repo1", 22, 5, 9),
                PullRequestId = 22,
                RepositoryId = "repo1",
                RepositoryName = "addor",
                ProjectName = "Core",
                PullRequestTitle = "Add banners",
                ThreadId = 5,
                CommentId = 9,
                AuthorDisplayName = "Bob",
                Snippet = "@me thoughts?",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/org/Core/_git/addor/pullrequest/22"
            });

        prPoller.RaiseReviewerAlerts(
            new PullRequestReviewerAlert
            {
                AlertKey = PullRequestReviewerAlert.CreateReviewerAlertKey("repo1", 23, Guid.NewGuid()),
                PullRequestId = 23,
                RepositoryId = "repo1",
                RepositoryName = "addor",
                ProjectName = "Core",
                PullRequestTitle = "Review needed",
                CreatorDisplayName = "Carol",
                PullRequestCreatedAt = DateTimeOffset.UtcNow,
                IsRequiredReviewer = true,
                DeepLinkUrl = "https://dev.azure.com/org/Core/_git/addor/pullrequest/23"
            });

        prPoller.RaiseOwnedPrCommentAlerts(
            new OwnedPullRequestCommentAlert
            {
                AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey("repo1", 24, 7, 11),
                PullRequestId = 24,
                RepositoryId = "repo1",
                RepositoryName = "addor",
                ProjectName = "Core",
                PullRequestTitle = "My owned PR",
                ThreadId = 7,
                CommentId = 11,
                AuthorDisplayName = "Eve",
                Snippet = "Looks good, one question",
                FullMessage = "Looks good, one question on line 10",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/org/Core/_git/addor/pullrequest/24?discussionId=7"
            });

        Assert.Equal(4, notificationService.UnreadCount);
        Assert.Equal(4, dispatcher.DispatchedMentions.Count);
        var ownedCommentVm = Assert.Single(
            dispatcher.DispatchedMentions,
            m => m.SourceKind == NotificationSourceKind.OwnedPullRequestComment);
        Assert.Equal("PR Comment", ownedCommentVm.SourceLabel);
        Assert.Equal("PR Comment", ownedCommentVm.SourceBadgeText);
        Assert.Equal("PR #24", ownedCommentVm.ItemReference);
        Assert.Equal("Eve", ownedCommentVm.AuthorDisplayName);
        Assert.Equal("Looks good, one question", ownedCommentVm.Snippet);
        Assert.Equal("Looks good, one question on line 10", ownedCommentVm.FullMessage);

        // When tray is paused, mentions still accumulate in history/unread count, but popups are suppressed
        tray.SetStatus(TrayStatus.Paused);
        wiPoller.RaiseMentions(
            new WorkItemMention
            {
                MentionKey = WorkItemMention.CreateMentionKey(102, 2),
                WorkItemId = 102,
                WorkItemType = "Task",
                Title = "Paused mention",
                Project = "Core",
                CommentId = 2,
                AuthorDisplayName = "Dan",
                MentionedAt = DateTimeOffset.UtcNow,
                Snippet = "@me while snoozed",
                DeepLinkUrl = "https://dev.azure.com/org/Core/_workitems/edit/102"
            });

        Assert.Equal(5, notificationService.UnreadCount);
        Assert.Equal(4, dispatcher.DispatchedMentions.Count);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void AppHostBuilder_ResolvesAllNotificationServices()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"addor-host-test-{Guid.NewGuid():N}");
        try
        {
            using var host = AppHostBuilder.BuildHost(
                [],
                logDirectory: Path.Combine(tempDir, "logs"),
                configFilePath: Path.Combine(tempDir, "config.json"),
                seenMentionsFilePath: Path.Combine(tempDir, "seen.json"),
                notificationStateFilePath: Path.Combine(tempDir, "notifications.json"));

            Assert.NotNull(host.Services.GetRequiredService<IBrowserLauncher>());
            Assert.NotNull(host.Services.GetRequiredService<INotificationStateStore>());
            Assert.NotNull(host.Services.GetRequiredService<INotificationService>());
            Assert.NotNull(host.Services.GetRequiredService<IAlertBannerManager>());
            Assert.NotNull(host.Services.GetRequiredService<IAlertSoundPlayer>());
            Assert.NotNull(host.Services.GetRequiredService<INativeToastAdapter>());
            Assert.NotNull(host.Services.GetRequiredService<INotificationDispatcher>());
            Assert.NotNull(host.Services.GetRequiredService<IMentionHistoryPopoverService>());
            Assert.NotNull(host.Services.GetRequiredService<NotificationCoordinator>());
            Assert.NotNull(host.Services.GetRequiredService<ITrayController>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Coordinator_ForwardsWorkItemAssignmentAlertsToNotificationServiceAndDispatcher()
    {
        var store = new InMemoryStateStore();
        var notificationService = new NotificationService(store, new StubBrowserLauncher(), TimeProvider.System, new InlineDispatcher());
        var dispatcher = new RecordingNotificationDispatcher();
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();

        using var coordinator = new NotificationCoordinator(notificationService, dispatcher, tray, wiPoller, prPoller);
        await coordinator.StartAsync(CancellationToken.None);

        wiPoller.RaiseAssignmentAlerts(new WorkItemAssignmentAlert
        {
            AlertKey = "wi:88:assign:2",
            ChangeKind = WorkItemAssignmentChangeKind.AssignedToMe,
            WorkItemId = 88,
            Revision = 2,
            WorkItemType = "Task",
            Title = "Wire assignment alerts",
            Project = "Core",
            ChangedByDisplayName = "Bob Smith",
            ChangedAt = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/88"
        });

        var dispatched = Assert.Single(dispatcher.DispatchedMentions);
        Assert.Equal("wi:88:assign:2", dispatched.Id);
        Assert.Equal(NotificationSourceKind.WorkItemAssignment, dispatched.SourceKind);
        Assert.Equal("Assignment", dispatched.SourceBadgeText);
        Assert.Equal("#88", dispatched.ItemReference);
        Assert.Equal("Assigned to you", dispatched.Snippet);

        await coordinator.StopAsync(CancellationToken.None);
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

    private sealed class RecordingNotificationDispatcher : INotificationDispatcher
    {
        public List<MentionNotificationViewModel> DispatchedMentions { get; } = [];
        public void Dispatch(IReadOnlyList<MentionNotificationViewModel> mentions) => DispatchedMentions.AddRange(mentions);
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
        public event EventHandler<WorkItemAssignmentAlertsDetectedEventArgs>? AssignmentAlertsDetected;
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
        public void RaiseAssignmentAlerts(params WorkItemAssignmentAlert[] alerts) =>
            AssignmentAlertsDetected?.Invoke(this, new WorkItemAssignmentAlertsDetectedEventArgs(alerts, DateTimeOffset.UtcNow));
    }

    private sealed class StubPullRequestPoller : IPullRequestPollingService
    {
        public bool IsRunning => false;
        public bool IsPolling => false;
        public event EventHandler<PullRequestMentionsDetectedEventArgs>? MentionsDetected;
        public event EventHandler<PullRequestReviewerAlertsDetectedEventArgs>? ReviewerAlertsDetected;
        public event EventHandler<PullRequestOwnedCommentAlertsDetectedEventArgs>? OwnedPrCommentAlertsDetected;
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
        public void RaiseReviewerAlerts(params PullRequestReviewerAlert[] alerts) =>
            ReviewerAlertsDetected?.Invoke(this, new PullRequestReviewerAlertsDetectedEventArgs(alerts, DateTimeOffset.UtcNow));
        public void RaiseOwnedPrCommentAlerts(params OwnedPullRequestCommentAlert[] alerts) =>
            OwnedPrCommentAlertsDetected?.Invoke(this, new PullRequestOwnedCommentAlertsDetectedEventArgs(alerts, DateTimeOffset.UtcNow));
    }
}
