using Addor.Core.Notifications;
using Xunit;

namespace Addor.Core.Tests;

public sealed class AlertBannerGroupingTests
{
    [Fact]
    public void GroupKey_PullRequestSourceKindsWithSameProjectAndId_ResolveToSameKey()
    {
        var baseTime = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

        var prMention = CreateViewModel("pr:1", NotificationSourceKind.PullRequest, "ProjA", 42, baseTime);
        var prReviewer = CreateViewModel("pr:rev:1", NotificationSourceKind.PullRequestReviewer, "  proja ", 42, baseTime.AddMinutes(1));
        var ownedComment = CreateViewModel("pr:owned:1", NotificationSourceKind.OwnedPullRequestComment, "PROJA", 42, baseTime.AddMinutes(2));

        var key1 = AlertBannerGroupKey.From(prMention);
        var key2 = AlertBannerGroupKey.From(prReviewer);
        var key3 = AlertBannerGroupKey.From(ownedComment);

        Assert.True(key1.IsPullRequestGroup);
        Assert.Equal("ProjA", key1.Project);
        Assert.Equal(42, key1.PullRequestId);
        Assert.Equal(key1, key2);
        Assert.Equal(key2, key3);
        Assert.Equal(key1.GetHashCode(), key2.GetHashCode());
        Assert.Equal(key2.GetHashCode(), key3.GetHashCode());
    }

