using Addor.WorkItems;

namespace Addor.PullRequests;

/// <summary>
/// Thread-safe change tracker for Azure DevOps pull request discussion threads.
/// Combines in-memory per-thread and per-PR high-water timestamp tracking with persistent
/// mention deduplication via <see cref="ISeenMentionStore"/>.
/// </summary>
public sealed class PullRequestChangeTracker : IPullRequestChangeTracker
{
    /// <summary>
    /// Key stored in <see cref="ISeenMentionStore"/> to record that the PR cold-start baseline has completed.
    /// Kept separate from <see cref="ISeenMentionStore.IsInitialized"/> so PR polling seeds independently of work-item polling.
    /// </summary>
    public const string BaselineInitializedKey = "pr:__baseline_initialized__";

    /// <summary>
    /// Key stored in <see cref="ISeenMentionStore"/> to record that the owned-PR comments cold-start baseline has completed.
    /// Kept separate from <see cref="BaselineInitializedKey"/> so upgrades from older versions silently seed existing owned-PR comments once.
    /// </summary>
    public const string OwnedCommentsBaselineInitializedKey = "pr:owned-comments:__baseline_initialized__";

    private readonly ISeenMentionStore _seenMentionStore;
    private readonly IPullRequestMentionExtractor _mentionExtractor;
    private readonly IPullRequestOwnedCommentExtractor _ownedCommentExtractor;
    private readonly object _syncRoot = new();
    private readonly Dictionary<ThreadKey, DateTimeOffset> _threadHighWaterMarks = new();
    private readonly Dictionary<ThreadKey, DateTimeOffset> _ownedCommentThreadHighWaterMarks = new();
    private readonly Dictionary<PullRequestKey, DateTimeOffset> _prHighWaterMarks = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PullRequestChangeTracker"/> class.
    /// </summary>
    /// <param name="seenMentionStore">The shared persistent store for seen mention keys.</param>
    /// <param name="mentionExtractor">The mention extractor used to inspect evaluated threads.</param>
    /// <param name="ownedCommentExtractor">The extractor used to inspect comments on owned pull requests.</param>
    public PullRequestChangeTracker(
        ISeenMentionStore seenMentionStore,
        IPullRequestMentionExtractor mentionExtractor,
        IPullRequestOwnedCommentExtractor? ownedCommentExtractor = null)
    {
        _seenMentionStore = seenMentionStore ?? throw new ArgumentNullException(nameof(seenMentionStore));
        _mentionExtractor = mentionExtractor ?? throw new ArgumentNullException(nameof(mentionExtractor));
        _ownedCommentExtractor = ownedCommentExtractor ?? new PullRequestOwnedCommentExtractor();
    }

    /// <inheritdoc />
    public bool IsBaselineInitialized => _seenMentionStore.IsSeen(BaselineInitializedKey);

    /// <inheritdoc />
    public bool IsOwnedCommentsBaselineInitialized => _seenMentionStore.IsSeen(OwnedCommentsBaselineInitializedKey);

    /// <inheritdoc />
    public DateTimeOffset? GetPullRequestHighWaterMark(string repositoryId, int pullRequestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestId);

