using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Reliability;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests;

/// <summary>
/// Deterministic, 100% offline test suite covering mention parsing, restart-safe deduplication,
/// Azure CLI token caching/classification/HTTP auth handling, and polling backoff/Retry-After logic.
/// </summary>
public sealed class ComprehensiveOfflineSuiteTests : IDisposable
{
    private static readonly Guid TargetUserId = Guid.Parse("a1b2c3d4-e5f6-4789-abcd-ef0123456789");
    private static readonly Guid OtherUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid ThirdUserId = Guid.Parse("99999999-8888-7777-6666-555555555555");

    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        $"addor-comprehensive-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    #region 1. @mention parsing across HTML/Markdown work item comments and PR threads

    [Theory]
    [InlineData("Please review @<a1b2c3d4-e5f6-4789-abcd-ef0123456789>")]
    [InlineData("Please review @<A1B2C3D4-E5F6-4789-ABCD-EF0123456789>")]
    [InlineData("Please review @<A1b2C3d4-E5f6-4789-AbCd-Ef0123456789>")]
    [InlineData("Compact format @<a1b2c3d4e5f64789abcdef0123456789>")]
    [InlineData("Compact uppercase @<A1B2C3D4E5F64789ABCDEF0123456789>")]
    [InlineData("Encoded markdown @&lt;a1b2c3d4-e5f6-4789-abcd-ef0123456789&gt;")]
    [InlineData("Encoded uppercase @&lt;A1B2C3D4-E5F6-4789-ABCD-EF0123456789&gt;")]
    [InlineData("""<p>Hi <a href="#" data-vss-mention="version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789">@Target User</a></p>""")]
    [InlineData("""<p>Hi <a href="#" data-vss-mention='version:2.0,A1B2C3D4-E5F6-4789-ABCD-EF0123456789'>@Target User</a></p>""")]
    [InlineData("""<a DATA-VSS-MENTION="version:2.0,{a1b2c3d4-e5f6-4789-abcd-ef0123456789}">@Target</a>""")]
    [InlineData("""<a data-vss-mention="version:2.0,11111111-2222-3333-4444-555555555555,a1b2c3d4e5f64789abcdef0123456789">@Group</a>""")]
    public void PullRequestMentionExtractor_MatchesGuidFormatsCaseInsensitively(string content)
    {
        var extractor = new PullRequestMentionExtractor();

        Assert.True(extractor.ContainsUserMention(content, TargetUserId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Plain @alice and email alice@contoso.com should not trigger")]
    [InlineData("Partial GUID @<a1b2c3d4-e5f6-4789-abcd-ef012345678>")]
    [InlineData("Overlong GUID @<a1b2c3d4-e5f6-4789-abcd-ef01234567890>")]
    [InlineData("Missing closing angle bracket @<a1b2c3d4-e5f6-4789-abcd-ef0123456789")]
    [InlineData("Bare GUID without mention syntax a1b2c3d4-e5f6-4789-abcd-ef0123456789")]
    [InlineData("Other user mention @<11111111-2222-3333-4444-555555555555>")]
    [InlineData("""<a data-vss-mention="version:2.0,11111111-2222-3333-4444-555555555555">@Other</a>""")]
    [InlineData("""<a data-vss-mention="">@Empty</a>""")]
    [InlineData("""<a data-vss-mention="version:2.0,not-a-guid">@Malformed</a>""")]
    [InlineData("""<a data-vss-mention=version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789>@Unquoted</a>""")]
    [InlineData("""<a x-data-vss-mention="version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789">@PrefixedAttr</a>""")]
    [InlineData("""<a data-vss-mention="version:2.0,a1b2c3d4-e5f6-4789-abcd-ef01234567890">@AdjacentHex</a>""")]
    [InlineData("""<a data-vss-mention="version:2.0,a1b2c3d4-e5f6-4789-abcd-ef012345678">@ShortGuidInAttr</a>""")]
    [InlineData("Double encoded entity &amp;lt;a1b2c3d4-e5f6-4789-abcd-ef0123456789&amp;gt; without @<GUID>")]
    [InlineData("<code>data-vss-mention</code> example mentioning @username")]
    public void PullRequestMentionExtractor_RejectsFalsePositivesAndMalformedMentions(string? content)
    {
        var extractor = new PullRequestMentionExtractor();

        Assert.False(extractor.ContainsUserMention(content, TargetUserId));
    }

    [Fact]
    public void PullRequestMentionExtractor_FiltersDeletedNonTextAndExtractsValidAndSelfHtmlMarkdownMention()
    {
        var extractor = new PullRequestMentionExtractor();
        var pr = CreatePullRequest();
        var timestamp = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);

        var threads = new[]
        {
            // Deleted thread with matching mention must be ignored.
            new PullRequestThread
            {
                Id = 1,
                PullRequestId = pr.PullRequestId,
                RepositoryId = pr.RepositoryId,
                IsDeleted = true,
                Comments =
                [
                    CreatePrComment(1, 1, OtherUserId, $"@<{TargetUserId}>", "text", timestamp)
                ]
            },
            new PullRequestThread
            {
                Id = 2,
                PullRequestId = pr.PullRequestId,
                RepositoryId = pr.RepositoryId,
                Comments =
                [
                    // Deleted comment ignored.
                    CreatePrComment(10, 2, OtherUserId, $"@<{TargetUserId}>", "text", timestamp) with { IsDeleted = true },
                    // Self-mention included even when AuthorId uses uppercase braced GUID.
                    new PullRequestComment
                    {
                        Id = 11,
                        ThreadId = 2,
                        Content = $"Self note @<{TargetUserId}>",
                        CommentType = "text",
                        AuthorId = TargetUserId.ToString("B").ToUpperInvariant(),
                        AuthorDisplayName = "Target User",
                        PublishedDate = timestamp
                    },
                    // Non-text comments ignored.
                    CreatePrComment(12, 2, OtherUserId, $"System @<{TargetUserId}>", "system", timestamp),
                    CreatePrComment(13, 2, OtherUserId, $"CodeChange @<{TargetUserId}>", "codeChange", timestamp),
                    CreatePrComment(14, 2, OtherUserId, $"Unknown @<{TargetUserId}>", "unknown", timestamp),
                    // Mentions another user only.
                    CreatePrComment(15, 2, ThirdUserId, $"CC @<{OtherUserId}>", "text", timestamp),
                    // Valid mixed HTML/Markdown mention with entities and <script>.
                    CreatePrComment(
                        16,
                        2,
                        OtherUserId,
                        $"""<div>Hey <a data-vss-mention="version:2.0,{TargetUserId:D}">@Target</a> &amp; @&lt;{TargetUserId:D}&gt; check &quot;config&quot;<script>evil()</script></div>""",
                        "text",
                        timestamp)
                ]
            }
        };

        var extracted = extractor.ExtractMentions(pr, threads, TargetUserId, "https://dev.azure.com/contoso");

        Assert.Equal(2, extracted.Count);
        Assert.Equal("pr:repo-1:42:thread:2:comment:11", extracted[0].MentionKey);
        var mention = extracted[1];
        Assert.Equal("pr:repo-1:42:thread:2:comment:16", mention.MentionKey);
        Assert.Equal("Hey @Target & @mention check \"config\"", mention.Snippet);
        Assert.Equal("https://dev.azure.com/contoso/Core%20Project/_git/Backend%20Repo/pullrequest/42?discussionId=2", mention.DeepLinkUrl);
    }

    [Fact]
    public void WorkItemMentionExtractor_MatchesGuidCaseInsensitivelyIncludesSelfAndFiltersDeletedAndOtherUsers()
    {
        var extractor = new WorkItemMentionExtractor();
        var workItem = new WorkItemMetadata
        {
            Id = 501,
            Title = "Fix memory leak",
            WorkItemType = "Bug",
            TeamProject = "Core",
            HtmlUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/501"
        };
        var createdAt = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);

        var comments = new[]
        {
            // Deleted comment ignored.
            new WorkItemComment
            {
                Id = 1,
                WorkItemId = 501,
                Text = "Deleted mention",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Alice",
                CreatedAt = createdAt,
                IsDeleted = true,
                Mentions = [new WorkItemCommentMention { TargetId = TargetUserId.ToString("D") }]
            },
            // Self-mention included.
            new WorkItemComment
            {
                Id = 2,
                WorkItemId = 501,
                Text = "Self reminder",
                AuthorId = TargetUserId.ToString("N").ToUpperInvariant(),
                AuthorDisplayName = "Target",
                CreatedAt = createdAt,
                Mentions = [new WorkItemCommentMention { TargetId = TargetUserId.ToString("D") }]
            },
            // Mentions someone else + malformed targetId ignored.
            new WorkItemComment
            {
                Id = 3,
                WorkItemId = 501,
                Text = "For someone else",
                AuthorId = ThirdUserId.ToString("D"),
                AuthorDisplayName = "Bob",
                CreatedAt = createdAt,
                Mentions =
                [
                    new WorkItemCommentMention { TargetId = OtherUserId.ToString("D") },
                    new WorkItemCommentMention { TargetId = "not-a-guid" }
                ]
            },
            // Valid HTML work item comment with uppercase braced TargetId and HTML entities.
            new WorkItemComment
            {
                Id = 4,
                WorkItemId = 501,
                Text = """<div><a href="#" data-vss-mention="version:2.0">@Target</a> please verify &lt;timeout&gt; &amp; retry<script>ignored()</script></div>""",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "  Alice Dev  ",
                AuthorUniqueName = "  alice@contoso.com  ",
                CreatedAt = createdAt,
                Mentions = [new WorkItemCommentMention { TargetId = $"  {TargetUserId.ToString("B").ToUpperInvariant()}  " }]
            }
        };

        var extracted = extractor.ExtractMentions(workItem, comments, TargetUserId);

        Assert.Equal(2, extracted.Count);
        Assert.Equal(2, extracted[0].CommentId);

        var mention = extracted[1];
        Assert.Equal("wi:501:comment:4", mention.MentionKey);
        Assert.Equal(501, mention.WorkItemId);
        Assert.Equal(4, mention.CommentId);
        Assert.Equal("Alice Dev", mention.AuthorDisplayName);
        Assert.Equal("alice@contoso.com", mention.AuthorUniqueName);
        Assert.Equal("@Target please verify <timeout> & retry", mention.Snippet);
    }

    #endregion

    #region 2. Alert deduplication and seen-ID persistence across restarts

    [Fact]
    public void JsonSeenMentionStore_PersistsSeenKeysAcrossRestartsAndFiltersOnlyNewKeys()
    {
        var seenFilePath = Path.Combine(_tempRoot, "seen-mentions.json");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));

