namespace Addor.Core.WorkItems;

/// <summary>
/// Client for querying recently mentioned Azure DevOps work items and retrieving work item metadata.
/// </summary>
public interface IWorkItemApiClient
{
    /// <summary>
    /// Executes a WIQL query for work items matching <c>@RecentMentions</c>.
    /// </summary>
    Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
        string organizationUrl,
        string? project,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a WIQL query for work items currently assigned to <c>@Me</c>, ordered by most recently changed.
    /// </summary>
    Task<IReadOnlyList<int>> QueryAssignedToMeWorkItemIdsAsync(
        string organizationUrl,
        string? project,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// Fetches metadata in batches for the specified work item IDs.
    /// </summary>
    Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
        string organizationUrl,
        string? project,
        IEnumerable<int> workItemIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches all comments for a work item, following continuation tokens across pages.
    /// </summary>
    Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
        string organizationUrl,
        string project,
        int workItemId,
        CancellationToken cancellationToken = default);
}
