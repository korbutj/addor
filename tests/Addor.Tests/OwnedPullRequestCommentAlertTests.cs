using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Toolkit.Uwp.Notifications;
using Xunit;

namespace Addor.Tests;

public sealed class OwnedPullRequestCommentAlertTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid ThirdUserId = Guid.Parse("bbbbbbbb-cccc-dddd-eeee-ffffffffffff");
    private const string OrgUrl = "https://dev.azure.com/contoso";
    private const string DefaultRepoId = "repo-guid-1";
    private const string DefaultRepoName = "web-app";
    private const string DefaultProjectName = "Platform";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-owned-pr-comment-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region CreateAlertKey

    [Fact]
    public void CreateAlertKey_FormatsExpectedKeyAndTrimsRepositoryId()
    {
        var key = OwnedPullRequestCommentAlert.CreateAlertKey("  repo-123  ", 42, 7, 99);

        Assert.Equal("pr-owned-comment:repo-123:42:thread:7:comment:99", key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateAlertKey_WhenRepositoryIdInvalid_ThrowsArgumentException(string? repositoryId)
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            OwnedPullRequestCommentAlert.CreateAlertKey(repositoryId!, 1, 1, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void CreateAlertKey_WhenPullRequestIdNonPositive_ThrowsArgumentOutOfRangeException(int pullRequestId)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, pullRequestId, 1, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void CreateAlertKey_WhenThreadIdNonPositive_ThrowsArgumentOutOfRangeException(int threadId)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 1, threadId, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CreateAlertKey_WhenCommentIdNonPositive_ThrowsArgumentOutOfRangeException(int commentId)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 1, 1, commentId));
    }

    #endregion

    #region PullRequestOwnedCommentExtractor

    [Fact]
    public void IsOwnedPullRequest_WhenPullRequestIsNull_ThrowsArgumentNullException()
    {
        var extractor = new PullRequestOwnedCommentExtractor();

        Assert.Throws<ArgumentNullException>(() => extractor.IsOwnedPullRequest(null!, CurrentUserId));
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555", true)]
    [InlineData("11111111-2222-3333-4444-555555555555 ", true)]
    [InlineData("11111111222233334444555555555555", true)]
    [InlineData("{11111111-2222-3333-4444-555555555555}", true)]
    [InlineData("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("not-a-guid", false)]
    public void IsOwnedPullRequest_MatchesCreatedByIdCaseInsensitivelyAndHandlesInvalidValues(
        string? createdById,
        bool expected)
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var pr = CreatePullRequest(10, createdById: createdById);

        Assert.Equal(expected, extractor.IsOwnedPullRequest(pr, CurrentUserId));
    }

    [Fact]
    public void IsOwnedPullRequest_UpperCaseBracedGuidMatches_AndEmptyCurrentUserReturnsFalse()
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var hexUserId = Guid.Parse("a1b2c3d4-e5f6-4789-abcd-ef0123456789");
        var upperBracedPr = CreatePullRequest(
            10,
            createdById: $"{{{hexUserId.ToString("D").ToUpperInvariant()}}}");

        Assert.True(extractor.IsOwnedPullRequest(upperBracedPr, hexUserId));

        var emptyCreatorPr = CreatePullRequest(11, createdById: Guid.Empty.ToString("D"));
        Assert.False(extractor.IsOwnedPullRequest(emptyCreatorPr, Guid.Empty));
        Assert.False(extractor.IsOwnedPullRequest(upperBracedPr, Guid.Empty));
    }

    [Fact]
    public void ExtractOwnedComments_OwnedActivePrWithNonSelfCommentAndReply_ExtractsBothWithFullMetadata()
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var pr = CreatePullRequest(
            pullRequestId: 42,
            title: "  Add owned PR notifications  ",
            repositoryId: "  repo-guid-1  ",
            repositoryName: "  web-app  ",
            projectName: "  Platform  ",
            status: "active",
            createdById: $"{{{CurrentUserId.ToString("D").ToUpperInvariant()}}}");

        var t1 = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(4);
        var fallbackUpdated = t2.AddMinutes(2);

        var rootComment = new PullRequestComment
        {
            Id = 101,
            ThreadId = 7,
            ParentCommentId = 0,
            Content = "Please extract this validation logic into a helper.",
            CommentType = "text",
            AuthorId = OtherUserId.ToString("D"),
            AuthorDisplayName = "  Ada Lovelace  ",
            AuthorUniqueName = "  ada@contoso.com  ",
            PublishedDate = t1
        };

        var replyComment = new PullRequestComment
        {
            Id = 102,
            ThreadId = 7,
            ParentCommentId = 101,
            Content = "Good catch,\nI also saw a null check missing on line 42.",
            CommentType = "TEXT",
            AuthorId = ThirdUserId.ToString("D"),
            AuthorDisplayName = "   ",
            AuthorUniqueName = "   ",
            PublishedDate = DateTimeOffset.MinValue,
            LastUpdatedDate = fallbackUpdated
        };

        var thread = CreateThread(pr, threadId: 7, publishedDate: t1, comments: [rootComment, replyComment], lastUpdatedDate: fallbackUpdated);

        var alerts = extractor.ExtractOwnedComments(pr, [thread], CurrentUserId, OrgUrl);

        Assert.Equal(2, alerts.Count);

        var first = alerts[0];
        Assert.Equal(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 42, 7, 101), first.AlertKey);
        Assert.Equal(42, first.PullRequestId);
        Assert.Equal(DefaultRepoId, first.RepositoryId);
        Assert.Equal(DefaultRepoName, first.RepositoryName);
        Assert.Equal(DefaultProjectName, first.ProjectName);
        Assert.Equal("Add owned PR notifications", first.PullRequestTitle);
        Assert.Equal(7, first.ThreadId);
        Assert.Equal(101, first.CommentId);
        Assert.Equal("Ada Lovelace", first.AuthorDisplayName);
        Assert.Equal("ada@contoso.com", first.AuthorUniqueName);
        Assert.Equal("Please extract this validation logic into a helper.", first.Snippet);
        Assert.Equal("Please extract this validation logic into a helper.", first.FullMessage);
        Assert.Equal(t1, first.CommentTimestamp);
        Assert.Equal("https://dev.azure.com/contoso/Platform/_git/web-app/pullrequest/42?discussionId=7", first.DeepLinkUrl);

        var second = alerts[1];
        Assert.Equal(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 42, 7, 102), second.AlertKey);
        Assert.Equal(42, second.PullRequestId);
        Assert.Equal(7, second.ThreadId);
        Assert.Equal(102, second.CommentId);
        Assert.Equal("Unknown", second.AuthorDisplayName);
        Assert.Null(second.AuthorUniqueName);
        Assert.Equal("Good catch, I also saw a null check missing on line 42.", second.Snippet);
        Assert.Equal("Good catch,\nI also saw a null check missing on line 42.", second.FullMessage);
        Assert.Equal(fallbackUpdated, second.CommentTimestamp);
        Assert.Equal("https://dev.azure.com/contoso/Platform/_git/web-app/pullrequest/42?discussionId=7", second.DeepLinkUrl);
    }

    [Fact]
    public void ExtractOwnedComments_WhenPrIsNotOwned_ReturnsEmpty()
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var pr = CreatePullRequest(50, createdById: OtherUserId.ToString("D"));
        var t1 = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var thread = CreateThread(pr, 1, t1, [CreateComment(1, 10, "Non-owned PR comment", t1, OtherUserId)]);

        var alerts = extractor.ExtractOwnedComments(pr, [thread], CurrentUserId, OrgUrl);

        Assert.Empty(alerts);
    }

    [Theory]
    [InlineData("completed", false)]
    [InlineData("abandoned", false)]
    [InlineData("notSet", false)]
    [InlineData("active", true)]
    [InlineData("ACTIVE", true)]
    [InlineData(" active ", true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    public void ExtractOwnedComments_FiltersByPullRequestStatus(string status, bool shouldExtract)
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var pr = CreatePullRequest(51, status: status, createdById: CurrentUserId.ToString("D"));
        var t1 = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var thread = CreateThread(pr, 1, t1, [CreateComment(1, 10, "Review feedback", t1, OtherUserId)]);

        var alerts = extractor.ExtractOwnedComments(pr, [thread], CurrentUserId, OrgUrl);

        if (shouldExtract)
        {
            Assert.Single(alerts);
        }
        else
        {
            Assert.Empty(alerts);
        }
    }

    [Fact]
    public void ExtractOwnedComments_ExcludesSelfDeletedNonTextBlankAndHtmlOnly_AndDeduplicates()
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var pr = CreatePullRequest(60, createdById: CurrentUserId.ToString("D"));
        var t1 = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

        var deletedThread = CreateThread(
            pr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, "Deleted thread comment", t1, OtherUserId)],
            isDeleted: true);

        var activeThread = CreateThread(
            pr,
            threadId: 2,
            publishedDate: t1,
            comments:
            [
                // Self-authored (lowercase & uppercase braced GUID)
                CreateComment(2, 20, "Self comment", t1, CurrentUserId),
                CreateComment(2, 21, "Self comment braced", t1, CurrentUserId, formatUpperBraces: true),
                // Deleted comment
                CreateComment(2, 22, "Deleted comment", t1, OtherUserId, isDeleted: true),
                // Non-text comment types
                CreateComment(2, 23, "Policy passed", t1, OtherUserId, commentType: "system"),
                CreateComment(2, 24, "Updated iteration", t1, OtherUserId, commentType: "codeChange"),
                CreateComment(2, 25, "Unknown entry", t1, OtherUserId, commentType: "unknown"),
                // Blank and HTML-only empty content
                CreateComment(2, 26, "   \r\n\t  ", t1, OtherUserId),
                CreateComment(2, 27, "<div>   </div>", t1, OtherUserId),
                CreateComment(2, 28, "<p><br/></p>", t1, OtherUserId),
                // Valid comment + duplicate (threadId=2, commentId=29)
                CreateComment(2, 29, "Valid non-self comment", t1, OtherUserId),
                CreateComment(2, 29, "Duplicate comment entry", t1, OtherUserId)
            ]);

        var alerts = extractor.ExtractOwnedComments(pr, [deletedThread, activeThread], CurrentUserId, OrgUrl);

        var alert = Assert.Single(alerts);
        Assert.Equal(2, alert.ThreadId);
        Assert.Equal(29, alert.CommentId);
        Assert.Equal("Valid non-self comment", alert.Snippet);
    }

    [Fact]
    public void ExtractOwnedComments_SanitizesMarkdownAndHtmlEncodedMentionsInSnippetAndFullMessage()
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var pr = CreatePullRequest(61, createdById: CurrentUserId.ToString("D"));
        var t1 = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

        var content = $"<div>Line 1 @<{OtherUserId:D}>\nLine 2 @&lt;{ThirdUserId:N}&gt; please take a look at this really long explanation that exceeds snippet limit.</div>";
        var thread = CreateThread(pr, 4, t1, [CreateComment(4, 40, content, t1, OtherUserId)]);

        var alerts = extractor.ExtractOwnedComments(pr, [thread], CurrentUserId, OrgUrl, maxSnippetLength: 60);

        var alert = Assert.Single(alerts);
        Assert.Contains("@mention", alert.Snippet);
        Assert.DoesNotContain(OtherUserId.ToString("D"), alert.Snippet, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(60, alert.Snippet.Length);
        Assert.EndsWith("...", alert.Snippet);

        Assert.NotNull(alert.FullMessage);
        Assert.Contains("Line 1 @mention", alert.FullMessage);
        Assert.Contains("Line 2 @mention", alert.FullMessage);
        Assert.DoesNotContain(OtherUserId.ToString("D"), alert.FullMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ThirdUserId.ToString("N"), alert.FullMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtractOwnedComments_WhenArgumentsInvalid_ThrowsExpectedExceptions()
    {
        var extractor = new PullRequestOwnedCommentExtractor();
        var validPr = CreatePullRequest(1, createdById: CurrentUserId.ToString("D"));

        Assert.Throws<ArgumentNullException>(() =>
            extractor.ExtractOwnedComments(null!, [], CurrentUserId, OrgUrl));

        Assert.Throws<ArgumentNullException>(() =>
            extractor.ExtractOwnedComments(validPr, null!, CurrentUserId, OrgUrl));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            extractor.ExtractOwnedComments(validPr with { PullRequestId = 0 }, [], CurrentUserId, OrgUrl));

        Assert.ThrowsAny<ArgumentException>(() =>
            extractor.ExtractOwnedComments(validPr with { RepositoryId = "   " }, [], CurrentUserId, OrgUrl));

        Assert.ThrowsAny<ArgumentException>(() =>
            extractor.ExtractOwnedComments(validPr, [], CurrentUserId, "   "));

        Assert.Throws<ArgumentException>(() =>
            extractor.ExtractOwnedComments(validPr, [], Guid.Empty, OrgUrl));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            extractor.ExtractOwnedComments(validPr, [], CurrentUserId, OrgUrl, maxSnippetLength: 0));
    }

    #endregion

    #region End-to-End Tracker & Polling Service Offline Scenarios

    [Fact]
    public async Task ColdStartSeed_SeedsExistingOwnedCommentsWithZeroAlertsAcrossPollsAndRestarts()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store1 = new JsonSeenMentionStore(seenPath);
        var tracker1 = new PullRequestChangeTracker(store1, new PullRequestMentionExtractor());

        Assert.False(tracker1.IsBaselineInitialized);
        Assert.False(tracker1.IsOwnedCommentsBaselineInitialized);

        var t1 = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var ownedPr = CreatePullRequest(101, "Owned PR", createdById: CurrentUserId.ToString("D"));
        var existingThread = CreateThread(
            ownedPr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, "Pre-existing review comment", t1, OtherUserId)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [ownedPr]);
        prClient.SetThreads(DefaultRepoId, 101, () => [existingThread]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = true
        });

        var eventBatches = new List<IReadOnlyList<OwnedPullRequestCommentAlert>>();

        using (var service1 = new PullRequestPollingService(
                   configService,
                   new StubUserIdentityService(CreateIdentity()),
                   prClient,
                   tracker1))
        {
            service1.OwnedPrCommentAlertsDetected += (_, args) => eventBatches.Add(args.Alerts);

            var seedResult = await service1.PollOnceAsync();
            Assert.Equal(PullRequestPollOutcome.Seeded, seedResult.Outcome);
            Assert.Empty(seedResult.EmittedOwnedPrCommentAlerts);
            Assert.Empty(eventBatches);
            Assert.True(tracker1.IsBaselineInitialized);
            Assert.True(tracker1.IsOwnedCommentsBaselineInitialized);
            Assert.True(store1.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 101, 1, 10)));

            var secondResult = await service1.PollOnceAsync();
            Assert.Equal(PullRequestPollOutcome.Succeeded, secondResult.Outcome);
            Assert.Empty(secondResult.EmittedOwnedPrCommentAlerts);
            Assert.Empty(eventBatches);
        }

        // Simulate app restart with fresh store, tracker, and polling service.
        var store2 = new JsonSeenMentionStore(seenPath);
        var tracker2 = new PullRequestChangeTracker(store2, new PullRequestMentionExtractor());

        Assert.True(tracker2.IsBaselineInitialized);
        Assert.True(tracker2.IsOwnedCommentsBaselineInitialized);

        using var service2 = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker2);

        service2.OwnedPrCommentAlertsDetected += (_, args) => eventBatches.Add(args.Alerts);

        var postRestartResult = await service2.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, postRestartResult.Outcome);
        Assert.Empty(postRestartResult.EmittedOwnedPrCommentAlerts);
        Assert.Empty(eventBatches);

        // New comment arriving after restart emits once.
        var newThread = CreateThread(
            ownedPr,
            threadId: 2,
            publishedDate: t2,
            comments: [CreateComment(2, 20, "New comment after restart", t2, OtherUserId)]);
        prClient.SetThreads(DefaultRepoId, 101, () => [existingThread, newThread]);

        var newCommentResult = await service2.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, newCommentResult.Outcome);
        var emitted = Assert.Single(newCommentResult.EmittedOwnedPrCommentAlerts);
        Assert.Equal(2, emitted.ThreadId);
        Assert.Equal(20, emitted.CommentId);
        Assert.Single(eventBatches);
    }

    [Fact]
    public async Task UpgradeFromExistingBaselineSeed_SilentlySeedsOwnedCommentsWhileStillEmittingRegularMentions()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        // Existing user already has PR mention baseline initialized, but not owned-comments baseline.
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);

        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());
        Assert.True(tracker.IsBaselineInitialized);
        Assert.False(tracker.IsOwnedCommentsBaselineInitialized);

        var t1 = new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        var ownedPr = CreatePullRequest(201, "My PR", createdById: CurrentUserId.ToString("D"));
        var otherPr = CreatePullRequest(202, "Teammate PR", createdById: OtherUserId.ToString("D"));

        var existingOwnedThread = CreateThread(
            ownedPr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, "Old plain comment on my PR", t1, OtherUserId)]);

        var mentionOnOtherPrThread = CreateThread(
            otherPr,
            threadId: 2,
            publishedDate: t1,
            comments: [CreateComment(2, 20, $"Please take a look @<{CurrentUserId:D}>", t1, OtherUserId)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [ownedPr, otherPr]);
        prClient.SetThreads(DefaultRepoId, 201, () => [existingOwnedThread]);
        prClient.SetThreads(DefaultRepoId, 202, () => [mentionOnOtherPrThread]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = true
        });

        var mentionEvents = new List<PullRequestMentionsDetectedEventArgs>();
        var ownedEvents = new List<PullRequestOwnedCommentAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        service.MentionsDetected += (_, args) => mentionEvents.Add(args);
        service.OwnedPrCommentAlertsDetected += (_, args) => ownedEvents.Add(args);

        // Upgrade cycle: owned comments seeded silently, regular @mention STILL emitted!
        var upgradeResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, upgradeResult.Outcome);
        Assert.Empty(upgradeResult.EmittedOwnedPrCommentAlerts);
        Assert.Empty(ownedEvents);

        var emittedMention = Assert.Single(upgradeResult.EmittedMentions);
        Assert.Equal(202, emittedMention.PullRequestId);
        Assert.Single(mentionEvents);

        Assert.True(tracker.IsOwnedCommentsBaselineInitialized);
        Assert.True(store.IsSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey));
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 201, 1, 10)));

        // Subsequent cycle: newly posted comment on owned PR is emitted; seeded comment is not.
        var newOwnedThread = CreateThread(
            ownedPr,
            threadId: 3,
            publishedDate: t2,
            comments: [CreateComment(3, 30, "Fresh review feedback", t2, OtherUserId)]);
        prClient.SetThreads(DefaultRepoId, 201, () => [existingOwnedThread, newOwnedThread]);

        var nextResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, nextResult.Outcome);
        Assert.Empty(nextResult.EmittedMentions);

        var newAlert = Assert.Single(nextResult.EmittedOwnedPrCommentAlerts);
        Assert.Equal(201, newAlert.PullRequestId);
        Assert.Equal(3, newAlert.ThreadId);
        Assert.Equal(30, newAlert.CommentId);
        Assert.Single(ownedEvents);
    }

    [Theory]
    [InlineData(false)] // Cold-start partial failure
    [InlineData(true)]  // Upgrade partial failure
    public async Task PartialFailureDuringSeed_DoesNotCompleteOwnedCommentsBaselineUntilHealthyCycle(bool preInitializeMentionBaseline)
    {
        var seenPath = Path.Combine(_tempDir, $"seen-{(preInitializeMentionBaseline ? "upgrade" : "cold")}.json");
        var store = new JsonSeenMentionStore(seenPath);
        if (preInitializeMentionBaseline)
        {
            store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        }

        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var pr1 = CreatePullRequest(301, "Healthy Owned PR", repositoryId: "repo-1", createdById: CurrentUserId.ToString("D"));
        var pr2 = CreatePullRequest(302, "Failing Owned PR", repositoryId: "repo-2", createdById: CurrentUserId.ToString("D"));
        var t0 = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var failPr2 = true;

        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<PullRequestInfo>>([pr1, pr2]),
            OnGetPullRequestThreadsAsync = (_, _, repoId, prId, _) =>
            {
                if (prId == 302 && failPr2)
                {
                    throw new HttpRequestException("Transient upstream failure", null, HttpStatusCode.ServiceUnavailable);
                }

                return Task.FromResult<IReadOnlyList<PullRequestThread>>([
                    CreateThread(
                        prId == 301 ? pr1 : pr2,
                        threadId: 5,
                        publishedDate: t0,
                        comments: [CreateComment(5, 50, $"Existing comment on PR {prId}", t0, OtherUserId)])
                ]);
            }
        };

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = true
        });

        var ownedEvents = new List<PullRequestOwnedCommentAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        service.OwnedPrCommentAlertsDetected += (_, args) => ownedEvents.Add(args);

        // Poll 1: PR 302 fails -> PartialFailure, owned baseline must NOT be marked initialized.
        var failedSeedResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.PartialFailure, failedSeedResult.Outcome);
        Assert.Empty(failedSeedResult.EmittedOwnedPrCommentAlerts);
        Assert.Empty(ownedEvents);
        Assert.False(tracker.IsOwnedCommentsBaselineInitialized);
        Assert.False(store.IsSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey));

        // Poll 2: PR 302 recovers -> existing comments on PR 302 are still seeded silently, then baseline completes.
        failPr2 = false;
        var cleanSeedResult = await service.PollOnceAsync();
        Assert.Equal(
            preInitializeMentionBaseline ? PullRequestPollOutcome.Succeeded : PullRequestPollOutcome.Seeded,
            cleanSeedResult.Outcome);
        Assert.Empty(cleanSeedResult.EmittedOwnedPrCommentAlerts);
        Assert.Empty(ownedEvents);
        Assert.True(tracker.IsOwnedCommentsBaselineInitialized);
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey("repo-1", 301, 5, 50)));
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey("repo-2", 302, 5, 50)));

        // Poll 3: New comment on PR 302 now emits normally.
        var t1 = t0.AddMinutes(3);
        prClient.OnGetPullRequestThreadsAsync = (_, _, _, prId, _) =>
        {
            var pr = prId == 301 ? pr1 : pr2;
            var threads = new List<PullRequestThread>
            {
                CreateThread(pr, 5, t0, [CreateComment(5, 50, $"Existing comment on PR {prId}", t0, OtherUserId)])
            };
            if (prId == 302)
            {
                threads.Add(CreateThread(pr, 6, t1, [CreateComment(6, 60, "New comment after recovery", t1, OtherUserId)]));
            }

            return Task.FromResult<IReadOnlyList<PullRequestThread>>(threads);
        };

        var followUpResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, followUpResult.Outcome);
        var alert = Assert.Single(followUpResult.EmittedOwnedPrCommentAlerts);
        Assert.Equal(302, alert.PullRequestId);
        Assert.Equal(60, alert.CommentId);
        Assert.Single(ownedEvents);
    }

    [Fact]
    public async Task MentionAndOwnedComment_DuplicateSuppression_FiresOnlyMentionAndPersistsOwnedKeyAcrossRestarts()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store1 = new JsonSeenMentionStore(seenPath);
        store1.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        store1.MarkSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey);

        var tracker1 = new PullRequestChangeTracker(store1, new PullRequestMentionExtractor());
        var t1 = new DateTimeOffset(2026, 12, 8, 13, 0, 0, TimeSpan.Zero);
        var ownedPr = CreatePullRequest(401, "Owned PR with @mention", createdById: CurrentUserId.ToString("D"));
        var mentionThread = CreateThread(
            ownedPr,
            threadId: 9,
            publishedDate: t1,
            comments: [CreateComment(9, 91, $"Hey @<{CurrentUserId:D}> can you check this?", t1, OtherUserId)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [ownedPr]);
        prClient.SetThreads(DefaultRepoId, 401, () => [mentionThread]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = true
        });

        var mentionEvents = new List<PullRequestMentionsDetectedEventArgs>();
        var ownedEvents = new List<PullRequestOwnedCommentAlertsDetectedEventArgs>();

        using (var service1 = new PullRequestPollingService(
                   configService,
                   new StubUserIdentityService(CreateIdentity()),
                   prClient,
                   tracker1))
        {
            service1.MentionsDetected += (_, args) => mentionEvents.Add(args);
            service1.OwnedPrCommentAlertsDetected += (_, args) => ownedEvents.Add(args);

            var poll1 = await service1.PollOnceAsync();
            Assert.Equal(PullRequestPollOutcome.Succeeded, poll1.Outcome);
            var mention = Assert.Single(poll1.EmittedMentions);
            Assert.Equal(PullRequestMention.CreateMentionKey(DefaultRepoId, 401, 9, 91), mention.MentionKey);
            Assert.Single(mentionEvents);

            Assert.Empty(poll1.EmittedOwnedPrCommentAlerts);
            Assert.Empty(ownedEvents);

            // Both mention key and owned-comment key are marked seen in persistent store.
            Assert.True(store1.IsSeen(mention.MentionKey));
            Assert.True(store1.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 401, 9, 91)));

            // Poll 2 in same process emits neither.
            var poll2 = await service1.PollOnceAsync();
            Assert.Empty(poll2.EmittedMentions);
            Assert.Empty(poll2.EmittedOwnedPrCommentAlerts);
            Assert.Single(mentionEvents);
            Assert.Empty(ownedEvents);
        }

        // Simulate restart: neither mention nor owned-comment alert fires on replay.
        var store2 = new JsonSeenMentionStore(seenPath);
        var tracker2 = new PullRequestChangeTracker(store2, new PullRequestMentionExtractor());

        using var service2 = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker2);

        service2.MentionsDetected += (_, args) => mentionEvents.Add(args);
        service2.OwnedPrCommentAlertsDetected += (_, args) => ownedEvents.Add(args);

        var postRestart = await service2.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, postRestart.Outcome);
        Assert.Empty(postRestart.EmittedMentions);
        Assert.Empty(postRestart.EmittedOwnedPrCommentAlerts);
        Assert.Single(mentionEvents);
        Assert.Empty(ownedEvents);
    }

    [Fact]
    public async Task ToggleOff_SuppressedWhileDisabled_ThenFiresOnceWhenReEnabledWithoutPreBaselineAlerts()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var t1 = new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var ownedPr = CreatePullRequest(501, "Owned PR toggle test", createdById: CurrentUserId.ToString("D"));

        var preBaselineThread = CreateThread(
            ownedPr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, "Pre-baseline comment", t1, OtherUserId)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [ownedPr]);
        prClient.SetThreads(DefaultRepoId, 501, () => [preBaselineThread]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = false
        });

        var ownedEvents = new List<PullRequestOwnedCommentAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        service.OwnedPrCommentAlertsDetected += (_, args) => ownedEvents.Add(args);

        // Poll 1 (cold start with toggle OFF): seeds pre-baseline comment silently.
        var seedResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Seeded, seedResult.Outcome);
        Assert.Empty(seedResult.EmittedOwnedPrCommentAlerts);
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 501, 1, 10)));

        // New comment arrives while toggle is OFF.
        var newThread = CreateThread(
            ownedPr,
            threadId: 2,
            publishedDate: t2,
            comments: [CreateComment(2, 20, "Arrived while disabled", t2, OtherUserId)]);
        prClient.SetThreads(DefaultRepoId, 501, () => [preBaselineThread, newThread]);

        // Poll 2 (toggle OFF): suppressed, key not marked seen.
        var disabledResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, disabledResult.Outcome);
        Assert.Empty(disabledResult.EmittedOwnedPrCommentAlerts);
        Assert.Empty(ownedEvents);
        Assert.False(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 501, 2, 20)));

        // Re-enable toggle.
        configService.Update(configService.Current with { AlertOnOwnedPrComments = true });

        // Poll 3 (toggle ON): emits ONLY the comment that arrived while disabled, NOT the pre-baseline seeded comment.
        var enabledResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, enabledResult.Outcome);
        var alert = Assert.Single(enabledResult.EmittedOwnedPrCommentAlerts);
        Assert.Equal(2, alert.ThreadId);
        Assert.Equal(20, alert.CommentId);
        Assert.Single(ownedEvents);

        // Poll 4: does not duplicate.
        var repeatResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, repeatResult.Outcome);
        Assert.Empty(repeatResult.EmittedOwnedPrCommentAlerts);
        Assert.Single(ownedEvents);
    }

    [Fact]
    public async Task PollOnce_EmitsOwnedPrCommentAlertsDetectedEvent_PopulatesResult_AndLogsStructuredMetrics()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        store.MarkSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var t1 = new DateTimeOffset(2026, 12, 8, 15, 0, 0, TimeSpan.Zero);
        var ownedPr = CreatePullRequest(601, "Logging PR", createdById: CurrentUserId.ToString("D"));
        var thread = CreateThread(
            ownedPr,
            threadId: 3,
            publishedDate: t1,
            comments:
            [
                CreateComment(3, 31, "First comment", t1, OtherUserId),
                CreateComment(3, 32, "Second comment", t1.AddSeconds(10), ThirdUserId)
            ]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [ownedPr]);
        prClient.SetThreads(DefaultRepoId, 601, () => [thread]);

        var logger = new CapturingLogger<PullRequestPollingService>();
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = true
        });

        var capturedEvents = new List<PullRequestOwnedCommentAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker,
            logger: logger);

        service.OwnedPrCommentAlertsDetected += (_, args) => capturedEvents.Add(args);

        var result = await service.PollOnceAsync();

        Assert.Equal(PullRequestPollOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, result.EmittedOwnedPrCommentAlerts.Count);
        var evt = Assert.Single(capturedEvents);
        Assert.Equal(2, evt.Alerts.Count);

        var metricsEntry = Assert.Single(
            logger.Entries,
            e => e.Properties.ContainsKey("EmittedOwnedPrCommentAlertsCount"));
        Assert.Equal(LogLevel.Information, metricsEntry.Level);
        Assert.Equal(2, metricsEntry.Properties["EmittedOwnedPrCommentAlertsCount"]);
    }

    [Fact]
    public async Task MultiPrIsolationAndCrossRepoDeduplication_HandlesSamePrIdInDifferentRepositories()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        store.MarkSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var t1 = new DateTimeOffset(2026, 12, 8, 16, 0, 0, TimeSpan.Zero);

        var ownedRepo1Pr10 = CreatePullRequest(10, "Repo1 Owned PR", repositoryId: "repo-1", repositoryName: "repo-one", createdById: CurrentUserId.ToString("D"));
        var ownedRepo2Pr10 = CreatePullRequest(10, "Repo2 Owned PR", repositoryId: "repo-2", repositoryName: "repo-two", createdById: CurrentUserId.ToString("D"));
        var otherRepo1Pr20 = CreatePullRequest(20, "Repo1 Other PR", repositoryId: "repo-1", repositoryName: "repo-one", createdById: OtherUserId.ToString("D"));

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [ownedRepo1Pr10, ownedRepo2Pr10, otherRepo1Pr20]);
        prClient.SetThreads("repo-1", 10, () => [CreateThread(ownedRepo1Pr10, 1, t1, [CreateComment(1, 100, "Comment in repo-1 PR 10", t1, OtherUserId)])]);
        prClient.SetThreads("repo-2", 10, () => [CreateThread(ownedRepo2Pr10, 1, t1, [CreateComment(1, 100, "Comment in repo-2 PR 10", t1, ThirdUserId)])]);
        prClient.SetThreads("repo-1", 20, () => [CreateThread(otherRepo1Pr20, 1, t1, [CreateComment(1, 100, "Comment on non-owned PR 20", t1, ThirdUserId)])]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnOwnedPrComments = true
        });

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        var poll1 = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, poll1.Outcome);
        Assert.Equal(2, poll1.EmittedOwnedPrCommentAlerts.Count);
        Assert.Contains(poll1.EmittedOwnedPrCommentAlerts, a => a.RepositoryId == "repo-1" && a.PullRequestId == 10);
        Assert.Contains(poll1.EmittedOwnedPrCommentAlerts, a => a.RepositoryId == "repo-2" && a.PullRequestId == 10);
        Assert.DoesNotContain(poll1.EmittedOwnedPrCommentAlerts, a => a.PullRequestId == 20);

        // Repeat poll emits nothing.
        var poll2 = await service.PollOnceAsync();
        Assert.Empty(poll2.EmittedOwnedPrCommentAlerts);
    }

    #endregion

    #region Notification Mapping, ViewModel, and Toast Builder

    [Fact]
    public void MentionNotification_FromOwnedPullRequestCommentAlert_MapsAllFieldsAndConvertsToUtc()
    {
        var nonUtcTime = new DateTimeOffset(2026, 12, 8, 17, 30, 0, TimeSpan.FromHours(-5));
        var alert = new OwnedPullRequestCommentAlert
        {
            AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 77, 12, 34),
            PullRequestId = 77,
            RepositoryId = DefaultRepoId,
            RepositoryName = DefaultRepoName,
            ProjectName = DefaultProjectName,
            PullRequestTitle = "Improve retry policy",
            ThreadId = 12,
            CommentId = 34,
            AuthorDisplayName = "Grace Hopper",
            AuthorUniqueName = "grace@contoso.com",
            Snippet = "Could we add jitter here?",
            FullMessage = "Could we add jitter here?\nThat avoids thundering herds.",
            CommentTimestamp = nonUtcTime,
            DeepLinkUrl = "https://dev.azure.com/contoso/Platform/_git/web-app/pullrequest/77?discussionId=12"
        };

        var notification = MentionNotification.FromOwnedPullRequestCommentAlert(alert);

        Assert.Equal(alert.AlertKey, notification.Id);
        Assert.Equal(NotificationSourceKind.OwnedPullRequestComment, notification.SourceKind);
        Assert.Equal(77, notification.ItemId);
        Assert.Equal("PR Comment", notification.SourceLabel);
        Assert.Equal("Improve retry policy", notification.Title);
        Assert.Equal(DefaultProjectName, notification.Project);
        Assert.Equal("Grace Hopper", notification.AuthorDisplayName);
        Assert.Equal("Could we add jitter here?", notification.Snippet);
        Assert.Equal("Could we add jitter here?\nThat avoids thundering herds.", notification.FullMessage);
        Assert.Equal(alert.DeepLinkUrl, notification.DeepLinkUrl);
        Assert.Equal(nonUtcTime.ToUniversalTime(), notification.MentionedAtUtc);
        Assert.Equal(TimeSpan.Zero, notification.MentionedAtUtc.Offset);

        // Author fallback & blank FullMessage normalization
        var fallbackNotification = MentionNotification.FromOwnedPullRequestCommentAlert(alert with
        {
            AuthorDisplayName = "   ",
            FullMessage = "   "
        });
        Assert.Equal("Unknown", fallbackNotification.AuthorDisplayName);
        Assert.Null(fallbackNotification.FullMessage);

        Assert.Throws<ArgumentNullException>(() => MentionNotification.FromOwnedPullRequestCommentAlert(null!));
    }

    [Fact]
    public void MentionNotificationViewModel_And_WindowsNativeToastAdapter_HandleOwnedPrCommentAlert()
    {
        var stateStore = new InMemoryNotificationStateStore();
        using var notificationService = new NotificationService(
            stateStore,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineUiDispatcher(),
            NullLogger<NotificationService>.Instance);

        var multilineAlert = new OwnedPullRequestCommentAlert
        {
            AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 88, 5, 19),
            PullRequestId = 88,
            RepositoryId = DefaultRepoId,
            RepositoryName = DefaultRepoName,
            ProjectName = DefaultProjectName,
            PullRequestTitle = "Enable HTTP/3",
            ThreadId = 5,
            CommentId = 19,
            AuthorDisplayName = "Ada Lovelace",
            Snippet = "Looks solid overall",
            FullMessage = "Looks solid overall\nOne small question on fallback.",
            CommentTimestamp = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/contoso/Platform/_git/web-app/pullrequest/88?discussionId=5"
        };

        var shortAlert = multilineAlert with
        {
            AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey(DefaultRepoId, 88, 5, 20),
            CommentId = 20,
            Snippet = "LGTM",
            FullMessage = "LGTM"
        };

        var added = notificationService.AddMentions([
            MentionNotification.FromOwnedPullRequestCommentAlert(multilineAlert),
            MentionNotification.FromOwnedPullRequestCommentAlert(shortAlert)
        ]);

        var peekableVm = Assert.Single(added, m => m.Id == multilineAlert.AlertKey);
        Assert.Equal(NotificationSourceKind.OwnedPullRequestComment, peekableVm.SourceKind);
        Assert.Equal("PR Comment", peekableVm.SourceBadgeText);
        Assert.Equal("PR #88", peekableVm.ItemReference);
        Assert.True(peekableVm.HasPeekableMessage);

        var nonPeekableVm = Assert.Single(added, m => m.Id == shortAlert.AlertKey);
        Assert.False(nonPeekableVm.HasPeekableMessage);

        var toastContent = WindowsNativeToastAdapter.CreateToastBuilder(peekableVm).GetToastContent();
        var texts = toastContent.Visual.BindingGeneric.Children.OfType<AdaptiveText>().Select(t => (string)t.Text).ToList();

        Assert.Contains(texts, t => t.Contains("PR Comment", StringComparison.Ordinal) && t.Contains("PR #88", StringComparison.Ordinal));
        Assert.Contains(texts, t => t == "PR Comment PR #88: Enable HTTP/3");
        Assert.Contains(texts, t => t == "Ada Lovelace: Looks solid overall");
    }

    #endregion

    #region Helpers and Stubs

    private static AzdoUserIdentity CreateIdentity() =>
        new(CurrentUserId, "Current User", "user@contoso.com", OrgUrl, DateTimeOffset.UtcNow);

    private static PullRequestInfo CreatePullRequest(
        int pullRequestId,
        string title = "Test PR",
        string repositoryId = DefaultRepoId,
        string repositoryName = DefaultRepoName,
        string projectName = DefaultProjectName,
        string status = "active",
        string? createdById = null) => new()
        {
            PullRequestId = pullRequestId,
            Title = title,
            RepositoryId = repositoryId,
            RepositoryName = repositoryName,
            ProjectName = projectName,
            Status = status,
            CreatedById = createdById
        };

    private static PullRequestThread CreateThread(
        PullRequestInfo pr,
        int threadId,
        DateTimeOffset publishedDate,
        IReadOnlyList<PullRequestComment> comments,
        DateTimeOffset? lastUpdatedDate = null,
        bool isDeleted = false) => new()
        {
            Id = threadId,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            PublishedDate = publishedDate,
            LastUpdatedDate = lastUpdatedDate,
            IsDeleted = isDeleted,
            Comments = comments
        };

    private static PullRequestComment CreateComment(
        int threadId,
        int commentId,
        string content,
        DateTimeOffset publishedDate,
        Guid authorId,
        string commentType = "text",
        bool isDeleted = false,
        bool formatUpperBraces = false) => new()
        {
            Id = commentId,
            ThreadId = threadId,
            Content = content,
            CommentType = commentType,
            IsDeleted = isDeleted,
            AuthorId = formatUpperBraces
                ? $"{{{authorId.ToString("D").ToUpperInvariant()}}}"
                : authorId.ToString("D"),
            AuthorDisplayName = "Reviewer",
            PublishedDate = publishedDate
        };

    private sealed class StubConfigService(AppConfig initialConfig) : IConfigService
    {
        private AppConfig _current = initialConfig;

        public string ConfigFilePath => "in-memory-config.json";

        public AppConfig Current => _current;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public AppConfig Load() => _current;

        public AppConfig Save(AppConfig config)
        {
            Update(config);
            return _current;
        }

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;

        public void Update(AppConfig newConfig)
        {
            var old = _current;
            _current = newConfig;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(old, newConfig));
        }
    }

    private sealed class StubUserIdentityService(AzdoUserIdentity identity) : IUserIdentityService
    {
        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(identity);

        public void Invalidate(string? organizationUrl = null)
        {
        }
    }

    private sealed class StubPrClient : IAzureDevOpsPrClient
    {
        private readonly Dictionary<string, IReadOnlyList<PullRequestInfo>> _prsByProject = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string RepoId, int PrId), Func<IReadOnlyList<PullRequestThread>>> _threadFactories = new();

        public void SetActivePullRequests(string? project, IReadOnlyList<PullRequestInfo> pullRequests)
        {
            _prsByProject[project ?? string.Empty] = pullRequests;
        }

        public void SetThreads(string repositoryId, int pullRequestId, Func<IReadOnlyList<PullRequestThread>> factory)
        {
            _threadFactories[(repositoryId, pullRequestId)] = factory;
        }

        public Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
            string organizationUrl,
            string? project = null,
            string? repositoryId = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_prsByProject.TryGetValue(project ?? string.Empty, out var prs) ? prs : []);
        }

        public Task<IReadOnlyList<PullRequestThread>> GetPullRequestThreadsAsync(
            string organizationUrl,
            string? project,
            string repositoryId,
            int pullRequestId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_threadFactories.TryGetValue((repositoryId, pullRequestId), out var factory)
                ? factory()
                : []);
        }
    }

    private sealed class DelegatePrClient : IAzureDevOpsPrClient
    {
        public Func<string, string?, string?, CancellationToken, Task<IReadOnlyList<PullRequestInfo>>>? OnGetActivePullRequestsAsync { get; set; }

        public Func<string, string?, string, int, CancellationToken, Task<IReadOnlyList<PullRequestThread>>>? OnGetPullRequestThreadsAsync { get; set; }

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
            OnGetPullRequestThreadsAsync is not null
                ? OnGetPullRequestThreadsAsync(organizationUrl, project, repositoryId, pullRequestId, cancellationToken)
                : Task.FromResult<IReadOnlyList<PullRequestThread>>([]);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var props = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    props[pair.Key] = pair.Value;
                }
            }

            Entries.Enqueue(new CapturedLogEntry(logLevel, formatter(state, exception), props));
        }

        public sealed record CapturedLogEntry(
            LogLevel Level,
            string Message,
            IReadOnlyDictionary<string, object?> Properties);
    }

    private sealed class InMemoryNotificationStateStore : INotificationStateStore
    {
        private List<NotificationStateEntry> _entries = [];
        public IReadOnlyList<NotificationStateEntry> Load() => _entries.ToList();
        public void Save(IReadOnlyList<NotificationStateEntry> entries) => _entries = entries.ToList();
    }

    private sealed class StubBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class InlineUiDispatcher : Addor.Core.Tray.IUiThreadDispatcher
    {
        public bool CheckAccess() => true;
        public void Invoke(Action action) => action();
        public void BeginInvoke(Action action) => action();
    }

    #endregion
}
