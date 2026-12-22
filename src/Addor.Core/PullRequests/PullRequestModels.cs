namespace Addor.Core.PullRequests;

/// <summary>
/// Represents a reviewer assigned to an Azure DevOps pull request.
/// </summary>
public sealed record PullRequestReviewer
{
    /// <summary>
    /// Gets the Azure DevOps identity ID of the reviewer.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the reviewer's display name.
    /// </summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// Gets the reviewer's unique name (email or UPN), if available.
    /// </summary>
    public string? UniqueName { get; init; }

    /// <summary>
    /// Gets the reviewer's vote value (e.g., 10 = approved, 5 = approved with suggestions, 0 = no vote, -5 = waiting for author, -10 = rejected).
    /// </summary>
    public int Vote { get; init; }

    /// <summary>
    /// Gets a value indicating whether the reviewer is required.
    /// </summary>
    public bool IsRequired { get; init; }

    /// <summary>
    /// Gets a value indicating whether the reviewer represents a group or container identity.
    /// </summary>
    public bool IsContainer { get; init; }
}

/// <summary>
/// Represents core metadata for an Azure DevOps pull request.
/// </summary>
public sealed record PullRequestInfo
{
    /// <summary>
    /// Gets the pull request ID.
    /// </summary>
    public required int PullRequestId { get; init; }

    /// <summary>
    /// Gets the pull request title.
    /// </summary>
    public string Title { get; init; } = string.Empty;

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
    /// Gets the pull request status (for example, <c>active</c>).
    /// </summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>
    /// Gets the Azure DevOps identity ID of the pull request author, if available.
    /// </summary>
    public string? CreatedById { get; init; }

    /// <summary>
    /// Gets the display name of the pull request author.
    /// </summary>
    public string CreatedByDisplayName { get; init; } = string.Empty;

    /// <summary>
    /// Gets the unique name (email or UPN) of the pull request author, if available.
    /// </summary>
    public string? CreatedByUniqueName { get; init; }

    /// <summary>
    /// Gets the timestamp when the pull request was created.
    /// </summary>
    public DateTimeOffset CreationDate { get; init; }

    /// <summary>
    /// Gets the browser URL for the pull request.
    /// </summary>
    public string WebUrl { get; init; } = string.Empty;

    /// <summary>
    /// Gets the normalized source branch name for the pull request (with <c>refs/heads/</c> removed), if available.
    /// </summary>
    public string? SourceBranch { get; init; }

    /// <summary>
    /// Gets the reviewers assigned to the pull request.
    /// </summary>
    public IReadOnlyList<PullRequestReviewer> Reviewers { get; init; } = [];
}

/// <summary>
/// Represents a single comment within an Azure DevOps pull request thread.
/// </summary>
public sealed record PullRequestComment
{
    /// <summary>
    /// Gets the comment ID within the thread.
    /// </summary>
    public required int Id { get; init; }

    /// <summary>
    /// Gets the owning thread ID.
    /// </summary>
    public required int ThreadId { get; init; }

    /// <summary>
    /// Gets the parent comment ID for replies, or <c>0</c> for root comments.
    /// </summary>
    public int ParentCommentId { get; init; }

    /// <summary>
    /// Gets the comment text content.
    /// </summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>
    /// Gets the canonical comment type (<c>unknown</c>, <c>text</c>, <c>codeChange</c>, or <c>system</c>).
    /// </summary>
    public string CommentType { get; init; } = "unknown";

    /// <summary>
    /// Gets a value indicating whether the comment has been deleted.
    /// </summary>
    public bool IsDeleted { get; init; }

    /// <summary>
    /// Gets the Azure DevOps identity ID of the comment author, if available.
    /// </summary>
    public string? AuthorId { get; init; }

    /// <summary>
    /// Gets the display name of the comment author.
    /// </summary>
    public string AuthorDisplayName { get; init; } = string.Empty;

    /// <summary>
    /// Gets the unique name (email or UPN) of the comment author, if available.
    /// </summary>
    public string? AuthorUniqueName { get; init; }

    /// <summary>
    /// Gets the timestamp when the comment was published.
    /// </summary>
    public DateTimeOffset PublishedDate { get; init; }

    /// <summary>
    /// Gets the timestamp when the comment was last updated, if available.
    /// </summary>
    public DateTimeOffset? LastUpdatedDate { get; init; }

    /// <summary>
    /// Gets the timestamp when the comment content was last updated, if available.
    /// </summary>
    public DateTimeOffset? LastContentUpdatedDate { get; init; }
}

/// <summary>
/// Represents a discussion thread on an Azure DevOps pull request.
/// </summary>
public sealed record PullRequestThread
{
    /// <summary>
    /// Gets the thread ID.
    /// </summary>
    public required int Id { get; init; }

    /// <summary>
    /// Gets the pull request ID that owns the thread.
    /// </summary>
    public required int PullRequestId { get; init; }

    /// <summary>
    /// Gets the Git repository ID that owns the pull request.
    /// </summary>
    public required string RepositoryId { get; init; }

    /// <summary>
    /// Gets the timestamp when the thread was published.
    /// </summary>
    public DateTimeOffset PublishedDate { get; init; }

    /// <summary>
    /// Gets the timestamp when the thread was last updated, if available.
    /// </summary>
    public DateTimeOffset? LastUpdatedDate { get; init; }

    /// <summary>
    /// Gets the canonical thread status (for example, <c>active</c>, <c>fixed</c>, <c>closed</c>, or <c>unknown</c>).
    /// </summary>
    public string Status { get; init; } = "unknown";

    /// <summary>
    /// Gets a value indicating whether the thread has been deleted.
    /// </summary>
    public bool IsDeleted { get; init; }

    /// <summary>
    /// Gets the comments in the thread.
    /// </summary>
    public IReadOnlyList<PullRequestComment> Comments { get; init; } = [];
}
