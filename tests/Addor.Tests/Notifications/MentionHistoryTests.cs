using System.Runtime.ExceptionServices;
using System.Windows;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests.Notifications;

public sealed class MentionHistoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-mention-history-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Fact]
    public void PositionCalculator_NormalDesktop_AnchorsBottomRightWithMargin()
    {
        var bounds = MentionHistoryPositionCalculator.CalculateBounds(
            workAreaLeft: 0,
            workAreaTop: 0,
            workAreaWidth: 1920,
            workAreaHeight: 1040);

        Assert.Equal(MentionHistoryPositionCalculator.DefaultWidth, bounds.Width);
        Assert.Equal(MentionHistoryPositionCalculator.DefaultHeight, bounds.Height);
        Assert.Equal(1920 - 12 - 400, bounds.Left);
        Assert.Equal(1040 - 12 - 520, bounds.Top);
    }

    [Fact]
    public void PositionCalculator_SmallWorkArea_ShrinksAndClampsInsideWorkArea()
    {
        var constrained = MentionHistoryPositionCalculator.CalculateBounds(
            workAreaLeft: 0,
            workAreaTop: 0,
            workAreaWidth: 360,
            workAreaHeight: 400);

        Assert.Equal(336, constrained.Width);
        Assert.Equal(376, constrained.Height);
        Assert.Equal(12, constrained.Left);
        Assert.Equal(12, constrained.Top);
        Assert.True(constrained.Left + constrained.Width <= 360);
        Assert.True(constrained.Top + constrained.Height <= 400);

        var ultraTiny = MentionHistoryPositionCalculator.CalculateBounds(
            workAreaLeft: 0,
            workAreaTop: 0,
            workAreaWidth: 20,
            workAreaHeight: 18);

        Assert.Equal(20, ultraTiny.Width);
        Assert.Equal(18, ultraTiny.Height);
        Assert.Equal(0, ultraTiny.Left);
        Assert.Equal(0, ultraTiny.Top);
    }

    [Fact]
    public void PositionCalculator_NonZeroWorkAreaOrigin_RespectsMultiMonitorAndTopLeftTaskbarOffsets()
    {
        var bounds = MentionHistoryPositionCalculator.CalculateBounds(
            workAreaLeft: 1920,
            workAreaTop: 48,
            workAreaWidth: 1280,
            workAreaHeight: 720);

        Assert.Equal(400, bounds.Width);
        Assert.Equal(520, bounds.Height);
        Assert.Equal(1920 + 1280 - 12 - 400, bounds.Left);
        Assert.Equal(48 + 720 - 12 - 520, bounds.Top);
        Assert.True(bounds.Left >= 1920);
        Assert.True(bounds.Top >= 48);

        var constrainedOffset = MentionHistoryPositionCalculator.CalculateBounds(
            workAreaLeft: 80,
            workAreaTop: 40,
            workAreaWidth: 300,
            workAreaHeight: 420);

        Assert.Equal(276, constrainedOffset.Width);
        Assert.Equal(396, constrainedOffset.Height);
        Assert.Equal(92, constrainedOffset.Left);
        Assert.Equal(52, constrainedOffset.Top);
        Assert.True(constrainedOffset.Left >= 80);
        Assert.True(constrainedOffset.Top >= 40);
        Assert.True(constrainedOffset.Left + constrainedOffset.Width <= 80 + 300);
        Assert.True(constrainedOffset.Top + constrainedOffset.Height <= 40 + 420);
    }

    [Fact]
    public void ViewModel_EmptyStates_AdaptBetweenAllAndUnreadFilters()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        using var viewModel = new MentionHistoryViewModel(service);

        Assert.Equal(MentionHistoryFilter.All, viewModel.SelectedFilter);
        Assert.True(viewModel.IsAllFilterSelected);
        Assert.False(viewModel.IsUnreadFilterSelected);
        Assert.True(viewModel.IsEmpty);
        Assert.False(viewModel.HasUnread);
        Assert.Equal(0, viewModel.UnreadCount);
        Assert.Equal("No mentions yet", viewModel.EmptyStateTitle);
        Assert.Equal("Work item and pull request mentions will appear here.", viewModel.EmptyStateMessage);

        viewModel.SetFilter(MentionHistoryFilter.Unread);

        Assert.Equal(MentionHistoryFilter.Unread, viewModel.SelectedFilter);
        Assert.False(viewModel.IsAllFilterSelected);
        Assert.True(viewModel.IsUnreadFilterSelected);
        Assert.True(viewModel.IsEmpty);
        Assert.Equal("All caught up!", viewModel.EmptyStateTitle);
        Assert.Equal("No unread mentions.", viewModel.EmptyStateMessage);
    }

    [Fact]
    public void ViewModel_FilteringLiveUpdatesOpenAndToggleRead_BehaveCorrectly()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out var launcher);
        using var viewModel = new MentionHistoryViewModel(service);

        var raisedProperties = new List<string?>();
        viewModel.PropertyChanged += (_, e) => raisedProperties.Add(e.PropertyName);

        var m1 = CreateNotification("wi:1:comment:1", 1, timeProvider.GetUtcNow().AddMinutes(-5), NotificationSourceKind.WorkItem);
        var m2 = CreateNotification("pr:r1:2:thread:1:comment:1", 2, timeProvider.GetUtcNow().AddMinutes(-1), NotificationSourceKind.PullRequest);
        service.AddMentions([m1, m2]);

        Assert.False(viewModel.IsEmpty);
        Assert.True(viewModel.HasUnread);
        Assert.Equal(2, viewModel.UnreadCount);
        Assert.Equal(2, viewModel.TotalCount);
        Assert.Equal(["pr:r1:2:thread:1:comment:1", "wi:1:comment:1"], viewModel.FilteredMentions.Select(m => m.Id).ToArray());

        // OpenMention marks read immediately while keeping item in All filter
        viewModel.OpenMention("pr:r1:2:thread:1:comment:1");

        Assert.Single(launcher.OpenedUrls);
        Assert.Equal(1, viewModel.UnreadCount);
        Assert.Equal(2, viewModel.FilteredMentions.Count);
        Assert.False(viewModel.FilteredMentions[0].IsUnread);
        Assert.True(viewModel.FilteredMentions[0].IsOpened);

        // Switching to Unread shows only unread items
        viewModel.SetFilter(MentionHistoryFilter.Unread);
        Assert.Single(viewModel.FilteredMentions);
        Assert.Equal("wi:1:comment:1", viewModel.FilteredMentions[0].Id);

        // ToggleRead on unread item marks read and removes from Unread filter
        viewModel.ToggleRead("wi:1:comment:1");
        Assert.Empty(viewModel.FilteredMentions);
        Assert.True(viewModel.IsEmpty);
        Assert.Equal(0, viewModel.UnreadCount);
        Assert.False(viewModel.HasUnread);

        // ToggleRead on read item marks unread and restores it into Unread filter
        viewModel.ToggleRead("pr:r1:2:thread:1:comment:1");
        var restored = Assert.Single(viewModel.FilteredMentions);
        Assert.Equal("pr:r1:2:thread:1:comment:1", restored.Id);
        Assert.True(restored.IsUnread);
        Assert.Equal(1, viewModel.UnreadCount);
        Assert.False(viewModel.IsEmpty);

        // Opening the restored item in Unread filter removes it immediately
        viewModel.OpenMention("pr:r1:2:thread:1:comment:1");
        Assert.Empty(viewModel.FilteredMentions);
        Assert.True(viewModel.IsEmpty);
        Assert.Equal(0, viewModel.UnreadCount);

        // Live arrival of a new mention while on Unread filter adds it immediately
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var m3 = CreateNotification("pr:r1:3:reviewer:guid", 3, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequestReviewer);
        service.AddMentions([m3]);

        var liveAdded = Assert.Single(viewModel.FilteredMentions);
        Assert.Equal("pr:r1:3:reviewer:guid", liveAdded.Id);
        Assert.Equal(1, viewModel.UnreadCount);
        Assert.False(viewModel.IsEmpty);
        Assert.Contains(nameof(MentionHistoryViewModel.UnreadCount), raisedProperties);
        Assert.Contains(nameof(MentionHistoryViewModel.IsEmpty), raisedProperties);
    }

    [Fact]
    public void ViewModel_MarkAllRead_ClearsUnreadAndUpdatesEmptyStateInUnreadFilter()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        service.AddMentions([
            CreateNotification("wi:10:comment:1", 10, timeProvider.GetUtcNow().AddMinutes(-3)),
            CreateNotification("wi:11:comment:2", 11, timeProvider.GetUtcNow().AddMinutes(-1))
        ]);

        using var viewModel = new MentionHistoryViewModel(service);
        viewModel.SetFilter(MentionHistoryFilter.Unread);

        Assert.Equal(2, viewModel.FilteredMentions.Count);
        Assert.True(viewModel.HasUnread);

        viewModel.MarkAllRead();

        Assert.Equal(0, viewModel.UnreadCount);
        Assert.False(viewModel.HasUnread);
        Assert.Empty(viewModel.FilteredMentions);
        Assert.True(viewModel.IsEmpty);
        Assert.Equal("All caught up!", viewModel.EmptyStateTitle);
        Assert.Equal("No unread mentions.", viewModel.EmptyStateMessage);
    }

    [Fact]
    public void ViewModel_Dispose_UnsubscribesFromNotificationService()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var viewModel = new MentionHistoryViewModel(service);

        viewModel.Dispose();
        viewModel.Dispose();

        service.AddMentions([
            CreateNotification("wi:99:comment:1", 99, timeProvider.GetUtcNow())
        ]);

        Assert.Empty(viewModel.FilteredMentions);
    }

    [Theory]
    [InlineData(null, "@user please review", false)]
    [InlineData("", "@user please review", false)]
    [InlineData("   \t  ", "@user please review", false)]
    [InlineData("  \n  ", "@user please review", false)]
    [InlineData("@user please review", "@user please review", false)]
    [InlineData("  @user please review  ", "@user please review", false)]
    [InlineData("@user please review...", "@user please review", true)]
    [InlineData("Full message that is much longer than the snippet", "Full message...", true)]
    [InlineData("Line 1\nLine 2", "Line 1\nLine 2", true)]
    [InlineData("Line 1\rLine 2", "Line 1\rLine 2", true)]
    [InlineData("Short", "", true)]
    public void NotificationViewModel_HasPeekableMessage_EvaluatesExpectedConditions(
        string? fullMessage,
        string snippet,
        bool expected)
    {
        var vm = CreateNotificationViewModel(snippet, fullMessage);

        Assert.Equal(expected, vm.HasPeekableMessage);
    }

    [Fact]
    public void NotificationViewModel_TogglePeekAndCommand_RespectHasPeekableMessageAndRaisePropertyChanged()
    {
        var nonPeekable = CreateNotificationViewModel("Same text", "Same text");
        var nonPeekableProperties = new List<string?>();
        nonPeekable.PropertyChanged += (_, e) => nonPeekableProperties.Add(e.PropertyName);

        Assert.False(nonPeekable.HasPeekableMessage);
        Assert.False(nonPeekable.IsPeekExpanded);
        Assert.False(nonPeekable.TogglePeekCommand.CanExecute(null));

        nonPeekable.IsPeekExpanded = true;
        nonPeekable.TogglePeek();
        nonPeekable.TogglePeekCommand.Execute(null);

        Assert.False(nonPeekable.IsPeekExpanded);
        Assert.Empty(nonPeekableProperties);

        var peekable = CreateNotificationViewModel("Truncated...", "Truncated full comment with details");
        var peekableProperties = new List<string?>();
        peekable.PropertyChanged += (_, e) => peekableProperties.Add(e.PropertyName);

        Assert.True(peekable.HasPeekableMessage);
        Assert.False(peekable.IsPeekExpanded);
        Assert.True(peekable.TogglePeekCommand.CanExecute(null));

        peekable.TogglePeek();
        Assert.True(peekable.IsPeekExpanded);

        peekable.TogglePeekCommand.Execute(null);
        Assert.False(peekable.IsPeekExpanded);

        peekable.TogglePeekCommand.Execute(null);
        Assert.True(peekable.IsPeekExpanded);

        peekable.CollapsePeek();
        Assert.False(peekable.IsPeekExpanded);

        // Repeated CollapsePeek should not raise redundant notifications
        peekable.CollapsePeek();

        Assert.Equal(
            [
                nameof(MentionNotificationViewModel.IsPeekExpanded),
                nameof(MentionNotificationViewModel.IsPeekExpanded),
                nameof(MentionNotificationViewModel.IsPeekExpanded),
                nameof(MentionNotificationViewModel.IsPeekExpanded)
            ],
            peekableProperties);
    }

    [Fact]
    public void ViewModel_TogglePeekAndCommand_SupportsIdAndViewModelAndGuardsDisposed()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);

        var peekable = CreateNotification(
            "wi:201:comment:1",
            201,
            timeProvider.GetUtcNow(),
            snippet: "Short...",
            fullMessage: "Short... and the rest of the comment");
        var nonPeekable = CreateNotification(
            "wi:202:comment:1",
            202,
            timeProvider.GetUtcNow().AddMinutes(-1),
            snippet: "Exact match",
            fullMessage: "Exact match");
        service.AddMentions([peekable, nonPeekable]);

        using var viewModel = new MentionHistoryViewModel(service);
        var peekableVm = service.FindById(peekable.Id)!;
        var nonPeekableVm = service.FindById(nonPeekable.Id)!;

        Assert.True(viewModel.TogglePeekCommand.CanExecute(peekable.Id));
        Assert.True(viewModel.TogglePeekCommand.CanExecute(peekableVm));
        Assert.False(viewModel.TogglePeekCommand.CanExecute(nonPeekable.Id));
        Assert.False(viewModel.TogglePeekCommand.CanExecute(nonPeekableVm));
        Assert.False(viewModel.TogglePeekCommand.CanExecute("missing-id"));
        Assert.False(viewModel.TogglePeekCommand.CanExecute(null));

        // Toggle via mentionId method
        viewModel.TogglePeek(peekable.Id);
        Assert.True(peekableVm.IsPeekExpanded);

        // Toggle via mentionId command parameter
        viewModel.TogglePeekCommand.Execute(peekable.Id);
        Assert.False(peekableVm.IsPeekExpanded);

        // Toggle via MentionNotificationViewModel command parameter
        viewModel.TogglePeekCommand.Execute(peekableVm);
        Assert.True(peekableVm.IsPeekExpanded);

        // Non-peekable and missing IDs are safe no-ops
        viewModel.TogglePeek(nonPeekable.Id);
        viewModel.TogglePeek("missing-id");
        viewModel.TogglePeek(string.Empty);
        viewModel.TogglePeekCommand.Execute(nonPeekableVm);
        Assert.False(nonPeekableVm.IsPeekExpanded);

        // Disposed view-model ignores subsequent calls
        viewModel.Dispose();
        Assert.False(viewModel.TogglePeekCommand.CanExecute(peekable.Id));
        viewModel.TogglePeek(peekable.Id);
        viewModel.TogglePeekCommand.Execute(peekableVm);
        Assert.True(peekableVm.IsPeekExpanded);
    }

    [Fact]
    public void ViewModel_FilterSwitch_CollapsesHiddenExpandedPeeksAndPreservesVisibleOnes()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);

        var readMention = CreateNotification(
            "wi:301:comment:1",
            301,
            timeProvider.GetUtcNow().AddMinutes(-2),
            snippet: "Read snippet...",
            fullMessage: "Read snippet with full details");
        var unreadMention = CreateNotification(
            "wi:302:comment:1",
            302,
            timeProvider.GetUtcNow().AddMinutes(-1),
            snippet: "Unread snippet...",
            fullMessage: "Unread snippet\nSecond line");
        service.AddMentions([readMention, unreadMention]);
        service.MarkRead(readMention.Id);

        using var viewModel = new MentionHistoryViewModel(service);
        var readVm = service.FindById(readMention.Id)!;
        var unreadVm = service.FindById(unreadMention.Id)!;

        // Expand both in All filter
        viewModel.TogglePeek(readMention.Id);
        viewModel.TogglePeek(unreadMention.Id);
        Assert.True(readVm.IsPeekExpanded);
        Assert.True(unreadVm.IsPeekExpanded);

        // Switching All -> Unread hides the read mention and collapses its peek, while keeping unread expanded
        viewModel.SetFilter(MentionHistoryFilter.Unread);
        Assert.Single(viewModel.FilteredMentions);
        Assert.False(readVm.IsPeekExpanded);
        Assert.True(unreadVm.IsPeekExpanded);

        // Marking the expanded unread item read while on Unread filter also collapses its peek as it leaves
        viewModel.ToggleRead(unreadMention.Id);
        Assert.Empty(viewModel.FilteredMentions);
        Assert.False(unreadVm.IsPeekExpanded);

        // Switching Unread -> All restores both items collapsed and allows toggling cleanly
        viewModel.SetFilter(MentionHistoryFilter.All);
        Assert.Equal(2, viewModel.FilteredMentions.Count);
        Assert.False(readVm.IsPeekExpanded);
        Assert.False(unreadVm.IsPeekExpanded);

        viewModel.TogglePeek(readMention.Id);
        viewModel.TogglePeekCommand.Execute(unreadVm);
        Assert.True(readVm.IsPeekExpanded);
        Assert.True(unreadVm.IsPeekExpanded);
    }

    [Fact]
    public void PopoverService_ShowHideToggle_ManagesSingleWindowAndBounds()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var notificationService = CreateNotificationService(timeProvider, out _);
        var dispatcher = new InlineUiThreadDispatcher();
        var handles = new List<FakeMentionHistoryWindowHandle>();

        using var service = new MentionHistoryPopoverService(
            notificationService,
            dispatcher,
            timeProvider,
            vm =>
            {
                var handle = new FakeMentionHistoryWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new PopoverBounds(0, 0, 1920, 1040),
            NullLogger<MentionHistoryPopoverService>.Instance);

        Assert.False(service.IsOpen);

        // Show creates window, calculates bounds, activates
        service.Show();
        Assert.True(service.IsOpen);
        Assert.Single(handles);
        Assert.Equal(new PopoverBounds(1508, 508, 400, 520), handles[0].LastBounds);
        Assert.Equal(1, handles[0].ShowAndActivateCount);

        // Show while already open re-activates without creating another window
        service.Show();
        Assert.True(service.IsOpen);
        Assert.Single(handles);
        Assert.Equal(2, handles[0].ShowAndActivateCount);

        // Hide closes open window
        service.Hide();
        Assert.False(service.IsOpen);
        Assert.Equal(1, handles[0].CloseCount);

        // Hide when already closed is a safe no-op
        service.Hide();
        Assert.False(service.IsOpen);

        // Toggle immediately after explicit Hide opens cleanly
        service.Toggle();
        Assert.True(service.IsOpen);
        Assert.Equal(2, handles.Count);

        // Toggle while open closes cleanly
        service.Toggle();
        Assert.False(service.IsOpen);
        Assert.Equal(1, handles[1].CloseCount);
    }

    [Fact]
    public void PopoverService_BlurCloseDebounce_PreventsImmediateReopenAndAllowsAfterExpiry()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var notificationService = CreateNotificationService(timeProvider, out _);
        var dispatcher = new InlineUiThreadDispatcher();
        var handles = new List<FakeMentionHistoryWindowHandle>();

        using var service = new MentionHistoryPopoverService(
            notificationService,
            dispatcher,
            timeProvider,
            vm =>
            {
                var handle = new FakeMentionHistoryWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new PopoverBounds(0, 0, 1920, 1040),
            NullLogger<MentionHistoryPopoverService>.Instance);

        service.Show();
        Assert.True(service.IsOpen);
        Assert.Single(handles);

        // User clicks tray icon while open -> Deactivated blur closes window before tray click fires
        handles[0].SimulateClosed();
        Assert.False(service.IsOpen);

        // Tray click arrives 100ms later (< 250ms debounce) -> should stay closed
        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        service.Toggle();
        Assert.False(service.IsOpen);
        Assert.Single(handles);

        // Still within debounce at 249ms -> still stays closed
        timeProvider.Advance(TimeSpan.FromMilliseconds(149));
        service.Toggle();
        Assert.False(service.IsOpen);
        Assert.Single(handles);

        // Advance past 250ms total -> Toggle opens new popover cleanly
        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        service.Toggle();
        Assert.True(service.IsOpen);
        Assert.Equal(2, handles.Count);
        Assert.Equal(1, handles[1].ShowAndActivateCount);
    }

    [Fact]
    public void PopoverService_Dispose_ClosesOpenWindowAndIgnoresSubsequentCalls()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        using var notificationService = CreateNotificationService(timeProvider, out _);
        var dispatcher = new InlineUiThreadDispatcher();
        var handles = new List<FakeMentionHistoryWindowHandle>();

        var service = new MentionHistoryPopoverService(
            notificationService,
            dispatcher,
            timeProvider,
            vm =>
            {
                var handle = new FakeMentionHistoryWindowHandle(vm);
                handles.Add(handle);
                return handle;
            },
            () => new PopoverBounds(0, 0, 1920, 1040),
            NullLogger<MentionHistoryPopoverService>.Instance);

        service.Show();
        Assert.True(service.IsOpen);

        service.Dispose();
        service.Dispose();

        Assert.False(service.IsOpen);
        Assert.Equal(1, handles[0].CloseCount);

        service.Show();
        service.Toggle();
        service.Hide();
        Assert.False(service.IsOpen);
        Assert.Single(handles);
    }

    [Fact]
    public void MentionHistoryWindow_WithNotifications_RendersItemTemplateWithoutMissingResources()
    {
        RunOnStaThread(() =>
        {
            var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
            using var service = CreateNotificationService(timeProvider, out _);
            service.AddMentions([CreateNotification(
                id: "wi:123:comment:1",
                itemId: 123,
                mentionedAtUtc: timeProvider.GetUtcNow(),
                snippet: "@user please review",
                fullMessage: "@user please review this **important** change")]);

            using var viewModel = new MentionHistoryViewModel(service);
            var window = new MentionHistoryWindow(viewModel)
            {
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };

            try
            {
                window.Show();
                window.UpdateLayout();
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private NotificationService CreateNotificationService(
        TimeProvider timeProvider,
        out FakeBrowserLauncher browserLauncher)
    {
        Directory.CreateDirectory(_tempDir);
        browserLauncher = new FakeBrowserLauncher();
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        return new NotificationService(
            store,
            browserLauncher,
            timeProvider,
            new InlineUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);
    }

    private static MentionNotification CreateNotification(
        string id,
        int itemId,
        DateTimeOffset mentionedAtUtc,
        NotificationSourceKind kind = NotificationSourceKind.WorkItem,
        string snippet = "@user please review",
        string? fullMessage = null) => new()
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
            Snippet = snippet,
            FullMessage = fullMessage,
            DeepLinkUrl = $"https://dev.azure.com/contoso/Contoso/_workitems/edit/{itemId}",
            MentionedAtUtc = mentionedAtUtc
        };

    private static MentionNotificationViewModel CreateNotificationViewModel(string snippet, string? fullMessage) =>
        MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = "wi:999:comment:1",
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 999,
            SourceLabel = "Bug",
            Title = "Test Work Item",
            Project = "Contoso",
            AuthorDisplayName = "Ada Lovelace",
            Snippet = snippet,
            FullMessage = fullMessage,
            DeepLinkUrl = "https://dev.azure.com/contoso/Contoso/_workitems/edit/999",
            MentionedAtUtc = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
            ReceivedAtUtc = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero)
        });

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeMentionHistoryWindowHandle(MentionHistoryViewModel viewModel) : IMentionHistoryWindowHandle
    {
        public MentionHistoryViewModel ViewModel { get; } = viewModel;

        public PopoverBounds? LastBounds { get; private set; }

        public int ShowAndActivateCount { get; private set; }

        public int CloseCount { get; private set; }

        public event EventHandler? Closed;

        public void SetBounds(PopoverBounds bounds) => LastBounds = bounds;

        public void ShowAndActivate() => ShowAndActivateCount++;

        public void Close()
        {
            CloseCount++;
            SimulateClosed();
        }

        public void SimulateClosed() => Closed?.Invoke(this, EventArgs.Empty);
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
        private DateTimeOffset _utcNow = initialUtcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
