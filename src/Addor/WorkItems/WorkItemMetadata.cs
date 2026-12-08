namespace Addor.WorkItems;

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
}
