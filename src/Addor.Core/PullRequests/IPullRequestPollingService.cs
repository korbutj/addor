namespace Addor.Core.PullRequests;

/// <summary>
/// Represents the outcome of a single pull request mention polling cycle.
/// </summary>
public enum PullRequestPollOutcome
{
    /// <summary>
    /// Polling was skipped because the organization URL is not configured.
    /// </summary>
    SkippedUnconfigured,

    /// <summary>
    /// Polling was skipped because a previous polling cycle is already running.
    /// </summary>
    SkippedAlreadyRunning,

    /// <summary>
    /// Cold-start baseline seeding completed across all active pull requests without emitting alerts.
    /// </summary>
    Seeded,

    /// <summary>
    /// Polling completed across all active pull requests without per-pull-request failures.
    /// </summary>
    Succeeded,

    /// <summary>
    /// Polling completed, but one or more projects or pull requests failed during the cycle.
    /// </summary>
    PartialFailure,

    /// <summary>
    /// Polling failed before pull request thread evaluation could proceed.
    /// </summary>
    Failed,

    /// <summary>
    /// Polling was cancelled via the caller's <see cref="CancellationToken"/>.
    /// </summary>
    Cancelled
}

/// <summary>
/// Immutable summary of a single pull request mention polling cycle.
/// </summary>
public sealed record PullRequestPollResult
{
    /// <summary>
    /// Gets the overall outcome of the polling cycle.
    /// </summary>
    public required PullRequestPollOutcome Outcome { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the polling cycle started.
    /// </summary>
    public required DateTimeOffset StartedAtUtc { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the polling cycle completed.
    /// </summary>
    public required DateTimeOffset CompletedAtUtc { get; init; }

    /// <summary>
    /// Gets the elapsed duration of the polling cycle.
    /// </summary>
    public TimeSpan Duration => CompletedAtUtc - StartedAtUtc;

    /// <summary>
    /// Gets the number of active pull requests whose threads were successfully scanned.
    /// </summary>
    public int PullRequestsScanned { get; init; }

    /// <summary>
    /// Gets the total number of discussion threads passed to the mention extractor.
    /// </summary>
    public int ThreadsEvaluated { get; init; }

    /// <summary>
    /// Gets the total number of unchanged discussion threads skipped via high-water timestamp comparison.
    /// </summary>
    public int ThreadsSkipped { get; init; }

    /// <summary>
    /// Gets the total number of mentions discovered across evaluated threads during the cycle.
    /// </summary>
    public int MentionsDiscovered { get; init; }

    /// <summary>
    /// Gets the number of pull requests whose thread fetch or processing failed during the cycle.
    /// </summary>
    public int FailedPullRequests { get; init; }

    /// <summary>
    /// Gets the newly unseen pull request mentions emitted during the cycle.
    /// </summary>
    public IReadOnlyList<PullRequestMention> EmittedMentions { get; init; } = [];

    /// <summary>
    /// Gets the newly unseen pull request reviewer assignment alerts emitted during the cycle.
    /// </summary>
    public IReadOnlyList<PullRequestReviewerAlert> EmittedReviewerAlerts { get; init; } = [];

    /// <summary>
    /// Gets the newly unseen owned pull request comment alerts emitted during the cycle.
    /// </summary>
    public IReadOnlyList<OwnedPullRequestCommentAlert> EmittedOwnedPrCommentAlerts { get; init; } = [];

    /// <summary>
    /// Gets the error associated with a failed or partially failed cycle, if any.
    /// </summary>
    public Exception? Error { get; init; }

    /// <summary>
    /// Gets a value indicating whether this cycle completed a first-run baseline seed.
    /// </summary>
    public bool IsFirstRunSeed => Outcome == PullRequestPollOutcome.Seeded;
}

/// <summary>
/// Event arguments raised when newly unseen pull request mentions are detected.
/// </summary>
/// <param name="mentions">The newly detected pull request mentions.</param>
/// <param name="detectedAtUtc">The UTC timestamp when the mentions were detected.</param>
public sealed class PullRequestMentionsDetectedEventArgs(
    IReadOnlyList<PullRequestMention> mentions,
    DateTimeOffset detectedAtUtc) : EventArgs
{
    /// <summary>
    /// Gets the newly detected pull request mentions.
    /// </summary>
    public IReadOnlyList<PullRequestMention> Mentions { get; } = mentions;

    /// <summary>
    /// Gets the UTC timestamp when the mentions were detected.
    /// </summary>
    public DateTimeOffset DetectedAtUtc { get; } = detectedAtUtc;
}

/// <summary>
/// Event arguments raised when newly unseen pull request reviewer assignment alerts are detected.
/// </summary>
/// <param name="alerts">The newly detected pull request reviewer assignment alerts.</param>
/// <param name="detectedAtUtc">The UTC timestamp when the alerts were detected.</param>
public sealed class PullRequestReviewerAlertsDetectedEventArgs(
    IReadOnlyList<PullRequestReviewerAlert> alerts,
    DateTimeOffset detectedAtUtc) : EventArgs
{
    /// <summary>
    /// Gets the newly detected pull request reviewer assignment alerts.
    /// </summary>
    public IReadOnlyList<PullRequestReviewerAlert> Alerts { get; } = alerts;

    /// <summary>
    /// Gets the UTC timestamp when the alerts were detected.
    /// </summary>
    public DateTimeOffset DetectedAtUtc { get; } = detectedAtUtc;
}

/// <summary>
/// Event arguments raised when newly unseen owned pull request comment alerts are detected.
/// </summary>
/// <param name="alerts">The newly detected owned pull request comment alerts.</param>
/// <param name="detectedAtUtc">The UTC timestamp when the alerts were detected.</param>
public sealed class PullRequestOwnedCommentAlertsDetectedEventArgs(
    IReadOnlyList<OwnedPullRequestCommentAlert> alerts,
    DateTimeOffset detectedAtUtc) : EventArgs
{
    /// <summary>
    /// Gets the newly detected owned pull request comment alerts.
    /// </summary>
    public IReadOnlyList<OwnedPullRequestCommentAlert> Alerts { get; } = alerts;

    /// <summary>
    /// Gets the UTC timestamp when the alerts were detected.
    /// </summary>
    public DateTimeOffset DetectedAtUtc { get; } = detectedAtUtc;
}

/// <summary>
/// Event arguments raised whenever a pull request polling cycle completes.
/// </summary>
/// <param name="result">The completed polling cycle summary.</param>
public sealed class PullRequestPollCompletedEventArgs(PullRequestPollResult result) : EventArgs
{
    /// <summary>
    /// Gets the completed polling cycle summary.
    /// </summary>
    public PullRequestPollResult Result { get; } = result;
}

/// <summary>
/// Coordinates periodic and on-demand polling for Azure DevOps pull request comment mentions.
/// </summary>
public interface IPullRequestPollingService
{
    /// <summary>
    /// Gets a value indicating whether the periodic background polling loop is active.
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// Gets a value indicating whether a polling cycle is currently executing.
    /// </summary>
    bool IsPolling { get; }

    /// <summary>
    /// Occurs when newly unseen pull request mentions are detected outside of cold-start seeding.
    /// </summary>
    event EventHandler<PullRequestMentionsDetectedEventArgs>? MentionsDetected;

    /// <summary>
    /// Occurs when newly unseen pull request reviewer assignment alerts are detected outside of cold-start seeding.
    /// </summary>
    event EventHandler<PullRequestReviewerAlertsDetectedEventArgs>? ReviewerAlertsDetected;

    /// <summary>
    /// Occurs when newly unseen owned pull request comment alerts are detected outside of cold-start seeding.
    /// </summary>
    event EventHandler<PullRequestOwnedCommentAlertsDetectedEventArgs>? OwnedPrCommentAlertsDetected;

    /// <summary>
    /// Occurs whenever a polling cycle completes, including skipped, cancelled, and failed cycles.
    /// </summary>
    event EventHandler<PullRequestPollCompletedEventArgs>? PollCompleted;

    /// <summary>
    /// Executes a single pull request polling cycle on demand.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the polling cycle.</param>
    /// <returns>The summary of the completed polling cycle.</returns>
    Task<PullRequestPollResult> PollOnceAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the periodic pull request polling loop.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel starting the service.</param>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the periodic pull request polling loop gracefully.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel waiting for the active loop to stop.</param>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Resets transient failure backoff state and clears degraded health reporting for this poller.
    /// </summary>
    void ResetBackoff() { }

    /// <summary>
    /// Pauses scheduled polling and cancels any currently executing in-flight polling request.
    /// </summary>
    void SuspendPolling() { }

    /// <summary>
    /// Resets transient failure backoff, resumes scheduled polling, and optionally triggers an immediate catch-up poll.
    /// </summary>
    /// <param name="triggerImmediateCatchUp">True to trigger an immediate catch-up poll; false to wait the normal interval.</param>
    void ResumePolling(bool triggerImmediateCatchUp = true) { }
}
