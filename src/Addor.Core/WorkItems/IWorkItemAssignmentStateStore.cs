using Addor.Core.Auth;

namespace Addor.Core.WorkItems;

/// <summary>
/// Persisted snapshot of a work item currently tracked as assigned to the user.
/// </summary>
public sealed record WorkItemAssignmentSnapshot
{
    public required int WorkItemId { get; init; }

    public int LastRevision { get; init; }

    public string Title { get; init; } = string.Empty;

    public string WorkItemType { get; init; } = string.Empty;

    public string Project { get; init; } = string.Empty;

    public string DeepLinkUrl { get; init; } = string.Empty;

    public DateTimeOffset? LastChangedDateUtc { get; init; }

    public DateTimeOffset LastSeenAtUtc { get; init; }
}

/// <summary>
/// Tracks work items assigned to the current user across polling cycles and detects assignment
/// and reassignment deltas with first-run silent seeding and persistence.
/// </summary>
public interface IWorkItemAssignmentStateStore
{
    bool IsInitialized { get; }

    int TrackedCount { get; }

    void Load();

    IReadOnlyCollection<int> GetTrackedWorkItemIds();

    bool TryGetSnapshot(int workItemId, out WorkItemAssignmentSnapshot? snapshot);

    /// <summary>
    /// Reconciles the current <c>@Me</c> work item set and any batch-verified missing work items
    /// against the persisted snapshot, returning newly detected assignment/reassignment alerts.
    /// On first run (when <see cref="IsInitialized"/> is <see langword="false"/>), seeds silently
    /// and returns an empty list.
    /// </summary>
    IReadOnlyList<WorkItemAssignmentAlert> Reconcile(
        IReadOnlyList<WorkItemMetadata> currentlyAssignedToMe,
        IReadOnlyList<WorkItemMetadata> verifiedMissingItems,
        AzdoUserIdentity currentUser,
        string? organizationUrl = null);
}
