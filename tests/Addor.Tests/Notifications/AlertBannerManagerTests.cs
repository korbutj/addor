using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests.Notifications;

public sealed class AlertBannerManagerTests
{
    [Fact]
    public void CalculateStackPositions_SingleBanner_PlacesBottomRightWithMargin()
    {
        var workArea = new BannerRect(0, 0, 1920, 1040);

        var positions = AlertBannerLayoutCalculator.CalculateStackPositions(
            workArea,
            [AlertBannerLayoutCalculator.DefaultBannerHeight]);

        var rect = Assert.Single(positions);
        Assert.Equal(1920 - 16 - 380, rect.Left);
        Assert.Equal(1040 - 16 - 156, rect.Top);
        Assert.Equal(380, rect.Width);
        Assert.Equal(156, rect.Height);
    }

    [Fact]
    public void CalculateStackPositions_ThreeBanners_StackUpwardsWithoutOverlapOrTaskbarOverlap()
    {
        var workArea = new BannerRect(0, 0, 1920, 1040);
        double[] heights = [156, 170, 148];

        var positions = AlertBannerLayoutCalculator.CalculateStackPositions(workArea, heights);

        Assert.Equal(3, positions.Count);

        // Slot 0 (bottom-most, closest to taskbar)
        Assert.Equal(1040 - 16 - 156, positions[0].Top);
        Assert.Equal(1040 - 16, positions[0].Top + positions[0].Height);

        // Slot 1 above Slot 0 with 12 DIP spacing
        Assert.Equal(positions[0].Top - 12 - 170, positions[1].Top);
        Assert.True(positions[1].Top + positions[1].Height <= positions[0].Top);

        // Slot 2 above Slot 1 with 12 DIP spacing
        Assert.Equal(positions[1].Top - 12 - 148, positions[2].Top);
        Assert.True(positions[2].Top + positions[2].Height <= positions[1].Top);

        foreach (var rect in positions)
        {
            Assert.True(rect.Left >= workArea.Left);
            Assert.True(rect.Left + rect.Width <= workArea.Left + workArea.Width);
            Assert.True(rect.Top >= workArea.Top);
            Assert.True(rect.Top + rect.Height <= workArea.Top + workArea.Height);
        }
    }

    [Fact]
    public void CalculateStackPositions_DpiScaledOrOffsetWorkArea_ClampsInsideWorkAreaAndRespectsTaskbar()
    {
        // Simulated 150% DPI secondary monitor with top taskbar (Top = 32, Left = 1280) and compact height
        var workArea = new BannerRect(1280, 32, 360, 300);
        double[] heights = [156, 156, 156];

        var positions = AlertBannerLayoutCalculator.CalculateStackPositions(workArea, heights);

        Assert.Equal(3, positions.Count);
        foreach (var rect in positions)
        {
            Assert.True(rect.Left >= workArea.Left);
            Assert.True(rect.Left + rect.Width <= workArea.Left + workArea.Width);
            Assert.True(rect.Top >= workArea.Top);
            Assert.True(rect.Top + rect.Height <= workArea.Top + workArea.Height);
        }
    }

    [Fact]
    public void CalculateStackPositions_EmptyHeights_ReturnsEmpty()
    {
        var positions = AlertBannerLayoutCalculator.CalculateStackPositions(
            new BannerRect(0, 0, 1920, 1040),
            []);

        Assert.Empty(positions);
    }

    [Theory]
    [InlineData(0, "Just now")]
    [InlineData(45, "Just now")]
    [InlineData(60, "1m ago")]
    [InlineData(180, "3m ago")]
    [InlineData(3599, "59m ago")]
    [InlineData(3600, "1h ago")]
    [InlineData(7200, "2h ago")]
    [InlineData(86400, "1d ago")]
    [InlineData(259200, "3d ago")]
    public void FormatRelativeTimestamp_FormatsExpectedBuckets(int secondsAgo, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);
        var mentionedAt = now.AddSeconds(-secondsAgo);

