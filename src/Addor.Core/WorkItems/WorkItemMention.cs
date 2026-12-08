namespace Addor.Core.WorkItems;

/// <summary>
/// Represents a normalized Azure DevOps work item comment mention directed at the current user.
/// </summary>
public sealed record WorkItemMention
{
    public required string MentionKey { get; init; }

    public required int WorkItemId { get; init; }

    public required string WorkItemType { get; init; }

    public required string Title { get; init; }

    public string Project { get; init; } = string.Empty;

    public required int CommentId { get; init; }

    public required string AuthorDisplayName { get; init; }

    public string? AuthorUniqueName { get; init; }

    public required DateTimeOffset MentionedAt { get; init; }

    public required string Snippet { get; init; }

    public string? FullMessage { get; init; }

    public required string DeepLinkUrl { get; init; }

    /// <summary>
    /// Creates a deterministic, stable key identifying a mention within a specific work item comment.
    /// </summary>
    public static string CreateMentionKey(int workItemId, int commentId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workItemId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commentId);

        return $"wi:{workItemId}:comment:{commentId}";
    }
}
