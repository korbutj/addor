namespace Addor.Core.PullRequests;

/// <summary>
/// Represents the outcome of evaluating discussion threads for a single pull request.
/// </summary>
public sealed record PullRequestThreadEvaluationResult
{
    /// <summary>
    /// Gets the newly discovered, unseen mentions that should trigger user alerts.
    /// </summary>
    public IReadOnlyList<PullRequestMention> NewMentions { get; init; } = [];

    /// <summary>
    /// Gets the total number of mentions extracted from the evaluated threads.
    /// </summary>
    public int MentionsDiscovered { get; init; }

    /// <summary>
    /// Gets the number of mentions recorded as baseline entries during cold-start seeding.
    /// </summary>
    public int SeededMentionCount { get; init; }

    /// <summary>
    /// Gets the newly discovered, unseen non-self comments on an owned pull request that should trigger user alerts.
    /// </summary>
    public IReadOnlyList<OwnedPullRequestCommentAlert> NewOwnedPrCommentAlerts { get; init; } = [];

    /// <summary>
    /// Gets the total number of non-self comments extracted from evaluated threads on an owned pull request.
    /// </summary>
    public int OwnedPrCommentsDiscovered { get; init; }

    /// <summary>
    /// Gets the number of owned pull request comments recorded as baseline entries during cold-start seeding.
    /// </summary>
    public int SeededOwnedPrCommentCount { get; init; }

    /// <summary>
    /// Gets the number of threads passed to the mention extractor.
    /// </summary>
    public int ThreadsEvaluated { get; init; }

    /// <summary>
    /// Gets the number of unchanged threads skipped via high-water timestamp comparison.
    /// </summary>
    public int ThreadsSkipped { get; init; }

    /// <summary>
    /// Gets a value indicating whether this evaluation ran as part of a cold-start baseline seed.
    /// </summary>
    public bool IsColdStartSeed { get; init; }
}

/// <summary>
/// Represents the aggregated outcome of evaluating all active pull requests in a poll cycle.
/// </summary>
public sealed record PullRequestBatchEvaluationResult
{
    /// <summary>
    /// Gets all newly discovered, unseen mentions across the evaluated pull requests.
    /// </summary>
    public IReadOnlyList<PullRequestMention> NewMentions { get; init; } = [];

    /// <summary>
    /// Gets the total number of mentions extracted across all evaluated pull requests.
    /// </summary>
    public int MentionsDiscovered { get; init; }

    /// <summary>
    /// Gets the total number of mentions recorded as baseline entries during cold-start seeding.
    /// </summary>
    public int SeededMentionCount { get; init; }

    /// <summary>
    /// Gets all newly discovered, unseen non-self comments on owned pull requests across the evaluated batch.
    /// </summary>
    public IReadOnlyList<OwnedPullRequestCommentAlert> NewOwnedPrCommentAlerts { get; init; } = [];

    /// <summary>
    /// Gets the total number of non-self comments extracted on owned pull requests across all evaluated pull requests.
    /// </summary>
    public int OwnedPrCommentsDiscovered { get; init; }

    /// <summary>
    /// Gets the total number of owned pull request comments recorded as baseline entries during cold-start seeding.
    /// </summary>
    public int SeededOwnedPrCommentCount { get; init; }

    /// <summary>
    /// Gets the total number of threads passed to the mention extractor.
    /// </summary>
    public int ThreadsEvaluated { get; init; }

    /// <summary>
    /// Gets the total number of unchanged threads skipped via high-water timestamp comparison.
    /// </summary>
    public int ThreadsSkipped { get; init; }

    /// <summary>
    /// Gets a value indicating whether this batch ran as a cold-start baseline seed.
    /// </summary>
    public bool IsColdStartSeed { get; init; }
}

/// <summary>
/// Tracks pull request thread high-water timestamps and deduplicates discovered mentions
/// against a shared <see cref="WorkItems.ISeenMentionStore"/>.
/// </summary>
public interface IPullRequestChangeTracker
{
    /// <summary>
    /// Gets a value indicating whether the pull request cold-start baseline has been initialized.
    /// </summary>
    bool IsBaselineInitialized { get; }

    /// <summary>
    /// Gets a value indicating whether the owned pull request comments cold-start baseline has been initialized.
    /// </summary>
    bool IsOwnedCommentsBaselineInitialized { get; }

    /// <summary>
    /// Gets the highest recorded thread activity timestamp for the specified pull request, if tracked.
    /// </summary>
    /// <param name="repositoryId">The Git repository ID.</param>
    /// <param name="pullRequestId">The pull request ID.</param>
    /// <returns>The recorded high-water timestamp, or <see langword="null"/> if not tracked.</returns>
    DateTimeOffset? GetPullRequestHighWaterMark(string repositoryId, int pullRequestId);