    [Fact]
    public void GroupKey_FromMentionNotification_MatchesViewModelKey()
    {
        var notification = new MentionNotification
        {
            Id = "pr:10:comment:5",
            SourceKind = NotificationSourceKind.OwnedPullRequestComment,
            ItemId = 10,
            SourceLabel = "PR Comment",
            Title = "Fix bug",
            Project = "Core",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var vm = CreateViewModel("pr:10:comment:5", NotificationSourceKind.OwnedPullRequestComment, "Core", 10, DateTimeOffset.UtcNow);

        Assert.Equal(AlertBannerGroupKey.From(vm), AlertBannerGroupKey.From(notification));
    }

    [Fact]
    public void GroupKey_EmptyOrWhitespaceProject_GroupsTogetherForSamePrId_AndDiffersAcrossProjectsOrIds()
    {
        var now = DateTimeOffset.UtcNow;

        var emptyProject1 = CreateViewModel("pr:1", NotificationSourceKind.PullRequest, "", 99, now);
        var whitespaceProject2 = CreateViewModel("pr:2", NotificationSourceKind.OwnedPullRequestComment, "   ", 99, now);
        var otherProject = CreateViewModel("pr:3", NotificationSourceKind.PullRequest, "OtherProj", 99, now);
        var otherPrId = CreateViewModel("pr:4", NotificationSourceKind.PullRequest, "", 100, now);

        Assert.Equal(AlertBannerGroupKey.From(emptyProject1), AlertBannerGroupKey.From(whitespaceProject2));
        Assert.NotEqual(AlertBannerGroupKey.From(emptyProject1), AlertBannerGroupKey.From(otherProject));
        Assert.NotEqual(AlertBannerGroupKey.From(emptyProject1), AlertBannerGroupKey.From(otherPrId));
    }

    [Fact]
    public void GroupKey_WorkItemAndWorkItemAssignmentWithSameProjectAndId_ResolveToSameKeyAndStayDistinctFromPr()
    {
        var now = DateTimeOffset.UtcNow;

        var workItem1 = CreateViewModel("wi:1", NotificationSourceKind.WorkItem, "ProjA", 42, now);
        var workItem2 = CreateViewModel("wi:2", NotificationSourceKind.WorkItem, "  proja ", 42, now);
        var assignment = CreateViewModel("wia:1", NotificationSourceKind.WorkItemAssignment, "PROJA", 42, now);
        var pr = CreateViewModel("pr:1", NotificationSourceKind.PullRequest, "ProjA", 42, now);
        var invalidWorkItemId = CreateViewModel("wi:zero", NotificationSourceKind.WorkItem, "ProjA", 0, now);
        var invalidPrId = CreateViewModel("pr:zero", NotificationSourceKind.PullRequest, "ProjA", 0, now);

        var wiKey1 = AlertBannerGroupKey.From(workItem1);
        var wiKey2 = AlertBannerGroupKey.From(workItem2);
        var assignKey = AlertBannerGroupKey.From(assignment);
        var prKey = AlertBannerGroupKey.From(pr);
        var invalidWiKey = AlertBannerGroupKey.From(invalidWorkItemId);
        var invalidPrKey = AlertBannerGroupKey.From(invalidPrId);

        Assert.True(wiKey1.IsWorkItemGroup);
        Assert.True(wiKey1.IsGrouped);
        Assert.False(wiKey1.IsPullRequestGroup);
        Assert.Equal(wiKey1, wiKey2);
        Assert.Equal(wiKey2, assignKey);
        Assert.Equal(wiKey1.GetHashCode(), wiKey2.GetHashCode());
        Assert.Equal(wiKey2.GetHashCode(), assignKey.GetHashCode());

        Assert.True(prKey.IsPullRequestGroup);
        Assert.NotEqual(wiKey1, prKey);
        Assert.False(invalidWiKey.IsGrouped);
        Assert.False(invalidPrKey.IsGrouped);
        Assert.NotEqual(invalidWiKey, invalidPrKey);
    }

    [Fact]
    public void GroupBatch_PreservesFirstSeenOrderDeduplicatesIdsAndGroupsPrAndWorkItemsSeparately()
    {
        var now = DateTimeOffset.UtcNow;

        var wi1 = CreateViewModel("wi:1", NotificationSourceKind.WorkItem, "Proj", 10, now);
        var pr10A = CreateViewModel("pr:10:c1", NotificationSourceKind.PullRequest, "Proj", 10, now.AddSeconds(1));
        var pr20A = CreateViewModel("pr:20:c1", NotificationSourceKind.PullRequestReviewer, "Proj", 20, now.AddSeconds(2));
        var pr10B = CreateViewModel("pr:10:c2", NotificationSourceKind.OwnedPullRequestComment, "proj", 10, now.AddSeconds(3));
        var pr10ADup = CreateViewModel("PR:10:C1", NotificationSourceKind.PullRequest, "Proj", 10, now.AddSeconds(4));
        var wiAssign = CreateViewModel("wia:10", NotificationSourceKind.WorkItemAssignment, "Proj", 10, now.AddSeconds(5));
        var blankId = CreateViewModel("   ", NotificationSourceKind.PullRequest, "Proj", 10, now.AddSeconds(6));

        var groups = AlertBannerGrouper.GroupBatch([wi1, null!, pr10A, pr20A, pr10B, pr10ADup, wiAssign, blankId]);

        Assert.Equal(3, groups.Count);

        Assert.Equal(AlertBannerGroupKey.From(wi1), groups[0].Key);
        Assert.Equal(["wi:1", "wia:10"], groups[0].Mentions.Select(m => m.Id));

        Assert.Equal(AlertBannerGroupKey.From(pr10A), groups[1].Key);
        Assert.Equal(["pr:10:c1", "pr:10:c2"], groups[1].Mentions.Select(m => m.Id));

        Assert.Equal(AlertBannerGroupKey.From(pr20A), groups[2].Key);
        Assert.Equal(["pr:20:c1"], groups[2].Mentions.Select(m => m.Id));
    }

    [Fact]
    public void GroupBatch_NullInput_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => AlertBannerGrouper.GroupBatch(null!));
    }

    [Fact]
    public void GroupBatch_EmptyOrAllInvalid_ReturnsEmpty()
    {
        Assert.Empty(AlertBannerGrouper.GroupBatch([]));
        Assert.Empty(AlertBannerGrouper.GroupBatch([null!]));
    }

    private static MentionNotificationViewModel CreateViewModel(
        string id,
        NotificationSourceKind sourceKind,
        string project,
        int itemId,
        DateTimeOffset mentionedAtUtc) =>
        MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = id,
            SourceKind = sourceKind,
            ItemId = itemId,
            SourceLabel = sourceKind.ToString(),
            Title = $"Item {itemId}",
            Project = project,
            AuthorDisplayName = "Alice",
            Snippet = "Snippet",
            DeepLinkUrl = $"https://dev.azure.com/org/{project}/_git/repo/pullrequest/{itemId}",
            MentionedAtUtc = mentionedAtUtc,
            ReceivedAtUtc = mentionedAtUtc
        });
}
