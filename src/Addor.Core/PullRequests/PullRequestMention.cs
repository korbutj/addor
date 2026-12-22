namespace Addor.Core.PullRequests;

/// <summary>
/// Represents a normalized Azure DevOps pull request comment mention directed at the current user.
/// </summary>
public sealed record PullRequestMention
{
    /// <summary>
    /// Gets the deterministic deduplication key for the mention.
    /// </summary>
    public required string MentionKey { get; init; }

    /// <summary>
    /// Gets the pull request ID.
    /// </summary>
    public required int PullRequestId { get; init; }

    /// <summary>
    /// Gets the Git repository ID containing the pull request.
    /// </summary>
    public required string RepositoryId { get; init; }

    /// <summary>
    /// Gets the Git repository name containing the pull request.
    /// </summary>
    public string RepositoryName { get; init; } = string.Empty;

    /// <summary>
    /// Gets the Azure DevOps team project name.
    /// </summary>
    public string ProjectName { get; init; } = string.Empty;

    /// <summary>
    /// Gets the pull request title.
    /// </summary>
    public string PullRequestTitle { get; init; } = string.Empty;

    /// <summary>
    /// Gets the thread ID containing the comment.
    /// </summary>
    public required int ThreadId { get; init; }

    /// <summary>
    /// Gets the comment ID containing the mention.
    /// </summary>
    public required int CommentId { get; init; }

    /// <summary>
    /// Gets the display name of the comment author.
    /// </summary>
    public string AuthorDisplayName { get; init; } = "Unknown";

    /// <summary>
    /// Gets the unique name (email or UPN) of the comment author, if available.
    /// </summary>
    public string? AuthorUniqueName { get; init; }

    /// <summary>
    /// Gets the sanitized plain-text snippet of the comment body.
    /// </summary>
    public string Snippet { get; init; } = string.Empty;

    /// <summary>
    /// Gets the sanitized full plain-text body of the comment, or <see langword="null"/> when empty.
    /// </summary>
    public string? FullMessage { get; init; }

    /// <summary>
    /// Gets the timestamp of the comment.
    /// </summary>
    public DateTimeOffset CommentTimestamp { get; init; }

    /// <summary>
    /// Gets the browser deep-link URL pointing to the pull request discussion thread.
    /// </summary>
    public string DeepLinkUrl { get; init; } = string.Empty;

    /// <summary>
    /// Gets the normalized source branch name of the pull request, if available.
    /// </summary>
    public string? SourceBranch { get; init; }

    /// <summary>
    /// Creates a deterministic, stable key identifying a mention within a specific pull request thread comment.
    /// </summary>
    /// <param name="repositoryId">The Git repository ID.</param>
    /// <param name="pullRequestId">The pull request ID.</param>
    /// <param name="threadId">The thread ID.</param>
    /// <param name="commentId">The comment ID.</param>
    /// <returns>A formatted mention key.</returns>
    public static string CreateMentionKey(string repositoryId, int pullRequestId, int threadId, int commentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threadId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commentId);

        return $"pr:{repositoryId.Trim()}:{pullRequestId}:thread:{threadId}:comment:{commentId}";
    }
}
