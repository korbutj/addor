using System.ComponentModel;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Notifications;

public sealed class NotificationServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-notif-svc-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Fact]
    public void FactoryMethods_MapWorkItemPrAndReviewerAlertsCorrectly()
    {
        var wiTime = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(2));
        var wi = MentionNotification.FromWorkItemMention(new WorkItemMention
        {
            MentionKey = "wi:101:comment:5",
            WorkItemId = 101,
            WorkItemType = "Bug",
            Title = "Crash on startup",
            Project = "Core",
            CommentId = 5,
            AuthorDisplayName = "Ada",
            MentionedAt = wiTime,
            Snippet = "@user check logs",
            FullMessage = "@user check logs\n\nSee stack trace",
            DeepLinkUrl = "https://dev.azure.com/org/Core/_workitems/edit/101"
        });

        Assert.Equal("wi:101:comment:5", wi.Id);
        Assert.Equal(NotificationSourceKind.WorkItem, wi.SourceKind);
        Assert.Equal(101, wi.ItemId);
        Assert.Equal("Bug", wi.SourceLabel);
        Assert.Equal("@user check logs\n\nSee stack trace", wi.FullMessage);
        Assert.Equal(wiTime.ToUniversalTime(), wi.MentionedAtUtc);

        var prTime = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
        var pr = MentionNotification.FromPullRequestMention(new PullRequestMention
        {
            MentionKey = "pr:r1:55:thread:3:comment:9",
            PullRequestId = 55,
            RepositoryId = "r1",
            ProjectName = "Web",
            PullRequestTitle = "Add dark mode",
            ThreadId = 3,
            CommentId = 9,
            AuthorDisplayName = "Grace",
            Snippet = "@user thoughts?",
            FullMessage = "@user\n\nthoughts?",
            CommentTimestamp = prTime,
            DeepLinkUrl = "https://dev.azure.com/org/Web/_git/repo/pullrequest/55"
        });

        Assert.Equal(NotificationSourceKind.PullRequest, pr.SourceKind);
        Assert.Equal(55, pr.ItemId);
        Assert.Equal("Pull Request", pr.SourceLabel);
        Assert.Equal("Add dark mode", pr.Title);
        Assert.Equal("@user\n\nthoughts?", pr.FullMessage);

        var reqReviewer = MentionNotification.FromPullRequestReviewerAlert(new PullRequestReviewerAlert
        {
            AlertKey = "pr:r1:77:reviewer:11111111-1111-1111-1111-111111111111",
            PullRequestId = 77,
            RepositoryId = "r1",
            ProjectName = "Web",
            PullRequestTitle = "Refactor auth",
            CreatorDisplayName = "Linus",
            PullRequestCreatedAt = prTime,
            IsRequiredReviewer = true,
            DeepLinkUrl = "https://dev.azure.com/org/Web/_git/repo/pullrequest/77"
        });

        Assert.Equal(NotificationSourceKind.PullRequestReviewer, reqReviewer.SourceKind);
        Assert.Equal("PR Reviewer", reqReviewer.SourceLabel);
        Assert.Equal("Assigned as required reviewer", reqReviewer.Snippet);
        Assert.Null(reqReviewer.FullMessage);

        var optReviewer = MentionNotification.FromPullRequestReviewerAlert(new PullRequestReviewerAlert
        {
            AlertKey = "pr:r1:78:reviewer:11111111-1111-1111-1111-111111111111",
            PullRequestId = 78,
            RepositoryId = "r1",
            IsRequiredReviewer = false,
            PullRequestCreatedAt = prTime
        });

        Assert.Equal("Assigned as optional reviewer", optReviewer.Snippet);
        Assert.Null(optReviewer.FullMessage);
    }

    [Fact]
    public void AddMentions_DeduplicatesPrependsNewestFirstUpdatesUnreadAndRaisesEvents()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateService(timeProvider, out _, out _);

        var raisedEvents = new List<NotificationRaisedEventArgs>();
        var unreadEvents = new List<UnreadCountChangedEventArgs>();
        var propertyNames = new List<string?>();
        service.NotificationRaised += (_, e) => raisedEvents.Add(e);
        service.UnreadCountChanged += (_, e) => unreadEvents.Add(e);
        service.PropertyChanged += (_, e) => propertyNames.Add(e.PropertyName);

        var older = CreateNotification("wi:1:comment:1", 1, timeProvider.GetUtcNow().AddMinutes(-10));
        var newer = CreateNotification("pr:r:2:thread:1:comment:1", 2, timeProvider.GetUtcNow().AddMinutes(-2), NotificationSourceKind.PullRequest);

        // Pass older before newer + duplicate within batch
        var firstAdded = service.AddMentions([older, newer, older]);

        Assert.Equal(2, firstAdded.Count);
        Assert.Equal("pr:r:2:thread:1:comment:1", firstAdded[0].Id);
        Assert.Equal("wi:1:comment:1", firstAdded[1].Id);
        Assert.Equal(["pr:r:2:thread:1:comment:1", "wi:1:comment:1"], service.Mentions.Select(m => m.Id).ToArray());
        Assert.Equal(2, service.UnreadCount);
        Assert.Contains(nameof(INotificationService.UnreadCount), propertyNames);

        var firstUnread = Assert.Single(unreadEvents);
        Assert.Equal(0, firstUnread.PreviousCount);
        Assert.Equal(2, firstUnread.CurrentCount);

        var firstRaised = Assert.Single(raisedEvents);
        Assert.False(firstRaised.IsSnoozeRetrigger);
        Assert.Equal(2, firstRaised.Mentions.Count);

        // Check ViewModel badge/reference formatting
        Assert.Equal("PR", firstAdded[0].SourceBadgeText);
        Assert.Equal("PR #2", firstAdded[0].ItemReference);
        Assert.Equal("Work Item", firstAdded[1].SourceBadgeText);
        Assert.Equal("#1", firstAdded[1].ItemReference);
        Assert.True(firstAdded[0].IsUnread);

        // Second batch with one duplicate (different casing) and one new item
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        var third = CreateNotification("pr:r:3:reviewer:guid", 3, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequestReviewer);
        var secondAdded = service.AddMentions([older with { Id = "WI:1:COMMENT:1" }, third]);

        var addedSingle = Assert.Single(secondAdded);
        Assert.Equal("pr:r:3:reviewer:guid", addedSingle.Id);
        Assert.Equal("PR Review", addedSingle.SourceBadgeText);
        Assert.Equal("PR #3", addedSingle.ItemReference);
        Assert.Equal(["pr:r:3:reviewer:guid", "pr:r:2:thread:1:comment:1", "wi:1:comment:1"], service.Mentions.Select(m => m.Id).ToArray());
        Assert.Equal(3, service.UnreadCount);

        // All duplicates -> no events raised
        var duplicateOnly = service.AddMentions([third]);
        Assert.Empty(duplicateOnly);
        Assert.Equal(2, raisedEvents.Count);
        Assert.Equal(2, unreadEvents.Count);
    }

    [Fact]
    public void OpenMention_LaunchesBrowserMarksOpenedAndReadDecrementsUnreadAndCancelsSnooze()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateService(timeProvider, out var launcher, out _);

        var notification = CreateNotification("wi:10:comment:1", 10, timeProvider.GetUtcNow());
        service.AddMentions([notification]);
        service.Snooze(notification.Id, TimeSpan.FromMinutes(15));

        var vm = service.FindById(notification.Id)!;
        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        var stateEvents = new List<MentionStateChangedEventArgs>();
        var unreadEvents = new List<UnreadCountChangedEventArgs>();
        var raisedEvents = new List<NotificationRaisedEventArgs>();
        service.MentionStateChanged += (_, e) => stateEvents.Add(e);
        service.UnreadCountChanged += (_, e) => unreadEvents.Add(e);
        service.NotificationRaised += (_, e) => raisedEvents.Add(e);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        var openTime = timeProvider.GetUtcNow();
        var opened = service.OpenMention(notification.Id);

        Assert.True(opened);
        Assert.Equal([notification.DeepLinkUrl], launcher.OpenedUrls);
        Assert.True(vm.IsOpened);
        Assert.True(vm.IsRead);
        Assert.False(vm.IsUnread);
        Assert.Equal(openTime, vm.OpenedAtUtc);
        Assert.Equal(openTime, vm.DismissedAtUtc);
        Assert.True(vm.IsDismissed);
        Assert.Null(vm.SnoozedUntilUtc);
        Assert.False(vm.IsSnoozed);
        Assert.Equal(0, service.UnreadCount);

        Assert.Contains(nameof(MentionNotificationViewModel.IsOpened), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.IsRead), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.IsUnread), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.OpenedAtUtc), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.DismissedAtUtc), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.IsDismissed), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.SnoozedUntilUtc), changedProps);
        Assert.Contains(nameof(MentionNotificationViewModel.IsSnoozed), changedProps);

        var unreadChange = Assert.Single(unreadEvents);
        Assert.Equal(1, unreadChange.PreviousCount);
        Assert.Equal(0, unreadChange.CurrentCount);

        var stateEvent = Assert.Single(stateEvents);
        Assert.Equal("Opened", stateEvent.Reason);

        // Advancing past snooze deadline must NOT re-trigger because OpenMention cancelled the snooze timer.
        timeProvider.Advance(TimeSpan.FromMinutes(20));
        Assert.Empty(raisedEvents);
        Assert.False(service.OpenMention("non-existent"));
    }

    [Fact]
    public void OpenMention_WhenBrowserLaunchFails_DoesNotMarkOpenedOrRead()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateService(timeProvider, out var launcher, out _);
        launcher.ShouldSucceed = false;

        var notification = CreateNotification("wi:12:comment:1", 12, timeProvider.GetUtcNow());
        service.AddMentions([notification]);

        var opened = service.OpenMention(notification.Id);
        var vm = service.FindById(notification.Id)!;

        Assert.False(opened);
        Assert.False(vm.IsOpened);
        Assert.False(vm.IsRead);
        Assert.Equal(1, service.UnreadCount);
    }

    [Fact]
    public void MarkRead_MarkUnread_And_MarkAllRead_UpdateStateAndUnreadCount()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateService(timeProvider, out _, out _);

        service.AddMentions(
        [
            CreateNotification("wi:1:comment:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("wi:2:comment:1", 2, timeProvider.GetUtcNow().AddMinutes(1)),
            CreateNotification("wi:3:comment:1", 3, timeProvider.GetUtcNow().AddMinutes(2))
        ]);

        Assert.Equal(3, service.UnreadCount);

        Assert.True(service.MarkRead("wi:1:comment:1"));
        Assert.Equal(2, service.UnreadCount);
        Assert.True(service.FindById("wi:1:comment:1")!.IsRead);

        // Idempotent MarkRead
        Assert.True(service.MarkRead("wi:1:comment:1"));
        Assert.Equal(2, service.UnreadCount);

        // MarkAllRead marks remaining 2
        Assert.Equal(2, service.MarkAllRead());
        Assert.Equal(0, service.UnreadCount);
        Assert.Equal(0, service.MarkAllRead());

        // MarkUnread brings count back to 1 while keeping IsOpened unchanged
        Assert.True(service.OpenMention("wi:2:comment:1"));
        Assert.True(service.MarkUnread("wi:2:comment:1"));
        var vm2 = service.FindById("wi:2:comment:1")!;
        Assert.False(vm2.IsRead);
        Assert.True(vm2.IsUnread);
        Assert.True(vm2.IsOpened);
        Assert.Equal(1, service.UnreadCount);

        Assert.False(service.MarkRead("missing"));
        Assert.False(service.MarkUnread("missing"));
    }

    [Fact]
    public void Dismiss_SetsDismissedTimestampAndCancelsSnooze_WithoutMarkingAsRead()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateService(timeProvider, out _, out _);

        var notification = CreateNotification("wi:20:comment:1", 20, timeProvider.GetUtcNow());
        service.AddMentions([notification]);
        service.Snooze(notification.Id, TimeSpan.FromMinutes(10));

        var raisedEvents = new List<NotificationRaisedEventArgs>();
        var stateEvents = new List<MentionStateChangedEventArgs>();
        service.NotificationRaised += (_, e) => raisedEvents.Add(e);
        service.MentionStateChanged += (_, e) => stateEvents.Add(e);

        timeProvider.Advance(TimeSpan.FromMinutes(2));
        var dismissTime = timeProvider.GetUtcNow();
        var dismissed = service.Dismiss(notification.Id);
        var vm = service.FindById(notification.Id)!;

        Assert.True(dismissed);
        Assert.True(vm.IsDismissed);
        Assert.Equal(dismissTime, vm.DismissedAtUtc);
        Assert.False(vm.IsSnoozed);
        Assert.Null(vm.SnoozedUntilUtc);
        Assert.False(vm.IsRead);
        Assert.True(vm.IsUnread);
        Assert.Equal(1, service.UnreadCount);
        Assert.Equal("Dismissed", Assert.Single(stateEvents).Reason);

        // Snooze timer was cancelled
        timeProvider.Advance(TimeSpan.FromMinutes(20));
        Assert.Empty(raisedEvents);
        Assert.False(service.Dismiss("missing"));
    }

    [Fact]
    public void Snooze_RetriggersNotificationOnScheduleAndClearsSnoozeAndDismissedState()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateService(timeProvider, out _, out _);

        var notification = CreateNotification("wi:30:comment:1", 30, timeProvider.GetUtcNow());
        service.AddMentions([notification]);
        service.Dismiss(notification.Id);

        var vm = service.FindById(notification.Id)!;
        Assert.True(vm.IsDismissed);

        var raisedEvents = new List<NotificationRaisedEventArgs>();
        var stateEvents = new List<MentionStateChangedEventArgs>();
        service.NotificationRaised += (_, e) => raisedEvents.Add(e);
        service.MentionStateChanged += (_, e) => stateEvents.Add(e);

        var snoozed = service.Snooze(notification.Id, TimeSpan.FromMinutes(15));
        Assert.True(snoozed);
        Assert.True(vm.IsSnoozed);
        Assert.Equal(timeProvider.GetUtcNow().AddMinutes(15), vm.SnoozedUntilUtc);

        // Before 15m -> does not fire
        timeProvider.Advance(TimeSpan.FromMinutes(14));
        Assert.Empty(raisedEvents);
        Assert.True(vm.IsSnoozed);

        // At 15m -> fires snooze retrigger and clears snooze + dismissed
        timeProvider.Advance(TimeSpan.FromMinutes(1));

        var retrigger = Assert.Single(raisedEvents);
        Assert.True(retrigger.IsSnoozeRetrigger);
        Assert.Same(vm, Assert.Single(retrigger.Mentions));
        Assert.False(vm.IsSnoozed);
        Assert.Null(vm.SnoozedUntilUtc);
        Assert.False(vm.IsDismissed);
        Assert.Null(vm.DismissedAtUtc);
        Assert.Contains(stateEvents, e => e.Reason == "SnoozeExpired");
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Snooze(notification.Id, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void PersistenceAcrossRestarts_RestoresStateUnreadCountAndPendingOrOverdueSnoozes()
    {
        var start = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var timeProvider1 = new FakeTimeProvider(start);

        using (var service1 = CreateService(timeProvider1, out _, out _))
        {
            var m1 = CreateNotification("wi:1:comment:1", 1, start);
            var m2 = CreateNotification("wi:2:comment:1", 2, start.AddMinutes(1));
            var m3 = CreateNotification("wi:3:comment:1", 3, start.AddMinutes(2));
            var m4 = CreateNotification("wi:4:comment:1", 4, start.AddMinutes(3));

            service1.AddMentions([m1, m2, m3, m4]);

            // m1: opened (read + opened + dismissed)
            Assert.True(service1.OpenMention(m1.Id));
            // m2: dismissed only (stays unread)
            Assert.True(service1.Dismiss(m2.Id));
            // m3: snoozed for 5 minutes (will be overdue on restart)
            Assert.True(service1.Snooze(m3.Id, TimeSpan.FromMinutes(5)));
            // m4: snoozed for 30 minutes (will still be pending on restart)
            Assert.True(service1.Snooze(m4.Id, TimeSpan.FromMinutes(30)));

            Assert.Equal(3, service1.UnreadCount);
        }

        // Simulate app closed for 10 minutes before restart
        var restartTime = start.AddMinutes(10);
        var timeProvider2 = new FakeTimeProvider(restartTime);
        using var service2 = CreateService(timeProvider2, out _, out _);

        var retriggered = new List<NotificationRaisedEventArgs>();
        service2.NotificationRaised += (_, e) => retriggered.Add(e);

        service2.Load();

        Assert.Equal(4, service2.Mentions.Count);
        Assert.Equal(3, service2.UnreadCount);

        var r1 = service2.FindById("wi:1:comment:1")!;
        Assert.True(r1.IsOpened);
        Assert.True(r1.IsRead);
        Assert.Equal(start, r1.OpenedAtUtc);

        var r2 = service2.FindById("wi:2:comment:1")!;
        Assert.True(r2.IsDismissed);
        Assert.False(r2.IsRead);

        // Overdue snooze (m3) fires when timer ticks at 0 delay
        timeProvider2.Advance(TimeSpan.Zero);
        var overdueEvent = Assert.Single(retriggered);
        Assert.True(overdueEvent.IsSnoozeRetrigger);
        Assert.Equal("wi:3:comment:1", Assert.Single(overdueEvent.Mentions).Id);
        Assert.False(service2.FindById("wi:3:comment:1")!.IsSnoozed);

        // Pending snooze (m4) has 20 minutes remaining (30 - 10)
        timeProvider2.Advance(TimeSpan.FromMinutes(19));
        Assert.Single(retriggered);
        Assert.True(service2.FindById("wi:4:comment:1")!.IsSnoozed);

        timeProvider2.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, retriggered.Count);
        Assert.Equal("wi:4:comment:1", retriggered[1].Mentions[0].Id);
        Assert.False(service2.FindById("wi:4:comment:1")!.IsSnoozed);
    }

    [Fact]
    public void AddMentions_PreservesFullMessageAcrossViewModelPersistenceAndLoad()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        const string multilineBody = "Paragraph 1\n\nParagraph 2\nLine 3";

        using (var service = CreateService(timeProvider, out _, out _))
        {
            var withBody = CreateNotification("wi:50:comment:1", 50, timeProvider.GetUtcNow()) with
            {
                FullMessage = multilineBody
            };
            var withoutBody = CreateNotification("pr:r:51:reviewer:abc", 51, timeProvider.GetUtcNow().AddMinutes(-1), NotificationSourceKind.PullRequestReviewer) with
            {
                FullMessage = null
            };

            var added = service.AddMentions([withBody, withoutBody]);
            Assert.Equal(2, added.Count);
            Assert.Equal(multilineBody, added[0].FullMessage);
            Assert.Equal(multilineBody, added[0].ToStateEntry().FullMessage);
            Assert.Null(added[1].FullMessage);
            Assert.Null(added[1].ToStateEntry().FullMessage);

            Assert.True(service.MarkRead("wi:50:comment:1"));
        }

        using (var reloadedService = CreateService(timeProvider, out _, out _))
        {
            reloadedService.Load();

            var reloadedWithBody = reloadedService.FindById("wi:50:comment:1");
            var reloadedWithoutBody = reloadedService.FindById("pr:r:51:reviewer:abc");

            Assert.NotNull(reloadedWithBody);
            Assert.Equal(multilineBody, reloadedWithBody.FullMessage);
            Assert.True(reloadedWithBody.IsRead);

            Assert.NotNull(reloadedWithoutBody);
            Assert.Null(reloadedWithoutBody.FullMessage);
        }
    }

    [Fact]
    public void ArchiveAndUnarchive_ExcludeFromUnreadCount_PreserveIsRead_KeepDismissedAtUtc_AndHideFromPopover()
    {
        var t0 = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(t0);
        using var service = CreateService(timeProvider, out _, out _);
        using var historyVm = new MentionHistoryViewModel(service);

        var unreadEvents = new List<UnreadCountChangedEventArgs>();
        var stateEvents = new List<MentionStateChangedEventArgs>();
        service.UnreadCountChanged += (_, e) => unreadEvents.Add(e);
        service.MentionStateChanged += (_, e) => stateEvents.Add(e);

        var n1 = CreateNotification("wi:1:comment:1", 1, t0.AddMinutes(-2)) with { TriageCategory = NotificationTriageCategory.Ai };
        var n2 = CreateNotification("wi:2:comment:1", 2, t0.AddMinutes(-1)) with { TriageCategory = NotificationTriageCategory.H00man };
        service.AddMentions([n1, n2]);
        service.Dismiss("wi:1:comment:1");

        Assert.Equal(2, service.UnreadCount);
        Assert.Equal(2, historyVm.TotalCount);
        Assert.Equal(1, historyVm.AiCount);
        Assert.Equal(1, historyVm.H00manCount);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        unreadEvents.Clear();
        stateEvents.Clear();

        // Archive n1 (unread, previously dismissed)
        Assert.True(service.Archive("wi:1:comment:1"));
        var vm1 = service.FindById("wi:1:comment:1")!;
        Assert.True(vm1.IsArchived);
        Assert.Equal(t0.AddMinutes(5), vm1.ArchivedAtUtc);
        Assert.True(vm1.IsUnread);
        Assert.Equal(t0, vm1.DismissedAtUtc); // DismissedAtUtc untouched
        Assert.Equal(1, service.UnreadCount);
        Assert.Single(unreadEvents);
        Assert.Equal((2, 1), (unreadEvents[0].PreviousCount, unreadEvents[0].CurrentCount));
        Assert.Contains(stateEvents, e => e.Reason == "Archived" && e.Mention.Id == "wi:1:comment:1");

        // MentionHistoryViewModel hides archived items from all tabs & counts
        Assert.Equal(1, historyVm.TotalCount);
        Assert.Equal(1, historyVm.UnreadCount);
        Assert.Equal(0, historyVm.AiCount);
        Assert.Equal(1, historyVm.H00manCount);
        historyVm.SetFilter(MentionHistoryFilter.All);
        Assert.Equal(["wi:2:comment:1"], historyVm.FilteredMentions.Select(m => m.Id).ToArray());
        historyVm.SetFilter(MentionHistoryFilter.Unread);
        Assert.Equal(["wi:2:comment:1"], historyVm.FilteredMentions.Select(m => m.Id).ToArray());
        historyVm.SetFilter(MentionHistoryFilter.Ai);
        Assert.Empty(historyVm.FilteredMentions);
        historyVm.SetFilter(MentionHistoryFilter.H00man);
        Assert.Equal(["wi:2:comment:1"], historyVm.FilteredMentions.Select(m => m.Id).ToArray());

        // MarkAllRead only marks non-archived items read; archived unread item preserves IsRead = false
        var markedCount = service.MarkAllRead();
        Assert.Equal(1, markedCount);
        Assert.Equal(0, service.UnreadCount);
        Assert.True(vm1.IsUnread);
        Assert.True(service.FindById("wi:2:comment:1")!.IsRead);

        // Unarchive restores item with preserved IsRead = false and updates UnreadCount
        unreadEvents.Clear();
        stateEvents.Clear();
        Assert.True(service.Unarchive("wi:1:comment:1"));
        Assert.False(vm1.IsArchived);
        Assert.Null(vm1.ArchivedAtUtc);
        Assert.True(vm1.IsUnread);
        Assert.Equal(1, service.UnreadCount);
        Assert.Single(unreadEvents);
        Assert.Equal((0, 1), (unreadEvents[0].PreviousCount, unreadEvents[0].CurrentCount));
        Assert.Contains(stateEvents, e => e.Reason == "Unarchived" && e.Mention.Id == "wi:1:comment:1");
        Assert.Equal(2, historyVm.TotalCount);
        Assert.Equal(1, historyVm.AiCount);

        // Reload from store preserves archive state
        using var reloadedService = CreateService(timeProvider, out _, out _);
        service.Archive("wi:2:comment:1");
        reloadedService.Load();
        Assert.True(reloadedService.FindById("wi:2:comment:1")!.IsArchived);
        Assert.False(reloadedService.FindById("wi:1:comment:1")!.IsArchived);
        Assert.Equal(1, reloadedService.UnreadCount);
    }

    [Theory]
    [InlineData(NotificationPriority.Unknown, false, false, "")]
    [InlineData(NotificationPriority.P0, true, false, "P0")]
    [InlineData(NotificationPriority.P1, true, false, "P1")]
    [InlineData(NotificationPriority.P2, true, true, "P2")]
    [InlineData(NotificationPriority.P3, true, true, "P3")]
    public void PriorityProperties_OnModelAndViewModel_ComputeFlagsAndBadgeText(
        NotificationPriority priority,
        bool expectedHasPriority,
        bool expectedIsMinorFix,
        string expectedBadgeText)
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var notification = CreateNotification("pr:10:comment:1", 10, t0, NotificationSourceKind.PullRequest) with
        {
            Priority = priority
        };

        Assert.Equal(expectedIsMinorFix, notification.IsMinorFix);

        var entry = new NotificationStateEntry
        {
            Id = notification.Id,
            SourceKind = notification.SourceKind,
            TriageCategory = NotificationTriageCategory.Ai,
            Priority = priority,
            ItemId = notification.ItemId,
            SourceLabel = notification.SourceLabel,
            Title = notification.Title,
            MentionedAtUtc = t0,
            ReceivedAtUtc = t0
        };

        var vm = MentionNotificationViewModel.FromStateEntry(entry);
        Assert.Equal(priority, vm.Priority);
        Assert.Equal(expectedHasPriority, vm.HasPriority);
        Assert.Equal(expectedIsMinorFix, vm.IsMinorFix);
        Assert.Equal(expectedBadgeText, vm.PriorityBadgeText);
        Assert.Equal(priority, vm.ToNotification().Priority);
        Assert.Equal(priority, vm.ToStateEntry().Priority);
    }

    [Fact]
    public void ApplyPriorityAndApplyState_RaiseExpectedPropertyChangedNotifications()
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var baseEntry = new NotificationStateEntry
        {
            Id = "pr:20:comment:1",
            SourceKind = NotificationSourceKind.PullRequest,
            Priority = NotificationPriority.Unknown,
            ItemId = 20,
            SourceLabel = "PR",
            Title = "Nitpick",
            MentionedAtUtc = t0,
            ReceivedAtUtc = t0
        };

        var vm = MentionNotificationViewModel.FromStateEntry(baseEntry);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // Unknown -> P2: Priority, PriorityBadgeText, HasPriority, IsMinorFix all change
        vm.ApplyPriority(NotificationPriority.P2);
        Assert.Equal(NotificationPriority.P2, vm.Priority);
        Assert.Equal("P2", vm.PriorityBadgeText);
        Assert.True(vm.HasPriority);
        Assert.True(vm.IsMinorFix);
        Assert.Contains(nameof(MentionNotificationViewModel.Priority), changed);
        Assert.Contains(nameof(MentionNotificationViewModel.PriorityBadgeText), changed);
        Assert.Contains(nameof(MentionNotificationViewModel.HasPriority), changed);
        Assert.Contains(nameof(MentionNotificationViewModel.IsMinorFix), changed);

        // P2 -> P3: HasPriority (true->true) and IsMinorFix (true->true) do NOT re-raise
        changed.Clear();
        vm.ApplyState(baseEntry with { Priority = NotificationPriority.P3 });
        Assert.Equal(NotificationPriority.P3, vm.Priority);
        Assert.Equal("P3", vm.PriorityBadgeText);
        Assert.Contains(nameof(MentionNotificationViewModel.Priority), changed);
        Assert.Contains(nameof(MentionNotificationViewModel.PriorityBadgeText), changed);
        Assert.DoesNotContain(nameof(MentionNotificationViewModel.HasPriority), changed);
        Assert.DoesNotContain(nameof(MentionNotificationViewModel.IsMinorFix), changed);

        // P3 -> P0: IsMinorFix changes (true->false), HasPriority stays true
        changed.Clear();
        vm.ApplyPriority(NotificationPriority.P0);
        Assert.False(vm.IsMinorFix);
        Assert.Contains(nameof(MentionNotificationViewModel.Priority), changed);
        Assert.Contains(nameof(MentionNotificationViewModel.PriorityBadgeText), changed);
        Assert.Contains(nameof(MentionNotificationViewModel.IsMinorFix), changed);
        Assert.DoesNotContain(nameof(MentionNotificationViewModel.HasPriority), changed);

        // Same value -> no notifications
        changed.Clear();
        vm.ApplyPriority(NotificationPriority.P0);
        Assert.Empty(changed);
    }

    [Fact]
    public void UpdateTriageResult_And_UpdateTriageResults_PersistAndUpdatePriority()
    {
        var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(t0);
        using var service = CreateService(timeProvider, out _, out _);

        service.AddMentions(
        [
            CreateNotification("pr:1:comment:1", 1, t0, NotificationSourceKind.PullRequest) with
            {
                Priority = NotificationPriority.P3
            },
            CreateNotification("wi:2:comment:1", 2, t0.AddMinutes(1))
        ]);

        Assert.Equal(NotificationPriority.P3, service.FindById("pr:1:comment:1")!.Priority);
        Assert.Equal(NotificationPriority.Unknown, service.FindById("wi:2:comment:1")!.Priority);

        Assert.True(service.UpdateTriageResult(
            "pr:1:comment:1",
            NotificationTriageCategory.Ai,
            ["Alice"],
            NotificationPriority.P2));

        Assert.Equal(NotificationPriority.P2, service.FindById("pr:1:comment:1")!.Priority);

        var updatedCount = service.UpdateTriageResults(
            new Dictionary<string, Addor.Core.Triage.NotificationTriageResult>
            {
                ["wi:2:comment:1"] = new(NotificationTriageCategory.H00man, ["Bob"], NotificationPriority.P0)
            });

        Assert.Equal(1, updatedCount);
        Assert.Equal(NotificationPriority.P0, service.FindById("wi:2:comment:1")!.Priority);

        using var reloaded = CreateService(timeProvider, out _, out _);
        reloaded.Load();
        Assert.Equal(NotificationPriority.P2, reloaded.FindById("pr:1:comment:1")!.Priority);
        Assert.Equal(NotificationPriority.P0, reloaded.FindById("wi:2:comment:1")!.Priority);
    }

    private NotificationService CreateService(
        FakeTimeProvider timeProvider,
        out FakeBrowserLauncher browserLauncher,
        out InlineUiThreadDispatcher dispatcher)
    {
        browserLauncher = new FakeBrowserLauncher();
        dispatcher = new InlineUiThreadDispatcher();
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        return new NotificationService(
            store,
            browserLauncher,
            timeProvider,
            dispatcher,
            NullLogger<NotificationService>.Instance);
    }

    private static MentionNotification CreateNotification(
        string id,
        int itemId,
        DateTimeOffset mentionedAtUtc,
        NotificationSourceKind kind = NotificationSourceKind.WorkItem) => new()
        {
            Id = id,
            SourceKind = kind,
            ItemId = itemId,
            SourceLabel = kind switch
            {
                NotificationSourceKind.WorkItem => "Bug",
                NotificationSourceKind.PullRequest => "Pull Request",
                NotificationSourceKind.PullRequestReviewer => "PR Reviewer",
                _ => "Notification"
            },
            Title = $"Title for {id}",
            Project = "Contoso",
            AuthorDisplayName = "Ada Lovelace",
            Snippet = "@user please review",
            DeepLinkUrl = $"https://dev.azure.com/contoso/Contoso/_workitems/edit/{itemId}",
            MentionedAtUtc = mentionedAtUtc
        };

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeBrowserLauncher : IBrowserLauncher
    {
        public bool ShouldSucceed { get; set; } = true;

        public List<string> OpenedUrls { get; } = [];

        public bool TryOpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return ShouldSucceed;
        }
    }

    private sealed class InlineUiThreadDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public void BeginInvoke(Action action) => action();
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow = initialUtcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, _utcNow + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            foreach (var timer in _timers.ToArray())
            {
                timer.FireIfDue(_utcNow);
            }
        }

        private sealed class FakeTimer(
            FakeTimeProvider owner,
            TimerCallback callback,
            object? state,
            DateTimeOffset? triggerAt) : ITimer
        {
            private DateTimeOffset? _triggerAt = triggerAt;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                _triggerAt = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : owner.GetUtcNow() + dueTime;
                return true;
            }

            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || _triggerAt is not { } target || now < target)
                {
                    return;
                }

                _triggerAt = null;
                callback(state);
            }

            public void Dispose()
            {
                _disposed = true;
                _triggerAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
