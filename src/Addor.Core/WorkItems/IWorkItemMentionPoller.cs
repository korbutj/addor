namespace Addor.Core.WorkItems;

/// <summary>
/// Represents the outcome of a single work item mention polling cycle.
/// </summary>
public enum WorkItemPollOutcome
{
    SkippedUnconfigured,
    SkippedAlreadyRunning,
    Seeded,
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>
/// Immutable summary of a single work item mention polling cycle.
/// </summary>
public sealed record WorkItemPollResult
{
    public required WorkItemPollOutcome Outcome { get; init; }

    public required DateTimeOffset StartedAtUtc { get; init; }

    public required DateTimeOffset CompletedAtUtc { get; init; }

    public int WorkItemsScanned { get; init; }

    public int CommentsScanned { get; init; }

    public int MentionsDiscovered { get; init; }

    public IReadOnlyList<WorkItemMention> EmittedMentions { get; init; } = [];

    public IReadOnlyList<WorkItemAssignmentAlert> EmittedAssignmentAlerts { get; init; } = [];

    public Exception? Error { get; init; }

    public bool IsFirstRunSeed => Outcome == WorkItemPollOutcome.Seeded;
}

/// <summary>
/// Event arguments raised when newly unseen work item mentions are detected.
/// </summary>
public sealed class WorkItemMentionsDetectedEventArgs(
    IReadOnlyList<WorkItemMention> mentions,
    DateTimeOffset detectedAtUtc) : EventArgs
{
    public IReadOnlyList<WorkItemMention> Mentions { get; } = mentions;

    public DateTimeOffset DetectedAtUtc { get; } = detectedAtUtc;
}

/// <summary>
/// Event arguments raised when work item assignment or reassignment changes are detected.
/// </summary>
public sealed class WorkItemAssignmentAlertsDetectedEventArgs(
    IReadOnlyList<WorkItemAssignmentAlert> alerts,
    DateTimeOffset detectedAtUtc) : EventArgs
{
    public IReadOnlyList<WorkItemAssignmentAlert> Alerts { get; } = alerts;

    public DateTimeOffset DetectedAtUtc { get; } = detectedAtUtc;
}

/// <summary>
/// Event arguments raised whenever a work item polling cycle completes.
/// </summary>
public sealed class WorkItemPollCompletedEventArgs(WorkItemPollResult result) : EventArgs
{
    public WorkItemPollResult Result { get; } = result;
}

/// <summary>
/// Coordinates periodic and on-demand polling for Azure DevOps work item mentions.
/// </summary>
public interface IWorkItemMentionPoller
{
    bool IsRunning { get; }

    bool IsPolling { get; }

    event EventHandler<WorkItemMentionsDetectedEventArgs>? MentionsDetected;

    event EventHandler<WorkItemAssignmentAlertsDetectedEventArgs>? AssignmentAlertsDetected;

    event EventHandler<WorkItemPollCompletedEventArgs>? PollCompleted;

    Task<WorkItemPollResult> PollOnceAsync(CancellationToken cancellationToken = default);

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    void ResetBackoff() { }

    void SuspendPolling() { }

    void ResumePolling(bool triggerImmediateCatchUp = true) { }
}
