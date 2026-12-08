namespace Addor.Core.WorkItems;

/// <summary>
/// Represents core Azure DevOps work item metadata returned by batch retrieval.
/// </summary>
public sealed record WorkItemMetadata
{
    public required int Id { get; init; }

    public required string Title { get; init; }

    public required string WorkItemType { get; init; }

    public required string TeamProject { get; init; }

    public required string HtmlUrl { get; init; }

    public int? Rev { get; init; }

    public string? AssignedToId { get; init; }

    public string? AssignedToDisplayName { get; init; }

    public string? AssignedToUniqueName { get; init; }

    public string? ChangedById { get; init; }

    public string? ChangedByDisplayName { get; init; }

    public string? ChangedByUniqueName { get; init; }

    public DateTimeOffset? ChangedDate { get; init; }

    public string? State { get; init; }
}
