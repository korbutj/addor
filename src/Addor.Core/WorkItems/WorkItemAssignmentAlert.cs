namespace Addor.Core.WorkItems;

/// <summary>
/// Describes the type of assignment transition detected for an Azure DevOps work item.
/// </summary>
public enum WorkItemAssignmentChangeKind
{
    AssignedToMe,
    ReassignedAway,
    Unassigned
}

/// <summary>
/// Represents an alert emitted when a work item is assigned to, reassigned away from,
/// or unassigned from the current user.
/// </summary>
public sealed record WorkItemAssignmentAlert
{
    /// <summary>
    /// Gets the deterministic revision-keyed deduplication key (<c>wi:{id}:assign:{rev}</c> or <c>wi:{id}:unassign:{rev}</c>).
    /// </summary>
    public required string AlertKey { get; init; }

    /// <summary>
    /// Gets the assignment change kind.
    /// </summary>
    public required WorkItemAssignmentChangeKind ChangeKind { get; init; }

    /// <summary>
    /// Gets the work item ID.
    /// </summary>
    public required int WorkItemId { get; init; }

    /// <summary>
    /// Gets the work item revision at which the change was observed.
    /// </summary>
    public required int Revision { get; init; }

    /// <summary>
    /// Gets the work item type (for example, Bug, Task, or User Story).
    /// </summary>
    public required string WorkItemType { get; init; }

    /// <summary>
    /// Gets the work item title.
    /// </summary>
    public required string Title { get; init; }

    /// <summary>
    /// Gets the Azure DevOps team project name.
    /// </summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>
    /// Gets the display name of the user who triggered the change.
    /// </summary>
    public string ChangedByDisplayName { get; init; } = "Unknown";

    /// <summary>
    /// Gets the unique name (email or UPN) of the user who triggered the change, if available.
    /// </summary>
    public string? ChangedByUniqueName { get; init; }

    /// <summary>
    /// Gets the display name of the new assignee (for <see cref="WorkItemAssignmentChangeKind.AssignedToMe"/> or <see cref="WorkItemAssignmentChangeKind.ReassignedAway"/>).
    /// </summary>
    public string? NewAssigneeDisplayName { get; init; }

    /// <summary>
    /// Gets the unique name of the new assignee, if available.
    /// </summary>
    public string? NewAssigneeUniqueName { get; init; }

    /// <summary>
    /// Gets the work item state at the time the change was detected, if available.
    /// </summary>
    public string? State { get; init; }

    /// <summary>
    /// Gets the UTC timestamp when the change occurred.
    /// </summary>
    public required DateTimeOffset ChangedAt { get; init; }

    /// <summary>
    /// Gets the browser deep-link URL pointing to the work item.
    /// </summary>
    public string DeepLinkUrl { get; init; } = string.Empty;

    /// <summary>
    /// Creates a deterministic revision-keyed alert identifier for a work item assignment transition.
    /// </summary>
    public static string CreateAlertKey(int workItemId, WorkItemAssignmentChangeKind changeKind, int revision)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workItemId);
        ArgumentOutOfRangeException.ThrowIfNegative(revision);

        var actionSegment = changeKind == WorkItemAssignmentChangeKind.AssignedToMe ? "assign" : "unassign";
        return $"wi:{workItemId}:{actionSegment}:{revision}";
    }
}