        var firstSessionStore = new JsonSeenMentionStore(seenFilePath, timeProvider);
        Assert.False(firstSessionStore.IsInitialized);

        var addedOnFirstRun = firstSessionStore.MarkSeen(
        [
            "wi:100:comment:1",
            "pr:repo-1:42:thread:2:comment:16"
        ]);
        Assert.Equal(2, addedOnFirstRun);
        Assert.True(firstSessionStore.IsInitialized);
        Assert.Equal(2, firstSessionStore.Count);
        Assert.True(File.Exists(seenFilePath));

        // Simulate app restart with a brand-new JsonSeenMentionStore pointing to the same JSON file.
        timeProvider.Advance(TimeSpan.FromHours(3));
        var restartedStore = new JsonSeenMentionStore(seenFilePath, timeProvider);

        Assert.True(restartedStore.IsInitialized);
        Assert.Equal(2, restartedStore.Count);
        Assert.True(restartedStore.IsSeen("WI:100:COMMENT:1"));
        Assert.True(restartedStore.IsSeen("pr:repo-1:42:thread:2:comment:16"));
        Assert.False(restartedStore.IsSeen("wi:100:comment:2"));

        var unseen = restartedStore.FilterUnseen(
        [
            "wi:100:comment:1",
            "PR:REPO-1:42:THREAD:2:COMMENT:16",
            "wi:100:comment:2",
            "wi:100:comment:2" // duplicate within batch
        ]);