    /// <summary>
    /// Evaluates discussion threads for a single pull request, skipping unchanged threads when appropriate
    /// and filtering or seeding mentions and owned-PR comments in the shared deduplication store.
    /// </summary>
    /// <param name="pullRequest">The pull request metadata.</param>
    /// <param name="threads">The discussion threads fetched for the pull request.</param>
    /// <param name="currentUserId">The signed-in user's Azure DevOps identity ID.</param>
    /// <param name="organizationUrl">The Azure DevOps organization URL or name.</param>
    /// <param name="isColdStartSeed">
    /// <see langword="true"/> to seed discovered mentions silently without emitting alerts; otherwise <see langword="false"/>.
    /// </param>
    /// <param name="alertOnOwnedPrComments">
    /// <see langword="true"/> to evaluate and emit non-self comment alerts on pull requests created by the current user;
    /// otherwise <see langword="false"/>.
    /// </param>
    /// <param name="isOwnedCommentsColdStartSeed">
    /// <see langword="true"/> to seed discovered owned-PR comments silently without emitting alerts; otherwise <see langword="false"/>.
    /// </param>
    /// <returns>The evaluation summary for the pull request.</returns>
    PullRequestThreadEvaluationResult ProcessPullRequestThreads(
        PullRequestInfo pullRequest,
        IReadOnlyList<PullRequestThread> threads,
        Guid currentUserId,
        string organizationUrl,
        bool isColdStartSeed,
        bool alertOnOwnedPrComments = false,
        bool isOwnedCommentsColdStartSeed = false);

    /// <summary>
    /// Evaluates a full batch of active pull requests, completing cold-start initialization if needed
    /// and pruning high-water marks for inactive pull requests.
    /// </summary>
    /// <param name="pullRequestsWithThreads">Active pull requests paired with their fetched threads.</param>
    /// <param name="currentUserId">The signed-in user's Azure DevOps identity ID.</param>
    /// <param name="organizationUrl">The Azure DevOps organization URL or name.</param>
    /// <param name="alertOnOwnedPrComments">
    /// <see langword="true"/> to evaluate and emit non-self comment alerts on pull requests created by the current user;
    /// otherwise <see langword="false"/>.
    /// </param>
    /// <returns>The aggregated batch evaluation result.</returns>
    PullRequestBatchEvaluationResult ProcessActivePullRequests(
        IReadOnlyList<(PullRequestInfo PullRequest, IReadOnlyList<PullRequestThread> Threads)> pullRequestsWithThreads,
        Guid currentUserId,
        string organizationUrl,
        bool alertOnOwnedPrComments = false);

    /// <summary>
    /// Evaluates active pull requests to detect reviewer assignments, re-additions, removals,
    /// and optional/required status changes for the current user, seeding baseline state on cold start
    /// or returning newly unseen alerts when enabled.
    /// </summary>
    /// <param name="activePullRequests">The currently active pull requests.</param>
    /// <param name="currentUserId">The signed-in user's Azure DevOps identity ID.</param>
    /// <param name="organizationUrl">The Azure DevOps organization URL or name.</param>
    /// <param name="isColdStartSeed">
    /// <see langword="true"/> to seed discovered reviewer assignments silently without emitting alerts; otherwise <see langword="false"/>.
    /// </param>
    /// <param name="alertEnabled">
    /// <see langword="true"/> when reviewer assignment/re-addition alerting is enabled; otherwise <see langword="false"/>.
    /// </param>
    /// <param name="alertOnRemovalOrStatusChange">
    /// <see langword="true"/> when reviewer removal and required/optional status-change alerting is enabled; otherwise <see langword="false"/>.
    /// </param>
    /// <returns>The newly unseen reviewer alerts to emit, or an empty list on cold start or when disabled.</returns>
    IReadOnlyList<PullRequestReviewerAlert> ProcessReviewerAssignments(
        IReadOnlyList<PullRequestInfo> activePullRequests,
        Guid currentUserId,
        string organizationUrl,
        bool isColdStartSeed,
        bool alertEnabled,
        bool alertOnRemovalOrStatusChange = false);

    /// <summary>
    /// Marks the pull request cold-start baseline as initialized in the shared seen-mention store.
    /// </summary>
    void CompleteBaselineSeed();

    /// <summary>
    /// Marks the owned pull request comments cold-start baseline as initialized in the shared seen-mention store.
    /// </summary>
    void CompleteOwnedCommentsBaselineSeed();

    /// <summary>
    /// Removes in-memory high-water marks for pull requests not present in <paramref name="activePullRequests"/>.
    /// </summary>
    /// <param name="activePullRequests">The currently active (repository ID, pull request ID) pairs.</param>
    void PruneInactivePullRequests(IEnumerable<(string RepositoryId, int PullRequestId)> activePullRequests);
}
