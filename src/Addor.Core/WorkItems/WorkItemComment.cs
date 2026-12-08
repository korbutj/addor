namespace Addor.Core.WorkItems;

/// <summary>
/// Represents a comment retrieved from an Azure DevOps work item.
/// </summary>
public sealed record WorkItemComment
{
    public required int Id { get; init; }

    public required int WorkItemId { get; init; }

    public string Text { get; init; } = string.Empty;

    public string? AuthorId { get; init; }

    public string AuthorDisplayName { get; init; } = string.Empty;

    public string? AuthorUniqueName { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ModifiedAt { get; init; }

    public bool IsDeleted { get; init; }

    public IReadOnlyList<WorkItemCommentMention> Mentions { get; init; } = [];
}

/// <summary>
/// Represents a structured user mention attached to an Azure DevOps work item comment.
/// </summary>
public sealed record WorkItemCommentMention
{
    public required string TargetId { get; init; }

    public string? ArtifactId { get; init; }

    public string? ArtifactType { get; init; }

    public int? CommentId { get; init; }
}