        Assert.Equal(expected, AlertBannerLayoutCalculator.FormatRelativeTimestamp(mentionedAt, now));
    }

    [Fact]
    public void FormatRelativeTimestamp_FutureTimestamp_ReturnsJustNow()
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);
        Assert.Equal("Just now", AlertBannerLayoutCalculator.FormatRelativeTimestamp(now.AddMinutes(2), now));
    }

    [Fact]
    public void SanitizePreview_CollapsesWhitespaceAndTruncatesWithEllipsis()
    {
        Assert.Equal(string.Empty, AlertBannerLayoutCalculator.SanitizePreview(null));
        Assert.Equal(string.Empty, AlertBannerLayoutCalculator.SanitizePreview("   \r\n\t  "));

        var collapsed = AlertBannerLayoutCalculator.SanitizePreview("  Hello\r\n\tworld   from\n\n  Azure   DevOps  ");
        Assert.Equal("Hello world from Azure DevOps", collapsed);

        var longText = new string('a', 30) + " " + new string('b', 30);
        var truncated = AlertBannerLayoutCalculator.SanitizePreview(longText, maxLength: 35);
        Assert.EndsWith("...", truncated);
        Assert.True(truncated.Length <= 35);
    }

    [Fact]
    public void ShowMentions_UpToThreeMentions_StacksBottomRightAndTracksProperties()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();
        var workArea = new BannerRect(0, 0, 1920, 1040);

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => workArea,
            NullLogger<AlertBannerManager>.Instance);

        var added = service.AddMentions([
            CreateNotification("wi:1:comment:1", 1, timeProvider.GetUtcNow().AddMinutes(-3), NotificationSourceKind.WorkItem),
            CreateNotification("pr:r:2:thread:1:comment:1", 2, timeProvider.GetUtcNow().AddHours(-2), NotificationSourceKind.PullRequest),
            CreateNotification("pr:r:3:reviewer:guid", 3, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequestReviewer)
        ]);

        manager.ShowMentions(added);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal(3, handles.Count);
        Assert.All(handles, h =>
        {
            Assert.True(h.IsShown);
            Assert.False(h.IsClosed);
            Assert.False(h.ViewModel.HasOverflow);
        });

        // Verify stacked bottom-up order without overlap
        Assert.True(handles[0].Top > handles[1].Top);
        Assert.True(handles[1].Top > handles[2].Top);
        Assert.True(handles[2].Top >= workArea.Top);
        Assert.True(handles[0].Top + handles[0].Height <= workArea.Top + workArea.Height);
    }

    [Fact]
    public void ShowMentions_BurstOfFive_StacksThreeAndQueuesRestWithOverflowOnTopBanner()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddSeconds(-10)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddSeconds(-20)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddSeconds(-30)),
            CreateNotification("id:5", 5, timeProvider.GetUtcNow().AddSeconds(-40))
        ]);

        manager.ShowMentions(added);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(2, manager.QueuedCount);
        Assert.Equal(3, handles.Count);

        // Only top-most visible banner (index 2) reports overflow
        Assert.False(handles[0].ViewModel.HasOverflow);
        Assert.False(handles[1].ViewModel.HasOverflow);
        Assert.True(handles[2].ViewModel.HasOverflow);
        Assert.Equal(2, handles[2].ViewModel.QueuedOverflowCount);
        Assert.Equal("+2 more queued", handles[2].ViewModel.OverflowText);
    }

    [Fact]
    public void OpenAction_OpensBrowserMarksReadClosesBannerRepositionsAndPromotesQueued()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out var browserLauncher);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddMinutes(-3)),
            CreateNotification("id:5", 5, timeProvider.GetUtcNow().AddMinutes(-4))
        ]);

        manager.ShowMentions(added);
        var bottomInitialTop = handles[0].Top;

        // Open the bottom-most banner (id:1)
        handles[0].ViewModel.Open();

        Assert.Single(browserLauncher.OpenedUrls);
        Assert.Contains("https://dev.azure.com/org/proj/_workitems/edit/1", browserLauncher.OpenedUrls);
        Assert.True(service.FindById("id:1")!.IsRead);
        Assert.True(service.FindById("id:1")!.IsOpened);
        Assert.True(handles[0].IsClosed);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);
        Assert.Equal(4, handles.Count);

        // Remaining id:2 shifted down into bottom slot, id:4 promoted into top slot with +1 overflow
        Assert.Equal(bottomInitialTop, handles[1].Top);
        Assert.False(handles[1].ViewModel.HasOverflow);
        Assert.False(handles[2].ViewModel.HasOverflow);
        Assert.True(handles[3].ViewModel.HasOverflow);
        Assert.Equal("id:4", handles[3].ViewModel.Id);
        Assert.Equal("+1 more queued", handles[3].ViewModel.OverflowText);
    }

    [Fact]
    public void DismissAction_DoesNotMarkUnreadAsReadAndPromotesNextQueued()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddMinutes(-3))
        ]);

        manager.ShowMentions(added);
        Assert.Equal(4, service.UnreadCount);

        handles[1].ViewModel.Dismiss();

        var dismissedMention = service.FindById("id:2")!;
        Assert.False(dismissedMention.IsRead);
        Assert.True(dismissedMention.IsUnread);
        Assert.True(dismissedMention.IsDismissed);
        Assert.Equal(4, service.UnreadCount);
        Assert.True(handles[1].IsClosed);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal("id:4", handles[3].ViewModel.Id);
        Assert.All(handles.Where(h => !h.IsClosed), h => Assert.False(h.ViewModel.HasOverflow));
    }

    [Fact]
    public void SnoozeAction_HidesBannerPromotesNextAndAllowsRetriggerWhenSnoozeExpires()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        NotificationRaisedEventArgs? retriggeredArgs = null;
        service.NotificationRaised += (_, e) =>
        {
            if (e.IsSnoozeRetrigger)
            {
                retriggeredArgs = e;
                manager.ShowMentions(e.Mentions);
            }
        };

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddMinutes(-3))
        ]);

        manager.ShowMentions(added);

        // Snooze id:1 for 5 minutes
        handles[0].ViewModel.Snooze5Minutes();

        Assert.True(handles[0].IsClosed);
        Assert.True(service.FindById("id:1")!.IsSnoozed);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal("id:4", handles[3].ViewModel.Id);

        // Dismiss remaining 3 banners so id:1 has an open slot when snooze expires
        handles[1].ViewModel.Dismiss();
        handles[2].ViewModel.Dismiss();
        handles[3].ViewModel.Dismiss();
        Assert.Equal(0, manager.VisibleCount);

        // Advance time by 5 minutes -> snooze re-triggers and banner re-appears
        timeProvider.Advance(TimeSpan.FromMinutes(5));

        Assert.NotNull(retriggeredArgs);
        Assert.True(retriggeredArgs!.IsSnoozeRetrigger);
        Assert.Equal(1, manager.VisibleCount);
        Assert.Equal(5, handles.Count);
        Assert.Equal("id:1", handles[4].ViewModel.Id);
        Assert.Equal("5m ago", handles[4].ViewModel.RelativeTimestamp);
    }

    [Fact]
    public void ExternalMentionStateChanged_ClosesVisibleOrRemovesQueuedAndPromotes()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddMinutes(-3)),
            CreateNotification("id:5", 5, timeProvider.GetUtcNow().AddMinutes(-4))
        ]);

        manager.ShowMentions(added);

        // Marking queued item id:4 read externally removes it from queue and updates overflow badge
        service.MarkRead("id:4");
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);
        Assert.Equal("+1 more queued", handles[2].ViewModel.OverflowText);

        // Marking visible item id:1 read externally closes it and promotes remaining queued item id:5
        service.MarkRead("id:1");
        Assert.True(handles[0].IsClosed);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal("id:5", handles[3].ViewModel.Id);
        Assert.False(handles[3].ViewModel.HasOverflow);
    }

    [Fact]
    public void ShowMentions_DeduplicatesVisibleAndQueuedMentionsCaseInsensitively()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddMinutes(-3))
        ]);

        manager.ShowMentions(added);

        // Re-show duplicates (including different casing for queued item)
        var duplicateVisible = MentionNotificationViewModel.FromStateEntry(added[0].ToStateEntry() with { Id = "ID:1" });
        var duplicateQueued = MentionNotificationViewModel.FromStateEntry(added[3].ToStateEntry() with { Id = "ID:4" });
        manager.ShowMentions([added[0], duplicateVisible, duplicateQueued]);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);
        Assert.Equal(3, handles.Count);
    }

    [Fact]
    public void DismissBanner_DismissAll_And_Dispose_CloseAllHandlesCleanly()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow()),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1)),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2)),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddMinutes(-3))
        ]);

        manager.ShowMentions(added);
        manager.DismissBanner("id:1");

        Assert.True(handles[0].IsClosed);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);

        manager.DismissAll();
        Assert.Equal(0, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.All(handles, h => Assert.True(h.IsClosed));

        // Re-show and verify Dispose closes all handles and unsubscribes
        manager.ShowMentions([added[0], added[1]]);
        Assert.Equal(2, manager.VisibleCount);

        manager.Dispose();
        Assert.Equal(0, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.All(handles, h => Assert.True(h.IsClosed));

        // Idempotent after Dispose
        manager.Dispose();
        manager.ShowMentions([added[2]]);
        Assert.Equal(0, manager.VisibleCount);
    }

    [Fact]
    public void AlertBannerViewModel_FullMessageAndHasPeekableMessage_HandleAllCases()
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);

        var nullMessageVm = CreateViewModel("id:null", "@user please review", fullMessage: null, nowUtc: now);
        Assert.Equal(string.Empty, nullMessageVm.FullMessage);
        Assert.False(nullMessageVm.HasPeekableMessage);
        Assert.False(nullMessageVm.IsPeekExpanded);
        Assert.Equal("Peek", nullMessageVm.PeekButtonText);

        var whitespaceMessageVm = CreateViewModel("id:ws", "@user please review", fullMessage: "  \r\n\t ", nowUtc: now);
        Assert.Equal(string.Empty, whitespaceMessageVm.FullMessage);
        Assert.False(whitespaceMessageVm.HasPeekableMessage);

        var identicalSingleLineVm = CreateViewModel(
            "id:same",
            "  @user please review  ",
            fullMessage: "  @user please review  ",
            nowUtc: now);
        Assert.Equal("@user please review", identicalSingleLineVm.PreviewText);
        Assert.Equal("@user please review", identicalSingleLineVm.FullMessage);
        Assert.False(identicalSingleLineVm.HasPeekableMessage);

        var multilineVm = CreateViewModel(
            "id:multi",
            "@user line 1 line 2",
            fullMessage: "  @user line 1\nline 2  ",
            nowUtc: now);
        Assert.Equal("@user line 1\nline 2", multilineVm.FullMessage);
        Assert.True(multilineVm.HasPeekableMessage);

        var crOnlyMultilineVm = CreateViewModel(
            "id:cr",
            "line 1 line 2",
            fullMessage: "line 1\rline 2",
            nowUtc: now);
        Assert.True(crOnlyMultilineVm.HasPeekableMessage);

        var truncatedVm = CreateViewModel(
            "id:trunc",
            "@user short snippet...",
            fullMessage: "@user short snippet followed by a much longer full comment",
            nowUtc: now);
        Assert.True(truncatedVm.HasPeekableMessage);
    }

    [Fact]
    public void AlertBannerViewModel_TogglePeek_RaisesEventsAndGuardsNonPeekable()
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);

        // Non-peekable cannot be expanded
        var nonPeekableEvents = new List<string>();
        var nonPeekableChanged = new List<bool>();
        var nonPeekableCallbackCount = 0;
        var nonPeekableVm = CreateViewModel(
            "id:nonpeek",
            "Same line",
            fullMessage: "Same line",
            nowUtc: now,
            onPeekToggled: (_, _) => nonPeekableCallbackCount++);
        nonPeekableVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                nonPeekableEvents.Add(e.PropertyName);
            }
        };
        nonPeekableVm.PeekExpandedChanged += (_, expanded) => nonPeekableChanged.Add(expanded);

        nonPeekableVm.TogglePeek();
        nonPeekableVm.SetPeekExpanded(true);
        Assert.False(nonPeekableVm.IsPeekExpanded);
        Assert.Equal("Peek", nonPeekableVm.PeekButtonText);
        Assert.Empty(nonPeekableEvents);
        Assert.Empty(nonPeekableChanged);
        Assert.Equal(0, nonPeekableCallbackCount);

        // Peekable expands and collapses cleanly
        var changedProps = new List<string>();
        var peekEvents = new List<bool>();
        var callbackRecords = new List<(string Id, bool Expanded)>();
        var peekableVm = CreateViewModel(
            "id:peek",
            "@user line 1...",
            fullMessage: "@user line 1\nline 2",
            nowUtc: now,
            onPeekToggled: (id, expanded) => callbackRecords.Add((id, expanded)));
        peekableVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changedProps.Add(e.PropertyName);
            }
        };
        peekableVm.PeekExpandedChanged += (_, expanded) => peekEvents.Add(expanded);

        // Idempotent false call does nothing
        peekableVm.SetPeekExpanded(false);
        Assert.Empty(changedProps);

        peekableVm.TogglePeek();
        Assert.True(peekableVm.IsPeekExpanded);
        Assert.Equal("Hide", peekableVm.PeekButtonText);
        Assert.Equal([nameof(AlertBannerViewModel.IsPeekExpanded), nameof(AlertBannerViewModel.PeekButtonText)], changedProps);
        Assert.Equal([true], peekEvents);
        Assert.Equal([("id:peek", true)], callbackRecords);

        // Idempotent true call does nothing
        changedProps.Clear();
        peekableVm.SetPeekExpanded(true);
        Assert.Empty(changedProps);

        peekableVm.TogglePeek();
        Assert.False(peekableVm.IsPeekExpanded);
        Assert.Equal("Peek", peekableVm.PeekButtonText);
        Assert.Equal([nameof(AlertBannerViewModel.IsPeekExpanded), nameof(AlertBannerViewModel.PeekButtonText)], changedProps);
        Assert.Equal([true, false], peekEvents);
        Assert.Equal([("id:peek", true), ("id:peek", false)], callbackRecords);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void AlertBannerManager_NonPositiveAutoDismissDuration_Throws(int seconds)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);

        Assert.Throws<ArgumentOutOfRangeException>(() => new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            autoDismissDuration: TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void AutoDismiss_PausesWhilePeekExpanded_ResumesOnCollapse_AndPromotesQueuedBanner()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040),
            NullLogger<AlertBannerManager>.Instance,
            autoDismissDuration: TimeSpan.FromSeconds(10));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow(), fullMessage: "Line 1\nLine 2\nLine 3"),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddSeconds(-5), fullMessage: "Another\nmultiline"),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddSeconds(-10), fullMessage: "Third\nmultiline"),
            CreateNotification("id:4", 4, timeProvider.GetUtcNow().AddSeconds(-15), fullMessage: "Queued\nmultiline")
        ]);

        manager.ShowMentions(added);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);

        // Advance 4s -> id:1 has 6s remaining
        timeProvider.Advance(TimeSpan.FromSeconds(4));
        Assert.False(handles[0].IsClosed);

        // Expand peek on id:1, keep id:2 and id:3 expanded too or verify id:1 stays open past 10s
        handles[0].ViewModel.TogglePeek();
        handles[1].ViewModel.TogglePeek();
        handles[2].ViewModel.TogglePeek();

        // Advance 20s while expanded -> NONE should auto-dismiss
        timeProvider.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);
        Assert.False(handles[0].IsClosed);
        Assert.False(handles[1].IsClosed);
        Assert.False(handles[2].IsClosed);

        // Collapse peek on id:1 -> 6s remaining resumes
        handles[0].ViewModel.TogglePeek();

        // Advance 5s -> id:1 still visible (1s left)
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        Assert.False(handles[0].IsClosed);
        Assert.Equal(3, manager.VisibleCount);

        // Advance 1s -> id:1 auto-dismisses, id:4 is promoted and remains unread
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True(handles[0].IsClosed);
        Assert.True(service.FindById("id:1")!.IsUnread);
        Assert.False(handles[1].IsClosed);
        Assert.False(handles[2].IsClosed);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal(4, handles.Count);
        Assert.Equal("id:4", handles[3].ViewModel.Id);

        // Promoted id:4 gets its own full 10s timer; advance 9s -> still visible, advance 1s -> auto-dismisses
        timeProvider.Advance(TimeSpan.FromSeconds(9));
        Assert.False(handles[3].IsClosed);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True(handles[3].IsClosed);
        Assert.Equal(2, manager.VisibleCount);
    }

    [Fact]
    public void AutoDismiss_MultiplePeekCyclesAndDispose_PreserveRemainingTimeAndCleanUpTimers()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040),
            autoDismissDuration: TimeSpan.FromSeconds(10));

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow(), fullMessage: "Line 1\nLine 2"),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddSeconds(-1), fullMessage: "Line A\nLine B")
        ]);

        manager.ShowMentions(added);

        // Cycle 1: 2s elapsed -> pause (8s remaining) -> advance 15s -> resume
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        handles[0].ViewModel.SetPeekExpanded(true);
        timeProvider.Advance(TimeSpan.FromSeconds(15));
        Assert.False(handles[0].IsClosed);
        // id:2 (which was not expanded) auto-dismissed at 10s
        Assert.True(handles[1].IsClosed);
        handles[0].ViewModel.SetPeekExpanded(false);

        // Cycle 2: 3s elapsed -> pause (5s remaining) -> advance 10s -> resume
        timeProvider.Advance(TimeSpan.FromSeconds(3));
        Assert.False(handles[0].IsClosed);
        handles[0].ViewModel.SetPeekExpanded(true);
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        Assert.False(handles[0].IsClosed);
        handles[0].ViewModel.SetPeekExpanded(false);

        // Advance 4s -> still visible (1s left)
        timeProvider.Advance(TimeSpan.FromSeconds(4));
        Assert.False(handles[0].IsClosed);

        // Dispose cancels remaining timer cleanly without throwing on subsequent time advances
        manager.Dispose();
        Assert.True(handles[0].IsClosed);
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, manager.VisibleCount);
    }

    [Fact]
    public void PeekToggle_RepositionsStackedBannersWithinWorkAreaBoundsOnExpandAndCollapse()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();
        var workArea = new BannerRect(0, 0, 1920, 1040);

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => workArea);

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow(), fullMessage: "Line 1\nLine 2\nLine 3\nLine 4"),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1), fullMessage: "Another\nmultiline"),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2), fullMessage: "Third\nmultiline")
        ]);

        manager.ShowMentions(added);

        var initialTops = handles.Select(h => h.Top).ToArray();

        // Expand bottom banner (id:1) and simulate WPF SizeToContent height growth (+160 DIPs)
        handles[0].ViewModel.TogglePeek();
        handles[0].SetHeight(AlertBannerLayoutCalculator.DefaultBannerHeight + 160);

        // Bottom banner shifts up to remain anchored above taskbar margin; upper banners shift up with 12 DIP spacing
        Assert.Equal(workArea.Height - AlertBannerLayoutCalculator.DefaultMargin - handles[0].Height, handles[0].Top);
        Assert.Equal(handles[0].Top - AlertBannerLayoutCalculator.DefaultVerticalSpacing - handles[1].Height, handles[1].Top);
        Assert.Equal(handles[1].Top - AlertBannerLayoutCalculator.DefaultVerticalSpacing - handles[2].Height, handles[2].Top);
        AssertBoundsWithinWorkArea(handles, workArea);

        // Collapse bottom banner back to default height -> returns cleanly to original positions
        handles[0].ViewModel.TogglePeek();
        handles[0].SetHeight(AlertBannerLayoutCalculator.DefaultBannerHeight);

        Assert.Equal(initialTops, handles.Select(h => h.Top).ToArray());
        AssertBoundsWithinWorkArea(handles, workArea);
    }

    [Fact]
    public void PeekToggle_CompactWorkArea_ClampsExpandedStackedBannersInsideWorkArea()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();
        var compactWorkArea = new BannerRect(100, 40, 800, 420);

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => compactWorkArea);

        var added = service.AddMentions([
            CreateNotification("id:1", 1, timeProvider.GetUtcNow(), fullMessage: "Line 1\nLine 2\nLine 3"),
            CreateNotification("id:2", 2, timeProvider.GetUtcNow().AddMinutes(-1), fullMessage: "Line A\nLine B\nLine C"),
            CreateNotification("id:3", 3, timeProvider.GetUtcNow().AddMinutes(-2), fullMessage: "Line X\nLine Y\nLine Z")
        ]);

        manager.ShowMentions(added);

        // Expand top and middle banners significantly on a compact work area
        handles[1].ViewModel.TogglePeek();
        handles[1].SetHeight(320);
        handles[2].ViewModel.TogglePeek();
        handles[2].SetHeight(320);

        AssertBoundsWithinWorkArea(handles, compactWorkArea);
    }

    [Fact]
    public void ShowMentions_SamePullRequestMixedKindsInBatch_ProducesSingleGroupedPill()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("pr:10:c1", 10, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest, "First comment"),
            CreateNotification("pr:10:rev", 10, timeProvider.GetUtcNow().AddMinutes(-1), NotificationSourceKind.PullRequestReviewer, "Assigned as required reviewer"),
            CreateNotification("pr:10:owned", 10, timeProvider.GetUtcNow().AddMinutes(-2), NotificationSourceKind.OwnedPullRequestComment, "Reply on owned PR"),
            CreateNotification("pr:20:c1", 20, timeProvider.GetUtcNow().AddMinutes(-3), NotificationSourceKind.PullRequest, "Different PR"),
            CreateNotification("wi:10:c1", 10, timeProvider.GetUtcNow().AddMinutes(-4), NotificationSourceKind.WorkItem, "Work item same id")
        ]);

        manager.ShowMentions(added);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal(3, handles.Count);

        var groupedHandle = handles[0];
        Assert.True(groupedHandle.ViewModel.IsGrouped);
        Assert.Equal(3, groupedHandle.ViewModel.TotalCommentCount);
        Assert.Equal("1 / 3", groupedHandle.ViewModel.PositionLabel);
        Assert.Equal(["pr:10:c1", "pr:10:rev", "pr:10:owned"], groupedHandle.ViewModel.Mentions.Select(m => m.Id));

        Assert.False(handles[1].ViewModel.IsGrouped);
        Assert.Equal("pr:20:c1", handles[1].ViewModel.Id);
        Assert.False(handles[2].ViewModel.IsGrouped);
        Assert.Equal("wi:10:c1", handles[2].ViewModel.Id);
    }

    [Fact]
    public void ShowMentions_SubsequentNotificationsForVisibleOrQueuedPr_MergeIntoExistingPill()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var initial = service.AddMentions([
            CreateNotification("pr:1:c1", 1, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest, "PR 1 first"),
            CreateNotification("wi:2:c1", 2, timeProvider.GetUtcNow().AddSeconds(-1), NotificationSourceKind.WorkItem, "WI 2"),
            CreateNotification("wi:3:c1", 3, timeProvider.GetUtcNow().AddSeconds(-2), NotificationSourceKind.WorkItem, "WI 3"),
            CreateNotification("pr:4:c1", 4, timeProvider.GetUtcNow().AddSeconds(-3), NotificationSourceKind.PullRequest, "PR 4 queued first")
        ]);

        manager.ShowMentions(initial);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);

        // Subsequent arrivals for visible PR #1 and queued PR #4
        var followUp = service.AddMentions([
            CreateNotification("pr:1:c2", 1, timeProvider.GetUtcNow().AddSeconds(10), NotificationSourceKind.OwnedPullRequestComment, "PR 1 second"),
            CreateNotification("pr:4:c2", 4, timeProvider.GetUtcNow().AddSeconds(11), NotificationSourceKind.PullRequestReviewer, "PR 4 queued second")
        ]);

        manager.ShowMentions(followUp);

        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount); // PR #4 stayed a single queued pill
        Assert.Equal(3, handles.Count);

        Assert.True(handles[0].ViewModel.IsGrouped);
        Assert.Equal(2, handles[0].ViewModel.TotalCommentCount);
        Assert.Equal(["pr:1:c1", "pr:1:c2"], handles[0].ViewModel.Mentions.Select(m => m.Id));

        // Dismiss a visible work item -> queued PR #4 promotes as a single grouped pill with 2 comments
        handles[1].ViewModel.Dismiss();
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal(4, handles.Count);
        Assert.True(handles[3].ViewModel.IsGrouped);
        Assert.Equal(["pr:4:c1", "pr:4:c2"], handles[3].ViewModel.Mentions.Select(m => m.Id));
    }

    [Fact]
    public void ShowMentions_SameWorkItemAndAssignment_ProduceSingleGroupedPillAndMergeLiveUpdates()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var initial = service.AddMentions([
            CreateNotification("wi:10:c1", 10, timeProvider.GetUtcNow(), NotificationSourceKind.WorkItem, "WI 10 comment 1"),
            CreateNotification("wia:10", 10, timeProvider.GetUtcNow().AddSeconds(-1), NotificationSourceKind.WorkItemAssignment, "WI 10 assigned"),
            CreateNotification("pr:10:c1", 10, timeProvider.GetUtcNow().AddSeconds(-2), NotificationSourceKind.PullRequest, "PR 10 comment 1")
        ]);

        manager.ShowMentions(initial);

        Assert.Equal(2, manager.VisibleCount);
        Assert.Equal(2, handles.Count);

        var wiGroup = handles[0].ViewModel;
        Assert.True(wiGroup.IsGrouped);
        Assert.Equal(["wi:10:c1", "wia:10"], wiGroup.Mentions.Select(m => m.Id));

        var prBanner = handles[1].ViewModel;
        Assert.False(prBanner.IsGrouped);
        Assert.Equal("pr:10:c1", prBanner.Id);

        // Live follow-up comment for Work Item 10 merges into the existing visible pill
        var followUp = service.AddMentions([
            CreateNotification("wi:10:c2", 10, timeProvider.GetUtcNow().AddSeconds(10), NotificationSourceKind.WorkItem, "WI 10 comment 2")
        ]);
        manager.ShowMentions(followUp);

        Assert.Equal(2, manager.VisibleCount);
        Assert.Equal(2, handles.Count);
        Assert.Equal(["wi:10:c1", "wia:10", "wi:10:c2"], wiGroup.Mentions.Select(m => m.Id));
    }

    [Fact]
    public void GroupedBanner_OpenAction_OpensSelectedCommentAndClosesPillOnlyWhenEmpty()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out var browserLauncher);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var n1 = CreateNotification("pr:55:c1", 55, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest) with
        {
            DeepLinkUrl = "https://dev.azure.com/org/proj/_git/repo/pullrequest/55?comment=1"
        };
        var n2 = CreateNotification("pr:55:c2", 55, timeProvider.GetUtcNow().AddMinutes(-1), NotificationSourceKind.OwnedPullRequestComment) with
        {
            DeepLinkUrl = "https://dev.azure.com/org/proj/_git/repo/pullrequest/55?comment=2"
        };

        var added = service.AddMentions([n1, n2]);
        manager.ShowMentions(added);

        var handle = Assert.Single(handles);
        handle.ViewModel.NextComment();
        handle.ViewModel.Open();

        Assert.Single(browserLauncher.OpenedUrls);
        Assert.Equal("https://dev.azure.com/org/proj/_git/repo/pullrequest/55?comment=2", browserLauncher.OpenedUrls[0]);
        Assert.True(service.FindById("pr:55:c2")!.IsRead);
        Assert.False(service.FindById("pr:55:c1")!.IsRead);
        Assert.False(handle.IsClosed);
        Assert.Equal(1, manager.VisibleCount);
        Assert.Equal(1, handle.ViewModel.TotalCommentCount);
        Assert.Equal("pr:55:c1", handle.ViewModel.Id);

        // Opening the final comment closes the pill
        handle.ViewModel.Open();
        Assert.True(service.FindById("pr:55:c1")!.IsRead);
        Assert.True(handle.IsClosed);
        Assert.Equal(0, manager.VisibleCount);
    }

    [Fact]
    public void GroupedBanner_DismissAndSnoozeApplyToAllGroupedNotifications()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("pr:10:c1", 10, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest),
            CreateNotification("pr:10:c2", 10, timeProvider.GetUtcNow().AddMinutes(1), NotificationSourceKind.OwnedPullRequestComment),
            CreateNotification("pr:20:c1", 20, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest),
            CreateNotification("pr:20:c2", 20, timeProvider.GetUtcNow().AddMinutes(1), NotificationSourceKind.PullRequestReviewer)
        ]);

        manager.ShowMentions(added);
        Assert.Equal(2, manager.VisibleCount);

        handles[0].ViewModel.Dismiss();
        Assert.True(handles[0].IsClosed);
        Assert.True(service.FindById("pr:10:c1")!.IsDismissed);
        Assert.True(service.FindById("pr:10:c2")!.IsDismissed);
        Assert.Equal(1, manager.VisibleCount);

        handles[1].ViewModel.Snooze15Minutes();
        Assert.True(handles[1].IsClosed);
        Assert.True(service.FindById("pr:20:c1")!.IsSnoozed);
        Assert.True(service.FindById("pr:20:c2")!.IsSnoozed);
        Assert.Equal(0, manager.VisibleCount);
    }

    [Fact]
    public void GroupedBanner_ExternalMentionStateChanged_RemovesOnlyAffectedNotificationUntilEmpty()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var handles = new List<FakeBannerWindowHandle>();

        using var manager = new AlertBannerManager(
            service,
            timeProvider,
            new InlineUiThreadDispatcher(),
            vm =>
            {
                var handle = new FakeBannerWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new BannerRect(0, 0, 1920, 1040));

        var added = service.AddMentions([
            CreateNotification("pr:1:c1", 1, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest),
            CreateNotification("pr:1:c2", 1, timeProvider.GetUtcNow().AddSeconds(-1), NotificationSourceKind.OwnedPullRequestComment),
            CreateNotification("wi:2", 2, timeProvider.GetUtcNow().AddMinutes(-1), NotificationSourceKind.WorkItem),
            CreateNotification("wi:3", 3, timeProvider.GetUtcNow().AddMinutes(-2), NotificationSourceKind.WorkItem),
            CreateNotification("pr:4:c1", 4, timeProvider.GetUtcNow().AddMinutes(-3), NotificationSourceKind.PullRequest),
            CreateNotification("pr:4:c2", 4, timeProvider.GetUtcNow().AddMinutes(-3).AddSeconds(-1), NotificationSourceKind.PullRequestReviewer)
        ]);

        manager.ShowMentions(added);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(1, manager.QueuedCount);

        // External read on one queued comment keeps queued pill alive with 1 remaining comment
        service.MarkRead("pr:4:c1");
        Assert.Equal(1, manager.QueuedCount);

        // External read on one visible comment keeps visible pill open with 1 remaining comment
        service.MarkRead("pr:1:c1");
        Assert.False(handles[0].IsClosed);
        Assert.Equal(3, manager.VisibleCount);
        Assert.False(handles[0].ViewModel.IsGrouped);
        Assert.Equal("pr:1:c2", handles[0].ViewModel.Id);

        // External read on the remaining visible comment closes the pill and promotes queued PR #4 (with only pr:4:c2)
        service.MarkRead("pr:1:c2");
        Assert.True(handles[0].IsClosed);
        Assert.Equal(3, manager.VisibleCount);
        Assert.Equal(0, manager.QueuedCount);
        Assert.Equal("pr:4:c2", handles[3].ViewModel.Id);
        Assert.False(handles[3].ViewModel.IsGrouped);
    }

    private static void AssertBoundsWithinWorkArea(IReadOnlyList<FakeBannerWindowHandle> handles, BannerRect workArea)
    {
        foreach (var handle in handles)
        {
            Assert.True(handle.Left >= workArea.Left);
            Assert.True(handle.Left + handle.Width <= workArea.Left + workArea.Width);
            Assert.True(handle.Top >= workArea.Top);
            Assert.True(handle.Top + handle.Height <= workArea.Top + workArea.Height);
        }
    }

    private static AlertBannerViewModel CreateViewModel(
        string id,
        string snippet,
        string? fullMessage,
        DateTimeOffset nowUtc,
        Action<string, bool>? onPeekToggled = null)
    {
        var mention = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = id,
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 42,
            SourceLabel = "Bug",
            Title = "Title",
            Project = "proj",
            AuthorDisplayName = "Author",
            Snippet = snippet,
            FullMessage = fullMessage,
            DeepLinkUrl = "https://dev.azure.com/org/proj/_workitems/edit/42",
            MentionedAtUtc = nowUtc.AddMinutes(-2),
            ReceivedAtUtc = nowUtc
        });

        return new AlertBannerViewModel(mention, nowUtc, onPeekToggled: onPeekToggled);
    }

    private static NotificationService CreateNotificationService(
        FakeTimeProvider timeProvider,
        out FakeBrowserLauncher browserLauncher)
    {
        browserLauncher = new FakeBrowserLauncher();
        var service = new NotificationService(
            new InMemoryStateStore(),
            browserLauncher,
            timeProvider,
            new InlineUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);
        service.Load();
        return service;
    }

    private static MentionNotification CreateNotification(
        string id,
        int itemId,
        DateTimeOffset mentionedAtUtc,
        NotificationSourceKind sourceKind = NotificationSourceKind.WorkItem,
        string? snippet = null,
        string? fullMessage = null) => new()
    {
        Id = id,
        SourceKind = sourceKind,
        ItemId = itemId,
        SourceLabel = sourceKind switch
        {
            NotificationSourceKind.WorkItem => "Bug",
            NotificationSourceKind.PullRequest => "Pull Request",
            NotificationSourceKind.PullRequestReviewer => "PR Reviewer",
            _ => "Notification"
        },
        Title = $"Item {itemId} title",
        Project = "proj",
        AuthorDisplayName = $"Author {itemId}",
        Snippet = snippet ?? $"@user please review item {itemId}",
        FullMessage = fullMessage,
        DeepLinkUrl = sourceKind == NotificationSourceKind.WorkItem
            ? $"https://dev.azure.com/org/proj/_workitems/edit/{itemId}"
            : $"https://dev.azure.com/org/proj/_git/repo/pullrequest/{itemId}",
        MentionedAtUtc = mentionedAtUtc
    };

    private sealed class FakeBannerWindowHandle(AlertBannerViewModel viewModel) : IAlertBannerWindowHandle
    {
        private double _height = AlertBannerLayoutCalculator.DefaultBannerHeight;

        public AlertBannerViewModel ViewModel { get; } = viewModel;

        public double Width => AlertBannerLayoutCalculator.DefaultBannerWidth;

        public double Height => _height;

        public double Left { get; private set; }

        public double Top { get; private set; }

        public bool IsShown { get; private set; }

        public bool IsClosed { get; private set; }

        public event EventHandler? Closed;

        public event EventHandler? SizeChanged;

        public void SetHeight(double height)
        {
            _height = height;
            SizeChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Show()
        {
            IsShown = true;
        }

        public void Close()
        {
            if (IsClosed)
            {
                return;
            }

            IsClosed = true;
            Closed?.Invoke(this, EventArgs.Empty);
        }

        public void SetPosition(double left, double top)
        {
            Left = left;
            Top = top;
        }
    }

    private sealed class InMemoryStateStore : INotificationStateStore
    {
        private List<NotificationStateEntry> _entries = [];

        public IReadOnlyList<NotificationStateEntry> Load() => _entries.ToList();

        public void Save(IReadOnlyList<NotificationStateEntry> entries)
        {
            _entries = entries.ToList();
        }
    }

    private sealed class FakeBrowserLauncher : IBrowserLauncher
    {
        public List<string> OpenedUrls { get; } = [];

        public bool TryOpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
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
