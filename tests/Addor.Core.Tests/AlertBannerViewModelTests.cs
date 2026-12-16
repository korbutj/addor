using Addor.Core.Notifications;
using Xunit;

namespace Addor.Core.Tests;

public sealed class AlertBannerViewModelTests
{
    [Fact]
    public void SingleMentionConstructor_PreservesBackwardCompatibleDefaults()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var mention = CreateViewModel(
            "pr:1:c1",
            NotificationSourceKind.PullRequest,
            "Alice",
            "Short snippet",
            "Line 1\nLine 2",
            now.AddMinutes(-5));

        var vm = new AlertBannerViewModel(mention, now);

        Assert.False(vm.IsGrouped);
        Assert.Equal(1, vm.TotalCommentCount);
        Assert.Equal(0, vm.SelectedCommentIndex);
        Assert.Equal("1 / 1", vm.PositionLabel);
        Assert.False(vm.CanGoPrevious);
        Assert.False(vm.CanGoNext);
        Assert.Equal("pr:1:c1", vm.Id);
        Assert.Equal("Alice", vm.AuthorDisplayName);
        Assert.Equal("Short snippet", vm.PreviewText);
        Assert.Equal("Line 1\nLine 2", vm.FullMessage);
        Assert.True(vm.HasPeekableMessage);
        Assert.Equal("5m ago", vm.RelativeTimestamp);
        Assert.True(vm.ContainsMention("PR:1:C1"));
        Assert.False(vm.ContainsMention("missing"));
    }

    [Fact]
    public void MultiMentionConstructor_InvalidOrEmpty_ThrowsArgumentException()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.Throws<ArgumentNullException>(() => new AlertBannerViewModel((IEnumerable<MentionNotificationViewModel>)null!, now));
        Assert.Throws<ArgumentException>(() => new AlertBannerViewModel([], now));
        Assert.Throws<ArgumentException>(() => new AlertBannerViewModel([null!], now));
    }

    [Fact]
    public void Navigation_NextPreviousAndSelectComment_UpdatesCommentPropertiesAndRaisesPropertyChanged()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var c1 = CreateViewModel(
            "pr:1:c1",
            NotificationSourceKind.PullRequest,
            "Alice",
            "First snippet",
            "First full\nmessage",
            now.AddMinutes(-10));
        var c2 = CreateViewModel(
            "pr:1:c2",
            NotificationSourceKind.OwnedPullRequestComment,
            "Bob",
            "Second snippet",
            null,
            now.AddMinutes(-2));
        var c3 = CreateViewModel(
            "pr:1:rev",
            NotificationSourceKind.PullRequestReviewer,
            "Carol",
            "Assigned as required reviewer",
            null,
            now.AddHours(-1));

        var vm = new AlertBannerViewModel([c1, c2, c3], now);
        var changedProps = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changedProps.Add(e.PropertyName);
            }
        };

        Assert.True(vm.IsGrouped);
        Assert.Equal(3, vm.TotalCommentCount);
        Assert.Equal("1 / 3", vm.PositionLabel);
        Assert.False(vm.CanGoPrevious);
        Assert.True(vm.CanGoNext);

        // Boundary no-op at index 0
        vm.PreviousComment();
        Assert.Equal(0, vm.SelectedCommentIndex);
        Assert.Empty(changedProps);

        vm.NextComment();
        Assert.Equal(1, vm.SelectedCommentIndex);
        Assert.Equal("2 / 3", vm.PositionLabel);
        Assert.True(vm.CanGoPrevious);
        Assert.True(vm.CanGoNext);
        Assert.Equal("pr:1:c2", vm.Id);
        Assert.Equal("Bob", vm.AuthorDisplayName);
        Assert.Equal("Second snippet", vm.PreviewText);
        Assert.Equal(string.Empty, vm.FullMessage);
        Assert.False(vm.HasPeekableMessage);
        Assert.Equal("2m ago", vm.RelativeTimestamp);
        Assert.Equal("PR Comment", vm.SourceBadgeText);
        Assert.Contains(nameof(AlertBannerViewModel.AuthorDisplayName), changedProps);
        Assert.Contains(nameof(AlertBannerViewModel.PreviewText), changedProps);
        Assert.Contains(nameof(AlertBannerViewModel.PositionLabel), changedProps);

        vm.SelectComment(2);
        Assert.Equal(2, vm.SelectedCommentIndex);
        Assert.Equal("3 / 3", vm.PositionLabel);
        Assert.True(vm.CanGoPrevious);
        Assert.False(vm.CanGoNext);
        Assert.Equal("Carol", vm.AuthorDisplayName);
        Assert.Equal("PR Review", vm.SourceBadgeText);
        Assert.Equal("1h ago", vm.RelativeTimestamp);

        // Boundary no-op at last index
        changedProps.Clear();
        vm.NextComment();
        Assert.Equal(2, vm.SelectedCommentIndex);
        Assert.Empty(changedProps);

        vm.PreviousComment();
        Assert.Equal(1, vm.SelectedCommentIndex);
        Assert.Equal("2 / 3", vm.PositionLabel);

        Assert.Throws<ArgumentOutOfRangeException>(() => vm.SelectComment(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.SelectComment(3));
    }

    [Fact]
    public void PeekState_StaysExpandedAcrossPeekableCommentsAndCollapsesOnNonPeekableComment()
    {
        var now = DateTimeOffset.UtcNow;
        var peekable1 = CreateViewModel("pr:1:c1", NotificationSourceKind.PullRequest, "Alice", "Preview 1", "Full\nOne", now);
        var peekable2 = CreateViewModel("pr:1:c2", NotificationSourceKind.PullRequest, "Bob", "Preview 2", "Full\nTwo", now);
        var nonPeekable = CreateViewModel("pr:1:c3", NotificationSourceKind.PullRequest, "Carol", "Just short", null, now);

        var vm = new AlertBannerViewModel([peekable1, peekable2, nonPeekable], now);

        vm.SetPeekExpanded(true);
        Assert.True(vm.IsPeekExpanded);

        vm.SelectComment(1);
        Assert.True(vm.IsPeekExpanded);
        Assert.Equal("Full\nTwo", vm.FullMessage);

        vm.SelectComment(2);
        Assert.False(vm.IsPeekExpanded);
        Assert.False(vm.HasPeekableMessage);
    }

    [Fact]
    public void MergeNotifications_DeduplicatesPreservesSelectionAndUpdatesCounts()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var c1 = CreateViewModel("pr:1:c1", NotificationSourceKind.PullRequest, "Alice", "One", null, now.AddMinutes(-5));
        var c2 = CreateViewModel("pr:1:c2", NotificationSourceKind.PullRequest, "Bob", "Two", null, now.AddMinutes(-2));
        var c2Dup = CreateViewModel("PR:1:C2", NotificationSourceKind.PullRequest, "Bob", "Two dup", null, now.AddMinutes(-2));
        var c3 = CreateViewModel("pr:1:c3", NotificationSourceKind.OwnedPullRequestComment, "Carol", "Three", null, now);

        var vm = new AlertBannerViewModel(c1, now);
        Assert.False(vm.IsGrouped);

        var added = vm.MergeNotifications([c1, c2, c2Dup, c3], now.AddMinutes(1));

        Assert.Equal(2, added);
        Assert.True(vm.IsGrouped);
        Assert.Equal(3, vm.TotalCommentCount);
        Assert.Equal(0, vm.SelectedCommentIndex);
        Assert.Equal("1 / 3", vm.PositionLabel);
        Assert.True(vm.CanGoNext);
        Assert.Equal("6m ago", vm.RelativeTimestamp);
    }

    [Fact]
    public void RemoveNotification_HandlesBeforeAtAfterSelectedAndLastItemCleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var c1 = CreateViewModel("pr:1:c1", NotificationSourceKind.PullRequest, "Alice", "One", null, now);
        var c2 = CreateViewModel("pr:1:c2", NotificationSourceKind.PullRequest, "Bob", "Two", "Two\nFull", now);
        var c3 = CreateViewModel("pr:1:c3", NotificationSourceKind.PullRequest, "Carol", "Three", null, now);
        var c4 = CreateViewModel("pr:1:c4", NotificationSourceKind.PullRequest, "Dave", "Four", null, now);

        var vm = new AlertBannerViewModel([c1, c2, c3, c4], now);
        vm.SelectComment(2); // Carol
        Assert.Equal("3 / 4", vm.PositionLabel);

        // Remove before selected (c1): selection shifts index to 1, still Carol
        Assert.True(vm.RemoveNotification("PR:1:C1"));
        Assert.Equal(3, vm.TotalCommentCount);
        Assert.Equal(1, vm.SelectedCommentIndex);
        Assert.Equal("Carol", vm.AuthorDisplayName);
        Assert.Equal("2 / 3", vm.PositionLabel);

        // Remove after selected (c4): selection stays at 1 (Carol)
        Assert.True(vm.RemoveNotification("pr:1:c4"));
        Assert.Equal(2, vm.TotalCommentCount);
        Assert.Equal(1, vm.SelectedCommentIndex);
        Assert.Equal("Carol", vm.AuthorDisplayName);
        Assert.Equal("2 / 2", vm.PositionLabel);

        // Remove selected (c3): clamps to index 0 (Bob)
        Assert.True(vm.RemoveNotification("pr:1:c3"));
        Assert.False(vm.IsGrouped);
        Assert.Equal(1, vm.TotalCommentCount);
        Assert.Equal(0, vm.SelectedCommentIndex);
        Assert.Equal("Bob", vm.AuthorDisplayName);
        Assert.Equal("1 / 1", vm.PositionLabel);
        Assert.True(vm.HasPeekableMessage);

        vm.SetPeekExpanded(true);
        Assert.True(vm.IsPeekExpanded);

        // Remove last remaining item (c2)
        Assert.True(vm.RemoveNotification("pr:1:c2"));
        Assert.Equal(0, vm.TotalCommentCount);
        Assert.Equal("0 / 0", vm.PositionLabel);
        Assert.False(vm.IsPeekExpanded);
        Assert.False(vm.RemoveNotification("nonexistent"));
        Assert.Equal("Bob", vm.AuthorDisplayName); // Fallback remains safe during teardown
    }

    [Fact]
    public void Actions_InvokeCallbacksWithCurrentlySelectedCommentId()
    {
        var now = DateTimeOffset.UtcNow;
        var c1 = CreateViewModel("pr:1:c1", NotificationSourceKind.PullRequest, "Alice", "One", null, now);
        var c2 = CreateViewModel("pr:1:c2", NotificationSourceKind.PullRequest, "Bob", "Two", null, now);

        string? openedId = null;
        string? dismissedId = null;
        string? snoozedId = null;
        string? retargetedId = null;

        var vm = new AlertBannerViewModel(
            [c1, c2],
            now,
            onOpen: id => openedId = id,
            onDismiss: id => dismissedId = id,
            onSnooze: (id, _) => snoozedId = id,
            onRetargetToClaude: id => retargetedId = id);

        vm.NextComment();
        vm.Open();
        vm.Dismiss();
        vm.Snooze5Minutes();
        vm.RetargetToClaude();

        Assert.Equal("pr:1:c2", openedId);
        Assert.Equal("pr:1:c2", dismissedId);
        Assert.Equal("pr:1:c2", snoozedId);
        Assert.Equal("pr:1:c2", retargetedId);
    }

    private static MentionNotificationViewModel CreateViewModel(
        string id,
        NotificationSourceKind sourceKind,
        string author,
        string snippet,
        string? fullMessage,
        DateTimeOffset mentionedAtUtc) =>
        MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = id,
            SourceKind = sourceKind,
            ItemId = 42,
            SourceLabel = "Pull Request",
            Title = "Fix auth flow",
            Project = "MyProject",
            AuthorDisplayName = author,
            Snippet = snippet,
            FullMessage = fullMessage,
            DeepLinkUrl = $"https://dev.azure.com/org/MyProject/_git/repo/pullrequest/42?comment={id}",
            MentionedAtUtc = mentionedAtUtc,
            ReceivedAtUtc = mentionedAtUtc
        });
}
