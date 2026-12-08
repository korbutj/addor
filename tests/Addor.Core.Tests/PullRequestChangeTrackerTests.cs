using System.IO;
using Addor.Core.PullRequests;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class PullRequestChangeTrackerTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("a1b2c3d4-e5f6-4789-abcd-ef0123456789");
    private static readonly Guid OtherUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const string OrgUrl = "https://dev.azure.com/contoso";
    private const string RepoId = "Repo-Guid-1";

    private readonly string _tempDir;
    private readonly string _stateFilePath;

    public PullRequestChangeTrackerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"addor-pr-tracker-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stateFilePath = Path.Combine(_tempDir, "seen-mentions.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ColdStart_SeedsExistingMentionsWithoutEmittingAlerts_AndMarksBaselineInitialized()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        var spyExtractor = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker = new PullRequestChangeTracker(store, spyExtractor);

        Assert.False(tracker.IsBaselineInitialized);

        var t1 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var pr = CreatePullRequest(42);
        var thread = CreateThread(
            pr,
            threadId: 10,
            publishedDate: t1,
            comments: [CreateComment(10, 100, $"Please review @<{CurrentUserId:D}>", t1)]);

        var singleResult = tracker.ProcessPullRequestThreads(pr, [thread], CurrentUserId, OrgUrl, isColdStartSeed: true);

        Assert.True(singleResult.IsColdStartSeed);
        Assert.Empty(singleResult.NewMentions);
        Assert.Equal(1, singleResult.MentionsDiscovered);
        Assert.Equal(1, singleResult.SeededMentionCount);
        Assert.Equal(1, singleResult.ThreadsEvaluated);
        Assert.Equal(0, singleResult.ThreadsSkipped);
        Assert.True(store.IsSeen(PullRequestMention.CreateMentionKey(RepoId, 42, 10, 100)));
        Assert.False(tracker.IsBaselineInitialized);

        tracker.CompleteBaselineSeed();

        Assert.True(tracker.IsBaselineInitialized);
        Assert.True(store.IsSeen(PullRequestChangeTracker.BaselineInitializedKey));
        Assert.Equal(t1, tracker.GetPullRequestHighWaterMark(RepoId, 42));
    }

    [Fact]
    public void ColdStart_ViaProcessActivePullRequests_WorksWhenWorkItemStoreAlreadyInitialized()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        const string workItemKey = "wi:9001:55";
        store.MarkSeen(workItemKey);
        Assert.True(store.IsInitialized);

        var spyExtractor = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker = new PullRequestChangeTracker(store, spyExtractor);

        Assert.False(tracker.IsBaselineInitialized);

        var t1 = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var pr1 = CreatePullRequest(1);
        var pr2 = CreatePullRequest(2);

        var batchResult = tracker.ProcessActivePullRequests(
            [
                (pr1, [CreateThread(pr1, 1, t1, [CreateComment(1, 11, $"CC @<{CurrentUserId:D}>", t1)])]),
                (pr2, [CreateThread(pr2, 2, t1, [CreateComment(2, 22, $"Ping @<{CurrentUserId:D}>", t1)])])
            ],
            CurrentUserId,
            OrgUrl);

        Assert.True(batchResult.IsColdStartSeed);
        Assert.Empty(batchResult.NewMentions);
        Assert.Equal(2, batchResult.MentionsDiscovered);
        Assert.Equal(2, batchResult.SeededMentionCount);
        Assert.Equal(2, batchResult.ThreadsEvaluated);
        Assert.Equal(0, batchResult.ThreadsSkipped);
        Assert.True(tracker.IsBaselineInitialized);
        Assert.True(store.IsSeen(workItemKey));
        Assert.True(store.IsSeen(PullRequestMention.CreateMentionKey(RepoId, 1, 1, 11)));
        Assert.True(store.IsSeen(PullRequestMention.CreateMentionKey(RepoId, 2, 2, 22)));
    }

    [Fact]
    public void DeduplicationPersistsAcrossRestarts_AndEmitsOnlyNewMentions()
    {
        var t1 = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var pr = CreatePullRequest(77);
        var initialThread = CreateThread(
            pr,
            threadId: 5,
            publishedDate: t1,
            comments: [CreateComment(5, 50, $"Initial mention @<{CurrentUserId:D}>", t1)]);

        // First process run: cold start seeds the initial mention.
        var store1 = new JsonSeenMentionStore(_stateFilePath);
        var tracker1 = new PullRequestChangeTracker(store1, new PullRequestMentionExtractor());
        var seedBatch = tracker1.ProcessActivePullRequests([(pr, [initialThread])], CurrentUserId, OrgUrl);
        Assert.True(seedBatch.IsColdStartSeed);
        Assert.Empty(seedBatch.NewMentions);

        // Simulated restart: fresh JsonSeenMentionStore and fresh PullRequestChangeTracker (empty in-memory high-water marks).
        var store2 = new JsonSeenMentionStore(_stateFilePath);
        var spyExtractor2 = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker2 = new PullRequestChangeTracker(store2, spyExtractor2);

        Assert.True(tracker2.IsBaselineInitialized);

        // Re-poll same threads: extractor runs (no in-memory HWM yet), but store deduplicates the seen mention.
        var replayBatch = tracker2.ProcessActivePullRequests([(pr, [initialThread])], CurrentUserId, OrgUrl);
        Assert.False(replayBatch.IsColdStartSeed);
        Assert.Empty(replayBatch.NewMentions);
        Assert.Equal(1, replayBatch.MentionsDiscovered);
        Assert.Equal(1, replayBatch.ThreadsEvaluated);
        Assert.Equal(0, replayBatch.ThreadsSkipped);

        // A new mention added after restart IS emitted once.
        var newThread = CreateThread(
            pr,
            threadId: 6,
            publishedDate: t2,
            comments: [CreateComment(6, 60, $"After restart @<{CurrentUserId:D}>", t2)]);

        var postRestartBatch = tracker2.ProcessActivePullRequests(
            [(pr, [initialThread, newThread])],
            CurrentUserId,
            OrgUrl);

        Assert.False(postRestartBatch.IsColdStartSeed);
        Assert.Equal(1, postRestartBatch.ThreadsSkipped);
        Assert.Equal(1, postRestartBatch.ThreadsEvaluated);
        var emitted = Assert.Single(postRestartBatch.NewMentions);
        Assert.Equal(PullRequestMention.CreateMentionKey(RepoId, 77, 6, 60), emitted.MentionKey);
    }

    [Fact]
    public void UnchangedThreads_AreSkippedWithoutCallingExtractor()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        var spyExtractor = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker = new PullRequestChangeTracker(store, spyExtractor);

        var t1 = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
        var pr = CreatePullRequest(15);
        var thread1 = CreateThread(pr, 1, t1, [CreateComment(1, 10, $"First @<{CurrentUserId:D}>", t1)]);
        var thread2 = CreateThread(pr, 2, t1, [CreateComment(2, 20, "No mention here", t1)]);

        // Cold start evaluates both threads (1 extractor call).
        var seedResult = tracker.ProcessActivePullRequests([(pr, [thread1, thread2])], CurrentUserId, OrgUrl);
        Assert.Equal(2, seedResult.ThreadsEvaluated);
        Assert.Equal(0, seedResult.ThreadsSkipped);
        Assert.Equal(1, spyExtractor.CallCount);

        // Second poll with identical timestamps skips both threads and never invokes extractor.
        var secondResult = tracker.ProcessActivePullRequests([(pr, [thread1, thread2])], CurrentUserId, OrgUrl);
        Assert.False(secondResult.IsColdStartSeed);
        Assert.Empty(secondResult.NewMentions);
        Assert.Equal(0, secondResult.MentionsDiscovered);
        Assert.Equal(0, secondResult.ThreadsEvaluated);
        Assert.Equal(2, secondResult.ThreadsSkipped);
        Assert.Equal(1, spyExtractor.CallCount);

        // Case-insensitive repository ID lookup for PR high-water mark.
        Assert.Equal(t1, tracker.GetPullRequestHighWaterMark("repo-guid-1", 15));
    }

    [Fact]
    public void NewCommentAddedToExistingThread_AdvancesTimestampAndEmitsNewMentionOnce()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        var spyExtractor = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker = new PullRequestChangeTracker(store, spyExtractor);

        var t1 = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(3);
        var pr = CreatePullRequest(24);
        var comment1 = CreateComment(9, 91, $"Initial @<{CurrentUserId:D}>", t1);

        // Cold start seeds comment 91.
        tracker.ProcessActivePullRequests(
            [(pr, [CreateThread(pr, 9, t1, [comment1])])],
            CurrentUserId,
            OrgUrl);

        // Reply comment 92 is added to thread 9 at t2.
        var comment2 = CreateComment(9, 92, $"Follow-up @<{CurrentUserId:D}>", t2);
        var updatedThread = CreateThread(
            pr,
            threadId: 9,
            publishedDate: t1,
            comments: [comment1, comment2],
            lastUpdatedDate: t2);

        var poll2 = tracker.ProcessActivePullRequests([(pr, [updatedThread])], CurrentUserId, OrgUrl);

        Assert.Equal(1, poll2.ThreadsEvaluated);
        Assert.Equal(0, poll2.ThreadsSkipped);
        Assert.Equal(2, poll2.MentionsDiscovered);
        var newMention = Assert.Single(poll2.NewMentions);
        Assert.Equal(PullRequestMention.CreateMentionKey(RepoId, 24, 9, 92), newMention.MentionKey);
        Assert.Equal(t2, tracker.GetPullRequestHighWaterMark(RepoId, 24));

        // Next poll with no further changes skips thread 9.
        var callsBeforePoll3 = spyExtractor.CallCount;
        var poll3 = tracker.ProcessActivePullRequests([(pr, [updatedThread])], CurrentUserId, OrgUrl);
        Assert.Equal(0, poll3.ThreadsEvaluated);
        Assert.Equal(1, poll3.ThreadsSkipped);
        Assert.Empty(poll3.NewMentions);
        Assert.Equal(callsBeforePoll3, spyExtractor.CallCount);
    }

    [Fact]
    public void EditedToMentionComment_IsDetectedOnceAndSubsequentEditsDoNotDuplicate()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        var spyExtractor = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker = new PullRequestChangeTracker(store, spyExtractor);

        var t1 = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(2);
        var t3 = t2.AddMinutes(2);
        var pr = CreatePullRequest(33);

        var originalComment = CreateComment(3, 301, "Looks good so far.", t1);
        var originalThread = CreateThread(pr, 3, t1, [originalComment]);

        // Poll 1 (cold start): comment has no mention -> not recorded in store, HWM = t1.
        var seedResult = tracker.ProcessActivePullRequests([(pr, [originalThread])], CurrentUserId, OrgUrl);
        Assert.Equal(0, seedResult.SeededMentionCount);
        Assert.False(store.IsSeen(PullRequestMention.CreateMentionKey(RepoId, 33, 3, 301)));

        // Poll 2 (unchanged): skipped.
        var unchangedResult = tracker.ProcessActivePullRequests([(pr, [originalThread])], CurrentUserId, OrgUrl);
        Assert.Equal(1, unchangedResult.ThreadsSkipped);
        Assert.Equal(1, spyExtractor.CallCount);

        // Comment is edited at t2 to add a mention of the current user.
        var editedWithMention = originalComment with
        {
            Content = $"Actually, please check @<{CurrentUserId:D}>",
            LastUpdatedDate = t2,
            LastContentUpdatedDate = t2
        };
        var threadAfterEdit1 = originalThread with
        {
            LastUpdatedDate = t2,
            Comments = [editedWithMention]
        };

        var edit1Result = tracker.ProcessActivePullRequests([(pr, [threadAfterEdit1])], CurrentUserId, OrgUrl);
        Assert.Equal(1, edit1Result.ThreadsEvaluated);
        Assert.Equal(0, edit1Result.ThreadsSkipped);
        var emitted = Assert.Single(edit1Result.NewMentions);
        Assert.Equal(PullRequestMention.CreateMentionKey(RepoId, 33, 3, 301), emitted.MentionKey);

        // Comment is edited again at t3 (timestamp advances again), still mentioning current user.
        var editedAgain = editedWithMention with
        {
            Content = $"Actually, please check ASAP @<{CurrentUserId:D}>",
            LastUpdatedDate = t3,
            LastContentUpdatedDate = t3
        };
        var threadAfterEdit2 = threadAfterEdit1 with
        {
            LastUpdatedDate = t3,
            Comments = [editedAgain]
        };

        var edit2Result = tracker.ProcessActivePullRequests([(pr, [threadAfterEdit2])], CurrentUserId, OrgUrl);
        Assert.Equal(1, edit2Result.ThreadsEvaluated);
        Assert.Equal(1, edit2Result.MentionsDiscovered);
        Assert.Empty(edit2Result.NewMentions);
        Assert.Equal(t3, tracker.GetPullRequestHighWaterMark(RepoId, 33));
    }

    [Fact]
    public void PruneInactivePullRequests_RemovesHighWaterMarksForClosedPullRequests()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        var spyExtractor = new CountingMentionExtractor(new PullRequestMentionExtractor());
        var tracker = new PullRequestChangeTracker(store, spyExtractor);

        var t1 = new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero);
        var pr1 = CreatePullRequest(101);
        var pr2 = CreatePullRequest(102);

        var thread1 = CreateThread(pr1, 1, t1, [CreateComment(1, 11, "PR 1 comment", t1)]);
        var thread2 = CreateThread(pr2, 2, t1, [CreateComment(2, 22, "PR 2 comment", t1)]);

        tracker.ProcessActivePullRequests([(pr1, [thread1]), (pr2, [thread2])], CurrentUserId, OrgUrl);

        Assert.Equal(t1, tracker.GetPullRequestHighWaterMark(RepoId, 101));
        Assert.Equal(t1, tracker.GetPullRequestHighWaterMark(RepoId, 102));

        // Prune PR 102 while keeping PR 101 active.
        tracker.PruneInactivePullRequests([("repo-guid-1", 101)]);

        Assert.Equal(t1, tracker.GetPullRequestHighWaterMark(RepoId, 101));
        Assert.Null(tracker.GetPullRequestHighWaterMark(RepoId, 102));

        // PR 101's thread is still skipped; if PR 102 reappears, its thread high-water mark was cleared so it is re-evaluated.
        var pr1Result = tracker.ProcessPullRequestThreads(pr1, [thread1], CurrentUserId, OrgUrl, isColdStartSeed: false);
        var pr2Result = tracker.ProcessPullRequestThreads(pr2, [thread2], CurrentUserId, OrgUrl, isColdStartSeed: false);

        Assert.Equal(1, pr1Result.ThreadsSkipped);
        Assert.Equal(0, pr1Result.ThreadsEvaluated);
        Assert.Equal(0, pr2Result.ThreadsSkipped);
        Assert.Equal(1, pr2Result.ThreadsEvaluated);

        // ProcessActivePullRequests also prunes omitted PRs automatically.
        tracker.ProcessActivePullRequests([(pr1, [thread1])], CurrentUserId, OrgUrl);
        Assert.Equal(t1, tracker.GetPullRequestHighWaterMark(RepoId, 101));
        Assert.Null(tracker.GetPullRequestHighWaterMark(RepoId, 102));
    }

    [Fact]
    public void ComputeThreadHighWaterTimestamp_ReturnsMaximumAcrossThreadAndCommentDates()
    {
        var t0 = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(1);
        var t2 = t0.AddMinutes(2);
        var t3 = t0.AddMinutes(3);
        var t4 = t0.AddMinutes(4);

        var pr = CreatePullRequest(5);
        var thread = new PullRequestThread
        {
            Id = 1,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            PublishedDate = t0,
            LastUpdatedDate = t2,
            Comments =
            [
                new PullRequestComment
                {
                    Id = 10,
                    ThreadId = 1,
                    PublishedDate = t1,
                    LastUpdatedDate = t3,
                    LastContentUpdatedDate = t4
                }
            ]
        };

        var max = PullRequestChangeTracker.ComputeThreadHighWaterTimestamp(thread);
        Assert.Equal(t4, max);
    }

    [Fact]
    public async Task ProcessPullRequestThreads_SupportsConcurrentCallsAcrossPullRequests()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());
        tracker.CompleteBaselineSeed();

        var baseTime = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var prs = Enumerable.Range(1, 20)
            .Select(i =>
            {
                var pr = CreatePullRequest(i);
                var ts = baseTime.AddSeconds(i);
                var thread = CreateThread(pr, i, ts, [CreateComment(i, i * 10, $"Ping @<{CurrentUserId:D}>", ts)]);
                return (pr, thread, ts);
            })
            .ToList();

        var results = await Task.WhenAll(prs.Select(item => Task.Run(() =>
            tracker.ProcessPullRequestThreads(
                item.pr,
                [item.thread],
                CurrentUserId,
                OrgUrl,
                isColdStartSeed: false))));

        Assert.All(results, r => Assert.Single(r.NewMentions));
        foreach (var item in prs)
        {
            Assert.Equal(item.ts, tracker.GetPullRequestHighWaterMark(RepoId, item.pr.PullRequestId));
        }
    }

    [Fact]
    public void OwnedPrComments_ColdStartAndDedicatedBaselineSeed_SilentlySeedsAndMarksOwnedBaseline()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        // Simulate an upgraded user whose mention baseline was already initialized,
        // while the owned-comments baseline has not yet been seeded.
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);

        var spyOwnedExtractor = new CountingOwnedCommentExtractor(new PullRequestOwnedCommentExtractor());
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor(), spyOwnedExtractor);

        Assert.True(tracker.IsBaselineInitialized);
        Assert.False(tracker.IsOwnedCommentsBaselineInitialized);

        var t1 = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var ownedPr = CreateOwnedPullRequest(101);
        var existingThread = CreateThread(
            ownedPr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, "Looks good overall", t1)]);

        // First poll after upgrade seeds existing owned-PR comments silently even when alertOnOwnedPrComments is true.
        var upgradeSeedBatch = tracker.ProcessActivePullRequests(
            [(ownedPr, [existingThread])],
            CurrentUserId,
            OrgUrl,
            alertOnOwnedPrComments: true);

        Assert.False(upgradeSeedBatch.IsColdStartSeed);
        Assert.Empty(upgradeSeedBatch.NewOwnedPrCommentAlerts);
        Assert.Equal(1, upgradeSeedBatch.OwnedPrCommentsDiscovered);
        Assert.Equal(1, upgradeSeedBatch.SeededOwnedPrCommentCount);
        Assert.True(tracker.IsOwnedCommentsBaselineInitialized);
        Assert.True(store.IsSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey));
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(RepoId, 101, 1, 10)));
        Assert.Equal(1, spyOwnedExtractor.CallCount);

        // Repeat poll with unchanged thread skips owned-comment extraction via independent HWM.
        var repeatBatch = tracker.ProcessActivePullRequests(
            [(ownedPr, [existingThread])],
            CurrentUserId,
            OrgUrl,
            alertOnOwnedPrComments: true);

        Assert.Empty(repeatBatch.NewOwnedPrCommentAlerts);
        Assert.Equal(0, repeatBatch.OwnedPrCommentsDiscovered);
        Assert.Equal(1, spyOwnedExtractor.CallCount);

        // New comment on a new thread emits an owned-PR comment alert.
        var newThread = CreateThread(
            ownedPr,
            threadId: 2,
            publishedDate: t2,
            comments: [CreateComment(2, 20, "Can you split this helper?", t2)]);

        var newCommentBatch = tracker.ProcessActivePullRequests(
            [(ownedPr, [existingThread, newThread])],
            CurrentUserId,
            OrgUrl,
            alertOnOwnedPrComments: true);

        var alert = Assert.Single(newCommentBatch.NewOwnedPrCommentAlerts);
        Assert.Equal(101, alert.PullRequestId);
        Assert.Equal(2, alert.ThreadId);
        Assert.Equal(20, alert.CommentId);
        Assert.Equal(1, newCommentBatch.OwnedPrCommentsDiscovered);
        Assert.Equal(0, newCommentBatch.SeededOwnedPrCommentCount);
        Assert.Equal(2, spyOwnedExtractor.CallCount);
    }

    [Fact]
    public void OwnedPrComments_SuppressesMentionDuplicates_BothSamePollAndPreviouslySeen()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        store.MarkSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey);

        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());
        var t1 = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var ownedPr = CreateOwnedPullRequest(102);

        // Poll 1 (feature off): mention is emitted and marked seen; thread mention HWM is recorded.
        var priorMentionThread = CreateThread(
            ownedPr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, $"FYI @<{CurrentUserId:D}>", t1)]);

        var poll1 = tracker.ProcessActivePullRequests(
            [(ownedPr, [priorMentionThread])],
            CurrentUserId,
            OrgUrl,
            alertOnOwnedPrComments: false);

        Assert.Single(poll1.NewMentions);
        Assert.Empty(poll1.NewOwnedPrCommentAlerts);
        Assert.Equal(0, poll1.OwnedPrCommentsDiscovered);

        // Poll 2 (feature on): thread 1 is skipped for mentions by mention HWM, NOT skipped for owned comments
        // because owned HWM wasn't recorded while disabled, yet suppressed because mentionKey is already seen.
        // Thread 2 has both a mention comment (suppressed from owned alerts) and a non-mention comment (emitted).
        var samePollThread = CreateThread(
            ownedPr,
            threadId: 2,
            publishedDate: t2,
            comments:
            [
                CreateComment(2, 20, $"Ping @<{CurrentUserId:D}>", t2),
                CreateComment(2, 21, "Plain review comment", t2.AddSeconds(10))
            ]);

        var poll2 = tracker.ProcessActivePullRequests(
            [(ownedPr, [priorMentionThread, samePollThread])],
            CurrentUserId,
            OrgUrl,
            alertOnOwnedPrComments: true);

        var mention = Assert.Single(poll2.NewMentions);
        Assert.Equal(2, mention.ThreadId);
        Assert.Equal(20, mention.CommentId);

        var ownedAlert = Assert.Single(poll2.NewOwnedPrCommentAlerts);
        Assert.Equal(2, ownedAlert.ThreadId);
        Assert.Equal(21, ownedAlert.CommentId);
        Assert.Equal(3, poll2.OwnedPrCommentsDiscovered);

        // Suppressed alerts are also marked seen in the shared store.
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(RepoId, 102, 1, 10)));
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(RepoId, 102, 2, 20)));
        Assert.True(store.IsSeen(OwnedPullRequestCommentAlert.CreateAlertKey(RepoId, 102, 2, 21)));
    }

    [Fact]
    public void OwnedPrComments_PrunesIndependentThreadHighWaterMarksForInactivePrs()
    {
        var store = new JsonSeenMentionStore(_stateFilePath);
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        store.MarkSeen(PullRequestChangeTracker.OwnedCommentsBaselineInitializedKey);

        var spyOwnedExtractor = new CountingOwnedCommentExtractor(new PullRequestOwnedCommentExtractor());
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor(), spyOwnedExtractor);

        var t1 = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var ownedPr = CreateOwnedPullRequest(103);
        var thread = CreateThread(
            ownedPr,
            threadId: 1,
            publishedDate: t1,
            comments: [CreateComment(1, 10, "Review comment", t1)]);

        var first = tracker.ProcessActivePullRequests([(ownedPr, [thread])], CurrentUserId, OrgUrl, alertOnOwnedPrComments: true);
        Assert.Single(first.NewOwnedPrCommentAlerts);
        Assert.Equal(1, spyOwnedExtractor.CallCount);

        // Same PR again: skipped via _ownedCommentThreadHighWaterMarks.
        var second = tracker.ProcessActivePullRequests([(ownedPr, [thread])], CurrentUserId, OrgUrl, alertOnOwnedPrComments: true);
        Assert.Empty(second.NewOwnedPrCommentAlerts);
        Assert.Equal(1, spyOwnedExtractor.CallCount);

        // Prune inactive PRs: owned thread HWM is removed.
        tracker.PruneInactivePullRequests([]);

        // Re-evaluating the PR runs the owned extractor again (deduplication still prevents duplicate alert).
        var third = tracker.ProcessActivePullRequests([(ownedPr, [thread])], CurrentUserId, OrgUrl, alertOnOwnedPrComments: true);
        Assert.Empty(third.NewOwnedPrCommentAlerts);
        Assert.Equal(2, spyOwnedExtractor.CallCount);
    }

    private static PullRequestInfo CreateOwnedPullRequest(int pullRequestId) =>
        new()
        {
            PullRequestId = pullRequestId,
            Title = $"PR #{pullRequestId}",
            RepositoryId = RepoId,
            RepositoryName = "Core Service",
            ProjectName = "Platform",
            Status = "active",
            CreatedById = CurrentUserId.ToString("D")
        };

    private static PullRequestInfo CreatePullRequest(int pullRequestId) =>
        new()
        {
            PullRequestId = pullRequestId,
            Title = $"PR #{pullRequestId}",
            RepositoryId = RepoId,
            RepositoryName = "Core Service",
            ProjectName = "Platform",
            Status = "active"
        };

    private static PullRequestThread CreateThread(
        PullRequestInfo pr,
        int threadId,
        DateTimeOffset publishedDate,
        IReadOnlyList<PullRequestComment> comments,
        DateTimeOffset? lastUpdatedDate = null) =>
        new()
        {
            Id = threadId,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            PublishedDate = publishedDate,
            LastUpdatedDate = lastUpdatedDate,
            Comments = comments
        };

    private static PullRequestComment CreateComment(
        int threadId,
        int commentId,
        string content,
        DateTimeOffset publishedDate,
        DateTimeOffset? lastUpdatedDate = null,
        DateTimeOffset? lastContentUpdatedDate = null) =>
        new()
        {
            Id = commentId,
            ThreadId = threadId,
            Content = content,
            CommentType = "text",
            AuthorId = OtherUserId.ToString("D"),
            AuthorDisplayName = "Reviewer",
            PublishedDate = publishedDate,
            LastUpdatedDate = lastUpdatedDate,
            LastContentUpdatedDate = lastContentUpdatedDate
        };

    private sealed class CountingMentionExtractor : IPullRequestMentionExtractor
    {
        private readonly IPullRequestMentionExtractor _inner;
        private int _callCount;

        public CountingMentionExtractor(IPullRequestMentionExtractor inner)
        {
            _inner = inner;
        }

        public int CallCount => Volatile.Read(ref _callCount);

        public bool ContainsUserMention(string? content, Guid currentUserId) =>
            _inner.ContainsUserMention(content, currentUserId);

        public IReadOnlyList<PullRequestMention> ExtractMentions(
            PullRequestInfo pullRequest,
            IEnumerable<PullRequestThread> threads,
            Guid currentUserId,
            string organizationUrl,
            int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength)
        {
            Interlocked.Increment(ref _callCount);
            return _inner.ExtractMentions(
                pullRequest,
                threads,
                currentUserId,
                organizationUrl,
                maxSnippetLength);
        }
    }

    private sealed class CountingOwnedCommentExtractor : IPullRequestOwnedCommentExtractor
    {
        private readonly IPullRequestOwnedCommentExtractor _inner;
        private int _callCount;

        public CountingOwnedCommentExtractor(IPullRequestOwnedCommentExtractor inner)
        {
            _inner = inner;
        }

        public int CallCount => Volatile.Read(ref _callCount);

        public bool IsOwnedPullRequest(PullRequestInfo pullRequest, Guid currentUserId) =>
            _inner.IsOwnedPullRequest(pullRequest, currentUserId);

        public IReadOnlyList<OwnedPullRequestCommentAlert> ExtractOwnedComments(
            PullRequestInfo pullRequest,
            IEnumerable<PullRequestThread> threads,
            Guid currentUserId,
            string organizationUrl,
            int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength)
        {
            Interlocked.Increment(ref _callCount);
            return _inner.ExtractOwnedComments(
                pullRequest,
                threads,
                currentUserId,
                organizationUrl,
                maxSnippetLength);
        }
    }
}