        var key = new PullRequestKey(repositoryId.Trim(), pullRequestId);
        lock (_syncRoot)
        {
            return _prHighWaterMarks.TryGetValue(key, out var timestamp) ? timestamp : null;
        }
    }

    /// <inheritdoc />
    public PullRequestThreadEvaluationResult ProcessPullRequestThreads(
        PullRequestInfo pullRequest,
        IReadOnlyList<PullRequestThread> threads,
        Guid currentUserId,
        string organizationUrl,
        bool isColdStartSeed,
        bool alertOnOwnedPrComments = false,
        bool isOwnedCommentsColdStartSeed = false)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        ArgumentNullException.ThrowIfNull(threads);
        ArgumentException.ThrowIfNullOrWhiteSpace(pullRequest.RepositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequest.PullRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationUrl);

        if (currentUserId == Guid.Empty)
        {
            throw new ArgumentException("Current user ID must be a non-empty GUID.", nameof(currentUserId));
        }

        var normalizedRepoId = pullRequest.RepositoryId.Trim();
        var prKey = new PullRequestKey(normalizedRepoId, pullRequest.PullRequestId);

        var shouldSeedOwnedComments = isColdStartSeed || isOwnedCommentsColdStartSeed;
        var isOwnedPr = _ownedCommentExtractor.IsOwnedPullRequest(pullRequest, currentUserId);
        var shouldEvaluateOwnedComments = isOwnedPr && (alertOnOwnedPrComments || shouldSeedOwnedComments);

        var threadsToEvaluate = new List<PullRequestThread>();
        var evaluatedTimestamps = new List<(ThreadKey Key, DateTimeOffset Timestamp)>();
        var ownedThreadsToEvaluate = shouldEvaluateOwnedComments ? new List<PullRequestThread>() : null;
        var evaluatedOwnedTimestamps = shouldEvaluateOwnedComments ? new List<(ThreadKey Key, DateTimeOffset Timestamp)>() : null;
        var threadsSkipped = 0;
        var maxPrTimestamp = DateTimeOffset.MinValue;

        lock (_syncRoot)
        {
            foreach (var thread in threads)
            {
                if (thread is null)
                {
                    continue;
                }

                var effectiveTimestamp = ComputeThreadHighWaterTimestamp(thread);
                if (effectiveTimestamp > maxPrTimestamp)
                {
                    maxPrTimestamp = effectiveTimestamp;
                }

                ThreadKey? threadKey = thread.Id > 0
                    ? new ThreadKey(normalizedRepoId, pullRequest.PullRequestId, thread.Id)
                    : null;

                if (ShouldEvaluateThread(threadKey, effectiveTimestamp, isColdStartSeed, _threadHighWaterMarks, evaluatedTimestamps))
                {
                    threadsToEvaluate.Add(thread);
                }
                else
                {
                    threadsSkipped++;
                }

                if (shouldEvaluateOwnedComments &&
                    ShouldEvaluateThread(threadKey, effectiveTimestamp, shouldSeedOwnedComments, _ownedCommentThreadHighWaterMarks, evaluatedOwnedTimestamps!))
                {
                    ownedThreadsToEvaluate!.Add(thread);
                }
            }
        }

        IReadOnlyList<PullRequestMention> discovered = threadsToEvaluate.Count > 0
            ? _mentionExtractor.ExtractMentions(pullRequest, threadsToEvaluate, currentUserId, organizationUrl)
            : [];

        IReadOnlyList<PullRequestMention> newMentions = [];
        var seededMentionCount = 0;

        if (isColdStartSeed)
        {
            if (discovered.Count > 0)
            {
                _seenMentionStore.MarkSeen(discovered.Select(m => m.MentionKey));
            }

            seededMentionCount = discovered.Count;
        }
        else if (discovered.Count > 0)
        {
            var unseenKeys = _seenMentionStore.FilterUnseen(discovered.Select(m => m.MentionKey));
            if (unseenKeys.Count > 0)
            {
                var unseenSet = new HashSet<string>(unseenKeys, StringComparer.OrdinalIgnoreCase);
                var filtered = new List<PullRequestMention>(unseenKeys.Count);

                foreach (var mention in discovered)
                {
                    if (unseenSet.Remove(mention.MentionKey))
                    {
                        filtered.Add(mention);
                    }
                }

                if (filtered.Count > 0)
                {
                    _seenMentionStore.MarkSeen(filtered.Select(m => m.MentionKey));
                    newMentions = filtered;
                }
            }
        }

        var (newOwnedAlerts, ownedCommentsDiscovered, seededOwnedCount) = EvaluateOwnedComments(
            pullRequest,
            currentUserId,
            organizationUrl,
            shouldEvaluateOwnedComments,
            shouldSeedOwnedComments,
            ownedThreadsToEvaluate,
            discovered);

        lock (_syncRoot)
        {
            AdvanceThreadHighWaterMarks(_threadHighWaterMarks, evaluatedTimestamps);

            if (evaluatedOwnedTimestamps is not null)
            {
                AdvanceThreadHighWaterMarks(_ownedCommentThreadHighWaterMarks, evaluatedOwnedTimestamps);
            }

            if (maxPrTimestamp > DateTimeOffset.MinValue &&
                (!_prHighWaterMarks.TryGetValue(prKey, out var existingPr) || maxPrTimestamp > existingPr))
            {
                _prHighWaterMarks[prKey] = maxPrTimestamp;
            }
        }

        return new PullRequestThreadEvaluationResult
        {
            NewMentions = newMentions,
            MentionsDiscovered = discovered.Count,
            SeededMentionCount = seededMentionCount,
            NewOwnedPrCommentAlerts = newOwnedAlerts,
            OwnedPrCommentsDiscovered = ownedCommentsDiscovered,
            SeededOwnedPrCommentCount = seededOwnedCount,
            ThreadsEvaluated = threadsToEvaluate.Count,
            ThreadsSkipped = threadsSkipped,
            IsColdStartSeed = isColdStartSeed
        };
    }

    /// <inheritdoc />
    public PullRequestBatchEvaluationResult ProcessActivePullRequests(
        IReadOnlyList<(PullRequestInfo PullRequest, IReadOnlyList<PullRequestThread> Threads)> pullRequestsWithThreads,
        Guid currentUserId,
        string organizationUrl,
        bool alertOnOwnedPrComments = false)
    {
        ArgumentNullException.ThrowIfNull(pullRequestsWithThreads);
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationUrl);

        if (currentUserId == Guid.Empty)
        {
            throw new ArgumentException("Current user ID must be a non-empty GUID.", nameof(currentUserId));
        }

        var isColdStart = !IsBaselineInitialized;
        var isOwnedCommentsColdStart = !IsOwnedCommentsBaselineInitialized;
        var allNewMentions = new List<PullRequestMention>();
        var allNewOwnedAlerts = new List<OwnedPullRequestCommentAlert>();
        var activePrs = new List<(string RepositoryId, int PullRequestId)>(pullRequestsWithThreads.Count);
        var totalDiscovered = 0;
        var totalSeeded = 0;
        var totalOwnedDiscovered = 0;
        var totalOwnedSeeded = 0;
        var totalEvaluated = 0;
        var totalSkipped = 0;

        foreach (var (pullRequest, threads) in pullRequestsWithThreads)
        {
            var prResult = ProcessPullRequestThreads(
                pullRequest,
                threads,
                currentUserId,
                organizationUrl,
                isColdStart,
                alertOnOwnedPrComments,
                isOwnedCommentsColdStart);

            if (prResult.NewMentions.Count > 0)
            {
                allNewMentions.AddRange(prResult.NewMentions);
            }

            if (prResult.NewOwnedPrCommentAlerts.Count > 0)
            {
                allNewOwnedAlerts.AddRange(prResult.NewOwnedPrCommentAlerts);
            }

            totalDiscovered += prResult.MentionsDiscovered;
            totalSeeded += prResult.SeededMentionCount;
            totalOwnedDiscovered += prResult.OwnedPrCommentsDiscovered;
            totalOwnedSeeded += prResult.SeededOwnedPrCommentCount;
            totalEvaluated += prResult.ThreadsEvaluated;
            totalSkipped += prResult.ThreadsSkipped;
            activePrs.Add((pullRequest.RepositoryId, pullRequest.PullRequestId));
        }

        if (isColdStart)
        {
            CompleteBaselineSeed();
        }

        if (isOwnedCommentsColdStart)
        {
            CompleteOwnedCommentsBaselineSeed();
        }

        PruneInactivePullRequests(activePrs);

        return new PullRequestBatchEvaluationResult
        {
            NewMentions = allNewMentions,
            MentionsDiscovered = totalDiscovered,
            SeededMentionCount = totalSeeded,
            NewOwnedPrCommentAlerts = allNewOwnedAlerts,
            OwnedPrCommentsDiscovered = totalOwnedDiscovered,
            SeededOwnedPrCommentCount = totalOwnedSeeded,
            ThreadsEvaluated = totalEvaluated,
            ThreadsSkipped = totalSkipped,
            IsColdStartSeed = isColdStart
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<PullRequestReviewerAlert> ProcessReviewerAssignments(
        IReadOnlyList<PullRequestInfo> activePullRequests,
        Guid currentUserId,
        string organizationUrl,
        bool isColdStartSeed,
        bool alertEnabled)
    {
        ArgumentNullException.ThrowIfNull(activePullRequests);
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationUrl);

        if (currentUserId == Guid.Empty)
        {
            throw new ArgumentException("Current user ID must be a non-empty GUID.", nameof(currentUserId));
        }

        if (!alertEnabled && !isColdStartSeed)
        {
            return [];
        }

        var discoveredAlerts = new List<PullRequestReviewerAlert>();
        var seenAlertKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pr in activePullRequests)
        {
            if (pr is null || pr.PullRequestId <= 0 || string.IsNullOrWhiteSpace(pr.RepositoryId) || pr.Reviewers is null)
            {
                continue;
            }

            PullRequestReviewer? matchedReviewer = null;
            foreach (var reviewer in pr.Reviewers)
            {
                if (reviewer is null || string.IsNullOrWhiteSpace(reviewer.Id))
                {
                    continue;
                }

                if (Guid.TryParse(reviewer.Id, out var reviewerId) && reviewerId == currentUserId)
                {
                    matchedReviewer = reviewer;
                    break;
                }
            }

            if (matchedReviewer is null)
            {
                continue;
            }

            var normalizedRepoId = pr.RepositoryId.Trim();
            var alertKey = PullRequestReviewerAlert.CreateReviewerAlertKey(normalizedRepoId, pr.PullRequestId, currentUserId);
            if (!seenAlertKeys.Add(alertKey))
            {
                continue;
            }

            discoveredAlerts.Add(new PullRequestReviewerAlert
            {
                AlertKey = alertKey,
                PullRequestId = pr.PullRequestId,
                RepositoryId = normalizedRepoId,
                RepositoryName = pr.RepositoryName?.Trim() ?? string.Empty,
                ProjectName = pr.ProjectName?.Trim() ?? string.Empty,
                PullRequestTitle = pr.Title?.Trim() ?? string.Empty,
                CreatorDisplayName = string.IsNullOrWhiteSpace(pr.CreatedByDisplayName)
                    ? "Unknown"
                    : pr.CreatedByDisplayName.Trim(),
                CreatorUniqueName = string.IsNullOrWhiteSpace(pr.CreatedByUniqueName)
                    ? null
                    : pr.CreatedByUniqueName.Trim(),
                PullRequestCreatedAt = pr.CreationDate,
                IsRequiredReviewer = matchedReviewer.IsRequired,
                DeepLinkUrl = PullRequestMentionExtractor.FormatPullRequestDeepLink(organizationUrl, pr)
            });
        }

        if (discoveredAlerts.Count == 0)
        {
            return [];
        }

        if (isColdStartSeed)
        {
            _seenMentionStore.MarkSeen(discoveredAlerts.Select(a => a.AlertKey));
            return [];
        }

        var unseenKeys = _seenMentionStore.FilterUnseen(discoveredAlerts.Select(a => a.AlertKey));
        if (unseenKeys.Count == 0)
        {
            return [];
        }

        var unseenSet = new HashSet<string>(unseenKeys, StringComparer.OrdinalIgnoreCase);
        var newAlerts = new List<PullRequestReviewerAlert>(unseenKeys.Count);

        foreach (var alert in discoveredAlerts)
        {
            if (unseenSet.Remove(alert.AlertKey))
            {
                newAlerts.Add(alert);
            }
        }

        if (newAlerts.Count > 0)
        {
            _seenMentionStore.MarkSeen(newAlerts.Select(a => a.AlertKey));
        }

        return newAlerts;
    }

    /// <inheritdoc />
    public void CompleteBaselineSeed()
    {
        _seenMentionStore.MarkSeen(BaselineInitializedKey);
    }

    /// <inheritdoc />
    public void CompleteOwnedCommentsBaselineSeed()
    {
        _seenMentionStore.MarkSeen(OwnedCommentsBaselineInitializedKey);
    }

    /// <inheritdoc />
    public void PruneInactivePullRequests(IEnumerable<(string RepositoryId, int PullRequestId)> activePullRequests)
    {
        ArgumentNullException.ThrowIfNull(activePullRequests);

        var activeSet = new HashSet<PullRequestKey>();
        foreach (var (repositoryId, pullRequestId) in activePullRequests)
        {
            if (string.IsNullOrWhiteSpace(repositoryId) || pullRequestId <= 0)
            {
                continue;
            }

            activeSet.Add(new PullRequestKey(repositoryId.Trim(), pullRequestId));
        }

        lock (_syncRoot)
        {
            if (_prHighWaterMarks.Count > 0)
            {
                var inactivePrKeys = _prHighWaterMarks.Keys
                    .Where(key => !activeSet.Contains(key))
                    .ToList();

                foreach (var key in inactivePrKeys)
                {
                    _prHighWaterMarks.Remove(key);
                }
            }

            PruneThreadHighWaterMarks(_threadHighWaterMarks, activeSet);
            PruneThreadHighWaterMarks(_ownedCommentThreadHighWaterMarks, activeSet);
        }
    }

    /// <summary>
    /// Computes the effective high-water timestamp for a pull request discussion thread as the maximum of
    /// the thread's published/updated dates and all non-null comments' published/updated/content-updated dates.
    /// </summary>
    /// <param name="thread">The pull request thread to inspect.</param>
    /// <returns>The maximum timestamp found on the thread or its comments.</returns>
    public static DateTimeOffset ComputeThreadHighWaterTimestamp(PullRequestThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);

        var max = thread.PublishedDate;

        if (thread.LastUpdatedDate is { } threadUpdated && threadUpdated > max)
        {
            max = threadUpdated;
        }

        if (thread.Comments is not null)
        {
            foreach (var comment in thread.Comments)
            {
                if (comment is null)
                {
                    continue;
                }

                if (comment.PublishedDate > max)
                {
                    max = comment.PublishedDate;
                }

                if (comment.LastUpdatedDate is { } commentUpdated && commentUpdated > max)
                {
                    max = commentUpdated;
                }

                if (comment.LastContentUpdatedDate is { } contentUpdated && contentUpdated > max)
                {
                    max = contentUpdated;
                }
            }
        }

        return max;
    }

    private (IReadOnlyList<OwnedPullRequestCommentAlert> NewAlerts, int DiscoveredCount, int SeededCount) EvaluateOwnedComments(
        PullRequestInfo pullRequest,
        Guid currentUserId,
        string organizationUrl,
        bool shouldEvaluateOwnedComments,
        bool shouldSeedOwnedComments,
        List<PullRequestThread>? ownedThreadsToEvaluate,
        IReadOnlyList<PullRequestMention> discoveredMentions)
    {
        if (!shouldEvaluateOwnedComments || ownedThreadsToEvaluate is null)
        {
            return ([], 0, 0);
        }

        IReadOnlyList<OwnedPullRequestCommentAlert> discoveredOwned = ownedThreadsToEvaluate.Count > 0
            ? _ownedCommentExtractor.ExtractOwnedComments(pullRequest, ownedThreadsToEvaluate, currentUserId, organizationUrl)
            : [];

        if (shouldSeedOwnedComments)
        {
            if (discoveredOwned.Count > 0)
            {
                _seenMentionStore.MarkSeen(discoveredOwned.Select(a => a.AlertKey));
            }

            return ([], discoveredOwned.Count, discoveredOwned.Count);
        }

        if (discoveredOwned.Count == 0)
        {
            return ([], 0, 0);
        }

        var discoveredMentionKeys = new HashSet<string>(
            discoveredMentions.Select(m => m.MentionKey),
            StringComparer.OrdinalIgnoreCase);

        var suppressedOwnedKeys = new List<string>();
        var candidateOwnedAlerts = new List<OwnedPullRequestCommentAlert>(discoveredOwned.Count);

        foreach (var alert in discoveredOwned)
        {
            var mentionKey = PullRequestMention.CreateMentionKey(
                alert.RepositoryId,
                alert.PullRequestId,
                alert.ThreadId,
                alert.CommentId);

            if (discoveredMentionKeys.Contains(mentionKey) || _seenMentionStore.IsSeen(mentionKey))
            {
                suppressedOwnedKeys.Add(alert.AlertKey);
            }
            else
            {
                candidateOwnedAlerts.Add(alert);
            }
        }

        if (suppressedOwnedKeys.Count > 0)
        {
            _seenMentionStore.MarkSeen(suppressedOwnedKeys);
        }

        IReadOnlyList<OwnedPullRequestCommentAlert> newOwnedAlerts = [];
        if (candidateOwnedAlerts.Count > 0)
        {
            var unseenKeys = _seenMentionStore.FilterUnseen(candidateOwnedAlerts.Select(a => a.AlertKey));
            if (unseenKeys.Count > 0)
            {
                var unseenSet = new HashSet<string>(unseenKeys, StringComparer.OrdinalIgnoreCase);
                var filtered = new List<OwnedPullRequestCommentAlert>(unseenKeys.Count);

                foreach (var alert in candidateOwnedAlerts)
                {
                    if (unseenSet.Remove(alert.AlertKey))
                    {
                        filtered.Add(alert);
                    }
                }

                if (filtered.Count > 0)
                {
                    _seenMentionStore.MarkSeen(filtered.Select(a => a.AlertKey));
                    newOwnedAlerts = filtered;
                }
            }
        }

        return (newOwnedAlerts, discoveredOwned.Count, 0);
    }

    private static bool ShouldEvaluateThread(
        ThreadKey? threadKey,
        DateTimeOffset effectiveTimestamp,
        bool isSeed,
        Dictionary<ThreadKey, DateTimeOffset> highWaterMarks,
        List<(ThreadKey Key, DateTimeOffset Timestamp)> evaluatedTimestamps)
    {
        if (threadKey is { } key)
        {
            if (!isSeed &&
                effectiveTimestamp > DateTimeOffset.MinValue &&
                highWaterMarks.TryGetValue(key, out var recordedTimestamp) &&
                effectiveTimestamp <= recordedTimestamp)
            {
                return false;
            }

            if (effectiveTimestamp > DateTimeOffset.MinValue)
            {
                evaluatedTimestamps.Add((key, effectiveTimestamp));
            }
        }

        return true;
    }

    private static void AdvanceThreadHighWaterMarks(
        Dictionary<ThreadKey, DateTimeOffset> highWaterMarks,
        List<(ThreadKey Key, DateTimeOffset Timestamp)> evaluatedTimestamps)
    {
        foreach (var (threadKey, timestamp) in evaluatedTimestamps)
        {
            if (!highWaterMarks.TryGetValue(threadKey, out var existing) || timestamp > existing)
            {
                highWaterMarks[threadKey] = timestamp;
            }
        }
    }

    private static void PruneThreadHighWaterMarks(
        Dictionary<ThreadKey, DateTimeOffset> highWaterMarks,
        HashSet<PullRequestKey> activeSet)
    {
        if (highWaterMarks.Count == 0)
        {
            return;
        }

        var inactiveKeys = highWaterMarks.Keys
            .Where(key => !activeSet.Contains(new PullRequestKey(key.RepositoryId, key.PullRequestId)))
            .ToList();

        foreach (var key in inactiveKeys)
        {
            highWaterMarks.Remove(key);
        }
    }

    private readonly record struct PullRequestKey(string RepositoryId, int PullRequestId)
    {
        public bool Equals(PullRequestKey other) =>
            PullRequestId == other.PullRequestId &&
            string.Equals(RepositoryId, other.RepositoryId, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(RepositoryId),
                PullRequestId);
    }

    private readonly record struct ThreadKey(string RepositoryId, int PullRequestId, int ThreadId)
    {
        public bool Equals(ThreadKey other) =>
            PullRequestId == other.PullRequestId &&
            ThreadId == other.ThreadId &&
            string.Equals(RepositoryId, other.RepositoryId, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(RepositoryId),
                PullRequestId,
                ThreadId);
    }
}