        var onlyNewKey = Assert.Single(unseen);
        Assert.Equal("wi:100:comment:2", onlyNewKey);

        Assert.True(restartedStore.MarkSeen("wi:100:comment:2"));

        // Third restart confirms incremental persistence.
        var thirdSessionStore = new JsonSeenMentionStore(seenFilePath, timeProvider);
        Assert.Equal(3, thirdSessionStore.Count);
        Assert.Empty(thirdSessionStore.FilterUnseen(["wi:100:comment:1", "wi:100:comment:2", "pr:repo-1:42:thread:2:comment:16"]));
    }

    [Fact]
    public void JsonNotificationStateStoreAndNotificationService_DeduplicateAndPreserveReadStateAcrossRestarts()
    {
        var notifFilePath = Path.Combine(_tempRoot, "notifications-state.json");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero));
        var m1 = CreateNotification("wi:201:comment:1", timeProvider.GetUtcNow().AddMinutes(-5));
        var m2 = CreateNotification("pr:repo-1:7:thread:1:comment:2", timeProvider.GetUtcNow().AddMinutes(-1));
        var m3 = CreateNotification("wi:202:comment:9", timeProvider.GetUtcNow());

        using (var firstService = new NotificationService(
            new JsonNotificationStateStore(notifFilePath),
            new StubBrowserLauncher(),
            timeProvider,
            new SynchronousUiDispatcher(),
            NullLogger<NotificationService>.Instance))
        {
            firstService.Load();
            var added = firstService.AddMentions([m1, m2, m1]);
            Assert.Equal(2, added.Count);
            Assert.Equal(2, firstService.UnreadCount);

            // Re-adding already-known mention is deduplicated.
            Assert.Empty(firstService.AddMentions([m1, m2]));

            Assert.True(firstService.MarkRead(m1.Id));
            Assert.Equal(1, firstService.UnreadCount);
            Assert.True(firstService.FindById(m1.Id)!.IsRead);
            Assert.False(firstService.FindById(m2.Id)!.IsRead);
        }

        // Simulate app restart with brand-new store & service instances pointing to same file.
        timeProvider.Advance(TimeSpan.FromHours(1));
        using var restartedService = new NotificationService(
            new JsonNotificationStateStore(notifFilePath),
            new StubBrowserLauncher(),
            timeProvider,
            new SynchronousUiDispatcher(),
            NullLogger<NotificationService>.Instance);

        restartedService.Load();

        Assert.Equal(2, restartedService.Mentions.Count);
        Assert.Equal(1, restartedService.UnreadCount);
        Assert.True(restartedService.FindById(m1.Id)!.IsRead);
        Assert.False(restartedService.FindById(m2.Id)!.IsRead);

        var raisedAfterRestart = new List<NotificationRaisedEventArgs>();
        restartedService.NotificationRaised += (_, e) => raisedAfterRestart.Add(e);

        var addedAfterRestart = restartedService.AddMentions([m1, m2, m3]);
        var emitted = Assert.Single(addedAfterRestart);
        Assert.Equal(m3.Id, emitted.Id);
        Assert.Equal(2, restartedService.UnreadCount);
        var raised = Assert.Single(raisedAfterRestart);
        Assert.Equal(m3.Id, Assert.Single(raised.Mentions).Id);
    }

    [Fact]
    public void PullRequestChangeTracker_ColdStartSeedsZeroAlertsAndDeduplicatesAcrossPollsAndRestarts()
    {
        var seenFilePath = Path.Combine(_tempRoot, "pr-seen.json");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var pr = CreatePullRequest();
        var t1 = timeProvider.GetUtcNow();
        var t2 = t1.AddMinutes(5);
        var t3 = t1.AddMinutes(10);

        var initialThread = new PullRequestThread
        {
            Id = 50,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            PublishedDate = t1,
            LastUpdatedDate = t1,
            Comments = [CreatePrComment(1, 50, OtherUserId, $"Existing @<{TargetUserId}>", "text", t1)]
        };

        // Cold-start run: seeds baseline with zero alerts emitted.
        var store1 = new JsonSeenMentionStore(seenFilePath, timeProvider);
        var tracker1 = new PullRequestChangeTracker(store1, new PullRequestMentionExtractor());
        Assert.False(tracker1.IsBaselineInitialized);

        var coldStartResult = tracker1.ProcessActivePullRequests([(pr, [initialThread])], TargetUserId, "https://dev.azure.com/contoso");
        Assert.True(coldStartResult.IsColdStartSeed);
        Assert.Empty(coldStartResult.NewMentions);
        Assert.Equal(1, coldStartResult.SeededMentionCount);
        Assert.True(tracker1.IsBaselineInitialized);

        // Repeat poll with identical thread: skipped via high-water mark, zero alerts.
        var repeatResult = tracker1.ProcessActivePullRequests([(pr, [initialThread])], TargetUserId, "https://dev.azure.com/contoso");
        Assert.False(repeatResult.IsColdStartSeed);
        Assert.Empty(repeatResult.NewMentions);
        Assert.Equal(1, repeatResult.ThreadsSkipped);

        // New comment arrives in same thread: emitted exactly once.
        var updatedThread = initialThread with
        {
            LastUpdatedDate = t2,
            Comments =
            [
                initialThread.Comments[0],
                CreatePrComment(2, 50, OtherUserId, $"New ping @<{TargetUserId}>", "text", t2)
            ]
        };

        var newMentionResult = tracker1.ProcessActivePullRequests([(pr, [updatedThread])], TargetUserId, "https://dev.azure.com/contoso");
        var emitted = Assert.Single(newMentionResult.NewMentions);
        Assert.Equal("pr:repo-1:42:thread:50:comment:2", emitted.MentionKey);

        // Simulate restart: new store & new tracker (in-memory high-water marks cleared, persisted JSON kept).
        var store2 = new JsonSeenMentionStore(seenFilePath, timeProvider);
        var tracker2 = new PullRequestChangeTracker(store2, new PullRequestMentionExtractor());
        Assert.True(tracker2.IsBaselineInitialized);

        // Re-polling all threads after restart emits zero alerts for already-seen comments.
        var postRestartResult = tracker2.ProcessActivePullRequests([(pr, [updatedThread])], TargetUserId, "https://dev.azure.com/contoso");
        Assert.False(postRestartResult.IsColdStartSeed);
        Assert.Empty(postRestartResult.NewMentions);

        // Third comment after restart emits once.
        var postRestartNewThread = updatedThread with
        {
            LastUpdatedDate = t3,
            Comments =
            [
                updatedThread.Comments[0],
                updatedThread.Comments[1],
                CreatePrComment(3, 50, OtherUserId, $"Follow up @<{TargetUserId}>", "text", t3)
            ]
        };

        var postRestartEmittedResult = tracker2.ProcessActivePullRequests([(pr, [postRestartNewThread])], TargetUserId, "https://dev.azure.com/contoso");
        var postRestartEmitted = Assert.Single(postRestartEmittedResult.NewMentions);
        Assert.Equal("pr:repo-1:42:thread:50:comment:3", postRestartEmitted.MentionKey);
    }

    [Fact]
    public async Task WorkItemMentionPoller_ColdStartSeedsZeroAlertsDeduplicatesAndPersistsAcrossRestart()
    {
        var seenFilePath = Path.Combine(_tempRoot, "wi-seen.json");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero));

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            Projects = ["Core"]
        });
        var identityService = new StubUserIdentityService(new AzdoUserIdentity(
            TargetUserId,
            "Target User",
            "target@contoso.com",
            "https://dev.azure.com/contoso",
            timeProvider.GetUtcNow()));

        var comment1 = new WorkItemComment
        {
            Id = 10,
            WorkItemId = 900,
            Text = "Initial seeded mention",
            AuthorId = OtherUserId.ToString("D"),
            AuthorDisplayName = "Alice",
            CreatedAt = timeProvider.GetUtcNow().AddMinutes(-10),
            Mentions = [new WorkItemCommentMention { TargetId = TargetUserId.ToString("D") }]
        };
        var comment2 = new WorkItemComment
        {
            Id = 11,
            WorkItemId = 900,
            Text = "Second poll new mention",
            AuthorId = OtherUserId.ToString("D"),
            AuthorDisplayName = "Alice",
            CreatedAt = timeProvider.GetUtcNow(),
            Mentions = [new WorkItemCommentMention { TargetId = TargetUserId.ToString("D") }]
        };
        var comment3 = new WorkItemComment
        {
            Id = 12,
            WorkItemId = 900,
            Text = "Post-restart new mention",
            AuthorId = OtherUserId.ToString("D"),
            AuthorDisplayName = "Alice",
            CreatedAt = timeProvider.GetUtcNow().AddMinutes(5),
            Mentions = [new WorkItemCommentMention { TargetId = TargetUserId.ToString("D") }]
        };

        var apiClient = new StubWorkItemApiClient
        {
            WorkItemIds = [900],
            Metadata =
            [
                new WorkItemMetadata
                {
                    Id = 900,
                    Title = "Investigate timeout",
                    WorkItemType = "Task",
                    TeamProject = "Core",
                    HtmlUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/900"
                }
            ],
            Comments = [comment1]
        };

        var detectedBatches = new List<IReadOnlyList<WorkItemMention>>();
        using (var poller1 = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            new JsonSeenMentionStore(seenFilePath, timeProvider),
            timeProvider,
            NullLogger<WorkItemMentionPoller>.Instance))
        {
            poller1.MentionsDetected += (_, e) => detectedBatches.Add(e.Mentions);

            // Poll 1: Cold-start seeding emits zero alerts.
            var seedResult = await poller1.PollOnceAsync();
            Assert.Equal(WorkItemPollOutcome.Seeded, seedResult.Outcome);
            Assert.True(seedResult.IsFirstRunSeed);
            Assert.Empty(seedResult.EmittedMentions);
            Assert.Empty(detectedBatches);

            // Poll 2: Repeat poll with no new comment emits zero alerts.
            var repeatResult = await poller1.PollOnceAsync();
            Assert.Equal(WorkItemPollOutcome.Succeeded, repeatResult.Outcome);
            Assert.Empty(repeatResult.EmittedMentions);
            Assert.Empty(detectedBatches);

            // Poll 3: New comment arrives and emits once.
            apiClient.Comments = [comment1, comment2];
            var newResult = await poller1.PollOnceAsync();
            Assert.Equal(WorkItemPollOutcome.Succeeded, newResult.Outcome);
            var emitted = Assert.Single(newResult.EmittedMentions);
            Assert.Equal("wi:900:comment:11", emitted.MentionKey);
            Assert.Single(detectedBatches);
        }

        // Simulate app restart with brand-new store & poller on the same JSON file.
        var restartedBatches = new List<IReadOnlyList<WorkItemMention>>();
        using var poller2 = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            new JsonSeenMentionStore(seenFilePath, timeProvider),
            timeProvider,
            NullLogger<WorkItemMentionPoller>.Instance);
        poller2.MentionsDetected += (_, e) => restartedBatches.Add(e.Mentions);

        // Poll 4 after restart: existing comments must NOT re-emit.
        var afterRestartRepeat = await poller2.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Succeeded, afterRestartRepeat.Outcome);
        Assert.Empty(afterRestartRepeat.EmittedMentions);
        Assert.Empty(restartedBatches);

        // Poll 5 after restart: brand-new comment emits once.
        apiClient.Comments = [comment1, comment2, comment3];
        var afterRestartNew = await poller2.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Succeeded, afterRestartNew.Outcome);
        var afterRestartEmitted = Assert.Single(afterRestartNew.EmittedMentions);
        Assert.Equal("wi:900:comment:12", afterRestartEmitted.MentionKey);
        Assert.Single(restartedBatches);
    }

    #endregion

    #region 3. az CLI token caching, near-expiry refresh, and error classification

    [Fact]
    public async Task CachingAzdoTokenProvider_CachesBeforeNearExpiryRefreshesWithinBufferCoalescesConcurrentAndInvalidates()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var callCount = 0;
        var singleFlightGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new StubAzdoTokenProvider(async ct =>
        {
            var currentCall = Interlocked.Increment(ref callCount);
            if (currentCall == 1)
            {
                firstCallEntered.TrySetResult();
                await singleFlightGate.Task.WaitAsync(ct);
                return new AccessTokenResult("token-1", start.AddMinutes(30));
            }

            return new AccessTokenResult($"token-{currentCall}", timeProvider.GetUtcNow().AddMinutes(45));
        });

        using var provider = new CachingAzdoTokenProvider(
            inner,
            timeProvider,
            refreshMargin: TimeSpan.FromMinutes(5),
            NullLogger<CachingAzdoTokenProvider>.Instance);

        // Concurrent cold-cache callers coalesce to a single acquisition.
        var concurrentTasks = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => provider.GetAccessTokenAsync()))
            .ToArray();

        await firstCallEntered.Task;
        Assert.Equal(1, Volatile.Read(ref callCount));
        singleFlightGate.SetResult();

        var concurrentResults = await Task.WhenAll(concurrentTasks);
        Assert.Equal(1, Volatile.Read(ref callCount));
        Assert.All(concurrentResults, r => Assert.Equal("token-1", r.AccessToken));

        // Just before near-expiry buffer (24m59s into 30m token with 5m buffer) returns cached token.
        timeProvider.Advance(TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(59));
        var stillCached = await provider.GetAccessTokenAsync();
        Assert.Equal("token-1", stillCached.AccessToken);
        Assert.Equal(1, Volatile.Read(ref callCount));

        // Reaching near-expiry buffer (25m00s) triggers proactive refresh.
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        var refreshed = await provider.GetAccessTokenAsync();
        Assert.Equal("token-2", refreshed.AccessToken);
        Assert.Equal(2, Volatile.Read(ref callCount));

        // Non-matching stale invalidation leaves cache intact.
        provider.Invalidate("token-1");
        var stillToken2 = await provider.GetAccessTokenAsync();
        Assert.Equal("token-2", stillToken2.AccessToken);
        Assert.Equal(2, Volatile.Read(ref callCount));

        // Explicit unconditional Invalidate() forces re-acquisition.
        provider.Invalidate();
        var afterInvalidate = await provider.GetAccessTokenAsync();
        Assert.Equal("token-3", afterInvalidate.AccessToken);
        Assert.Equal(3, Volatile.Read(ref callCount));
    }

    [Fact]
    public async Task AzureCliTokenProvider_UsesMockedProcessRunnerToParseTokensAndClassifyErrors()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var expUnix = now.AddHours(1).ToUnixTimeSeconds();
        var processRunner = new StubProcessRunner();
        var resolver = new StubAzCliExecutableResolver(@"C:\az\az.cmd");
        var provider = new AzureCliTokenProvider(
            processRunner,
            resolver,
            timeProvider,
            NullLogger<AzureCliTokenProvider>.Instance);

        processRunner.NextResult = new ProcessRunResult(
            ExitCode: 0,
            StandardOutput: $$"""{"accessToken":"cli-jwt-token","expires_on":{{expUnix}},"tokenType":"Bearer"}""",
            StandardError: string.Empty);

        var token = await provider.GetAccessTokenAsync();
        Assert.Equal("cli-jwt-token", token.AccessToken);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expUnix), token.ExpiresAtUtc);
        Assert.Equal(@"C:\az\az.cmd", processRunner.LastRequest?.FileName);

        // Non-zero exit code with AADSTS50076 maps to MfaOrSessionExpired.
        processRunner.NextResult = new ProcessRunResult(
            ExitCode: 1,
            StandardOutput: string.Empty,
            StandardError: "ERROR: AADSTS50076: Due to a configuration change made by your administrator, you must use multi-factor authentication. Please run 'az login'.");

        var mfaEx = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());
        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, mfaEx.FailureKind);

        // Missing executable maps to AzCliNotFound without launching process.
        var missingResolver = new StubAzCliExecutableResolver(null);
        var missingCliProvider = new AzureCliTokenProvider(
            processRunner,
            missingResolver,
            timeProvider,
            NullLogger<AzureCliTokenProvider>.Instance);

        var notFoundEx = await Assert.ThrowsAsync<AzdoAuthException>(() => missingCliProvider.GetAccessTokenAsync());
        Assert.Equal(AuthFailureKind.AzCliNotFound, notFoundEx.FailureKind);
    }

    [Theory]
    [InlineData("ERROR: AADSTS50076: Due to a configuration change made by your administrator, you must use multi-factor authentication. Please run 'az login'.", AuthFailureKind.MfaOrSessionExpired)]
    [InlineData("ERROR: AADSTS700082: The refresh token has expired due to inactivity. Run 'az login'.", AuthFailureKind.MfaOrSessionExpired)]
    [InlineData("ERROR: InteractionRequired: Interactive authentication is needed.", AuthFailureKind.MfaOrSessionExpired)]
    [InlineData("ERROR: Please run 'az login' to setup account.", AuthFailureKind.NotLoggedIn)]
    [InlineData("ERROR: You are not logged in. No subscription found.", AuthFailureKind.NotLoggedIn)]
    [InlineData("'az' is not recognized as an internal or external command, operable program or batch file.", AuthFailureKind.AzCliNotFound)]
    [InlineData("The system cannot find the file specified.", AuthFailureKind.AzCliNotFound)]
    [InlineData("HTTPSConnectionPool(host='login.microsoftonline.com', port=443): Read timed out.", AuthFailureKind.TransientError)]
    [InlineData("", AuthFailureKind.TransientError)]
    public void AzureCliErrorClassifier_ClassifiesRealisticCliStderrMessages(string stderr, AuthFailureKind expected)
    {
        Assert.Equal(expected, AzureCliErrorClassifier.Classify(stderr));
    }

    [Fact]
    public async Task AzdoAuthDelegatingHandler_AttachesBearerRetries401OnceTransitionsAuthRequiredAndSkips403And500()
    {
        var start = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var tokenIndex = 0;
        var innerProvider = new StubAzdoTokenProvider(_ =>
        {
            var next = Interlocked.Increment(ref tokenIndex);
            return Task.FromResult(new AccessTokenResult($"bearer-tok-{next}", start.AddHours(1)));
        });

        using var cachingProvider = new CachingAzdoTokenProvider(innerProvider, timeProvider);
        var tracker = new AuthStateTracker(timeProvider);
        var transitions = new List<AuthStateChangedEventArgs>();
        tracker.AuthStateChanged += (_, e) => transitions.Add(e);

        var httpMock = new StubHttpMessageHandler();
        using var authHandler = new AzdoAuthDelegatingHandler(
            cachingProvider,
            tracker,
            timeProvider,
            NullLogger<AzdoAuthDelegatingHandler>.Instance)
        {
            InnerHandler = httpMock
        };
        using var client = new HttpClient(authHandler);

        // 1) Initial 200 attaches Bearer token and marks Authenticated.
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var okResponse = await client.GetAsync("https://dev.azure.com/contoso/_apis/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
            Assert.Equal(AuthState.Authenticated, authHandler.CurrentAuthState);
            Assert.Equal("Bearer bearer-tok-1", httpMock.ObservedAuthHeaders[0]);
        }

        // 2) 401 -> refreshes token and retries once -> 200 OK.
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var recoveredResponse = await client.GetAsync("https://dev.azure.com/contoso/_apis/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, recoveredResponse.StatusCode);
            Assert.Equal("Bearer bearer-tok-1", httpMock.ObservedAuthHeaders[1]);
            Assert.Equal("Bearer bearer-tok-2", httpMock.ObservedAuthHeaders[2]);
            Assert.Equal(AuthState.Authenticated, authHandler.CurrentAuthState);
        }

        // 3) 403 and 500 do NOT trigger refresh or retry or AuthRequired transition.
        var callsBefore403And500 = httpMock.ObservedAuthHeaders.Count;
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        using (var forbidden = await client.GetAsync("https://dev.azure.com/contoso/_apis/forbidden"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        using (var serverError = await client.GetAsync("https://dev.azure.com/contoso/_apis/error"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, serverError.StatusCode);
        }

        Assert.Equal(callsBefore403And500 + 2, httpMock.ObservedAuthHeaders.Count);
        Assert.Equal(2, tokenIndex);
        Assert.Equal(AuthState.Authenticated, authHandler.CurrentAuthState);

        // 4) 401 followed by 401 on retry transitions to AuthRequired without a third HTTP attempt.
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        httpMock.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using (var doubleUnauthorized = await client.GetAsync("https://dev.azure.com/contoso/_apis/expired"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, doubleUnauthorized.StatusCode);
            Assert.Equal(AuthState.AuthRequired, authHandler.CurrentAuthState);
            Assert.Equal(AuthFailureKind.MfaOrSessionExpired, tracker.CurrentSnapshot.FailureKind);
            Assert.Equal(3, tokenIndex);
            Assert.Equal(callsBefore403And500 + 4, httpMock.ObservedAuthHeaders.Count);
        }

        Assert.Contains(transitions, t => t.CurrentState == AuthState.AuthRequired);
    }

    #endregion

    #region 4. Backoff and Retry-After edge cases

    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("45", 45.0)]
    [InlineData("300", 300.0)]
    [InlineData("1.5", 1.5)]
    [InlineData("0.25", 0.25)]
    public void RetryAfterParser_ParsesValidNumericDeltaSeconds(string rawValue, double expectedSeconds)
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);

        var parsed = RetryAfterParser.TryParse(rawValue, now, out var delay);

        Assert.True(parsed);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void RetryAfterParser_HandlesHttpDatesMaxDelayCappingHeadersAndInvalidValues()
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);

        // Future HTTP-date.
        var futureHeader = now.AddSeconds(90).ToString("R", CultureInfo.InvariantCulture);
        Assert.True(RetryAfterParser.TryParse(futureHeader, now, out var futureDelay));
        Assert.Equal(TimeSpan.FromSeconds(90), futureDelay);

        // Future HTTP-date capped by maxDelay.
        Assert.True(RetryAfterParser.TryParse(futureHeader, now, out var cappedDateDelay, maxDelay: TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(30), cappedDateDelay);

        // Large delta-seconds capped by maxDelay.
        Assert.True(RetryAfterParser.TryParse("300", now, out var cappedDeltaDelay, maxDelay: TimeSpan.FromMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(2), cappedDeltaDelay);

        // Past HTTP-date clamped to TimeSpan.Zero.
        var pastHeader = now.AddSeconds(-60).ToString("R", CultureInfo.InvariantCulture);
        Assert.True(RetryAfterParser.TryParse(pastHeader, now, out var pastDelay));
        Assert.Equal(TimeSpan.Zero, pastDelay);

        // HttpResponseHeaders overload with Delta and Date.
        using var responseWithDelta = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        responseWithDelta.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        Assert.True(RetryAfterParser.TryParse(responseWithDelta.Headers, now, out var headerDelta));
        Assert.Equal(TimeSpan.FromSeconds(12), headerDelta);

        // Invalid / garbage inputs return false and TimeSpan.Zero.
        string?[] invalidInputs = [null, "", "   ", "-5", "NaN", "Infinity", "-Infinity", "not-a-date", "abc123"];
        foreach (var invalid in invalidInputs)
        {
            Assert.False(RetryAfterParser.TryParse(invalid, now, out var invalidDelay));
            Assert.Equal(TimeSpan.Zero, invalidDelay);
        }
    }

    [Fact]
    public void PollingBackoffState_ExponentialProgressionJitterBoundsRetryAfterOverrideAndReset()
    {
        // Deterministic exponential progression without jitter: 5s -> 10s -> 20s -> 40s -> 80s -> 160s -> 300s (cap) -> 300s.
        var noJitter = new PollingBackoffState(jitterFactor: 0.0);
        double[] expectedSeconds = [5, 10, 20, 40, 80, 160, 300, 300];
        for (var i = 0; i < expectedSeconds.Length; i++)
        {
            var delay = noJitter.RecordFailure();
            Assert.Equal(TimeSpan.FromSeconds(expectedSeconds[i]), delay);
            Assert.Equal(i + 1, noJitter.ConsecutiveFailures);
            Assert.True(noJitter.IsDegraded);
            Assert.Equal(delay, noJitter.CurrentBackoffDelay);
        }

        // RecordSuccess resets degraded state and returns true; second call returns false.
        Assert.True(noJitter.RecordSuccess());
        Assert.False(noJitter.IsDegraded);
        Assert.Equal(0, noJitter.ConsecutiveFailures);
        Assert.Null(noJitter.CurrentBackoffDelay);
        Assert.False(noJitter.RecordSuccess());

        // After success, failure starts back at 5s.
        Assert.Equal(TimeSpan.FromSeconds(5), noJitter.RecordFailure());

        // Jitter lower bound (random = 0.0 -> 0.8x).
        var lowJitter = new PollingBackoffState(randomDoubleProvider: () => 0.0);
        Assert.Equal(TimeSpan.FromSeconds(4), lowJitter.RecordFailure());
        Assert.Equal(TimeSpan.FromSeconds(8), lowJitter.RecordFailure());

        // Jitter upper bound (random = 0.9999 -> ~1.2x, capped at 5m maxDelay).
        var highJitter = new PollingBackoffState(randomDoubleProvider: () => 0.9999);
        var firstHigh = highJitter.RecordFailure();
        Assert.True(firstHigh > TimeSpan.FromSeconds(5.9) && firstHigh <= TimeSpan.FromSeconds(6));

        for (var i = 0; i < 8; i++)
        {
            var d = highJitter.RecordFailure();
            Assert.True(d <= TimeSpan.FromMinutes(5));
        }

        // Retry-After override: 0s honored, negative clamped to 0s, >15m capped at DefaultMaxRetryAfterDelay (15m).
        Assert.Equal(TimeSpan.Zero, highJitter.RecordFailure(TimeSpan.Zero));
        Assert.Equal(TimeSpan.Zero, highJitter.RecordFailure(TimeSpan.FromSeconds(-10)));
        Assert.Equal(PollingBackoffState.DefaultMaxRetryAfterDelay, highJitter.RecordFailure(TimeSpan.FromMinutes(30)));

        // Reset() clears consecutive failures and current delay.
        highJitter.Reset();
        Assert.Equal(0, highJitter.ConsecutiveFailures);
        Assert.False(highJitter.IsDegraded);
        Assert.Null(highJitter.CurrentBackoffDelay);
        var afterReset = highJitter.RecordFailure();
        Assert.True(afterReset > TimeSpan.FromSeconds(5.9) && afterReset <= TimeSpan.FromSeconds(6));
    }

    [Fact]
    public void TransientFaultClassifier_ClassifiesHttpStatusNetworkTimeoutsCancellationAndAuthExceptions()
    {
        using var uncancelledCts = new CancellationTokenSource();
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        // Transient HTTP status codes.
        HttpStatusCode[] transientCodes =
        [
            HttpStatusCode.TooManyRequests,       // 429
            HttpStatusCode.InternalServerError,   // 500
            HttpStatusCode.BadGateway,            // 502
            HttpStatusCode.ServiceUnavailable,    // 503
            HttpStatusCode.GatewayTimeout,        // 504
            HttpStatusCode.RequestTimeout         // 408
        ];
        foreach (var status in transientCodes)
        {
            var ex = new HttpRequestException($"HTTP {(int)status}", null, status);
            Assert.True(TransientFaultClassifier.IsTransient(ex, uncancelledCts.Token));
        }

        // Network-level HttpRequestException without status code and timeouts.
        Assert.True(TransientFaultClassifier.IsTransient(new HttpRequestException("DNS failure"), uncancelledCts.Token));
        Assert.True(TransientFaultClassifier.IsTransient(new TimeoutException("Timed out"), uncancelledCts.Token));
        Assert.True(TransientFaultClassifier.IsTransient(new TaskCanceledException("HttpClient timeout"), uncancelledCts.Token));

        // Caller-cancelled TaskCanceledException is NOT transient.
        Assert.False(TransientFaultClassifier.IsTransient(new TaskCanceledException("Caller cancelled"), cancelledCts.Token));

        // Non-transient client/auth status codes.
        HttpStatusCode[] nonTransientCodes =
        [
            HttpStatusCode.BadRequest,   // 400
            HttpStatusCode.Unauthorized, // 401
            HttpStatusCode.Forbidden,    // 403
            HttpStatusCode.NotFound      // 404
        ];
        foreach (var status in nonTransientCodes)
        {
            var ex = new HttpRequestException($"HTTP {(int)status}", null, status);
            Assert.False(TransientFaultClassifier.IsTransient(ex, uncancelledCts.Token));
        }

        // AzdoAuthException is never transient regardless of failure kind.
        foreach (var kind in Enum.GetValues<AuthFailureKind>())
        {
            Assert.False(TransientFaultClassifier.IsTransient(new AzdoAuthException(kind, "auth failed"), uncancelledCts.Token));
        }

        Assert.False(TransientFaultClassifier.IsTransient(null, uncancelledCts.Token));
    }

    #endregion

    #region Deterministic Offline Test Helpers

    private static PullRequestInfo CreatePullRequest() => new()
    {
        PullRequestId = 42,
        RepositoryId = "repo-1",
        RepositoryName = "Backend Repo",
        ProjectName = "Core Project",
        Title = "Harden polling and auth"
    };

    private static PullRequestComment CreatePrComment(
        int id,
        int threadId,
        Guid authorId,
        string content,
        string commentType,
        DateTimeOffset publishedDate) => new()
    {
        Id = id,
        ThreadId = threadId,
        Content = content,
        CommentType = commentType,
        AuthorId = authorId.ToString("D"),
        AuthorDisplayName = "Reviewer",
        AuthorUniqueName = "reviewer@contoso.com",
        PublishedDate = publishedDate
    };

    private static MentionNotification CreateNotification(string id, DateTimeOffset mentionedAtUtc) => new()
    {
        Id = id,
        SourceKind = NotificationSourceKind.WorkItem,
        ItemId = 100,
        SourceLabel = "Bug",
        Title = "Sample item",
        Project = "Core",
        AuthorDisplayName = "Alice",
        Snippet = "Please take a look",
        DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/100",
        MentionedAtUtc = mentionedAtUtc
    };

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow.ToUniversalTime();

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class StubBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class SynchronousUiDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public void BeginInvoke(Action action) => action();
    }

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "in-memory-config.json";

        public AppConfig Current { get; } = current;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged
        {
            add { }
            remove { }
        }

        public AppConfig Load() => Current;

        public AppConfig Save(AppConfig config) => config;

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false)
            => ConfigValidationResult.Valid;
    }

    private sealed class StubUserIdentityService(AzdoUserIdentity identity) : IUserIdentityService
    {
        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default)
            => Task.FromResult(identity);

        public void Invalidate(string? organizationUrl = null)
        {
        }
    }

    private sealed class StubWorkItemApiClient : IWorkItemApiClient
    {
        public IReadOnlyList<int> WorkItemIds { get; set; } = [];

        public IReadOnlyList<WorkItemMetadata> Metadata { get; set; } = [];

        public IReadOnlyList<WorkItemComment> Comments { get; set; } = [];

        public Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
            string organizationUrl,
            string? project,
            CancellationToken cancellationToken = default)
            => Task.FromResult(WorkItemIds);

        public Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
            string organizationUrl,
            string? project,
            IEnumerable<int> workItemIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Metadata);

        public Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
            string organizationUrl,
            string project,
            int workItemId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Comments);
    }

    private sealed class StubAzdoTokenProvider(Func<CancellationToken, Task<AccessTokenResult>> factory) : IAzdoTokenProvider
    {
        public Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default)
            => factory(cancellationToken);
    }

    private sealed class StubAzCliExecutableResolver(string? executablePath) : IAzCliExecutableResolver
    {
        public string? ResolveExecutablePath() => executablePath;
    }

    private sealed class StubProcessRunner : IProcessRunner
    {
        public ProcessRunRequest? LastRequest { get; private set; }

        public ProcessRunResult NextResult { get; set; } = new(0, string.Empty, string.Empty);

        public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(NextResult);
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

        public List<string?> ObservedAuthHeaders { get; } = [];

        public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> factory) => _responses.Enqueue(factory);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ObservedAuthHeaders.Add(request.Headers.Authorization?.ToString());
            var factory = _responses.Dequeue();
            return Task.FromResult(factory(request));
        }
    }

    #endregion
}
