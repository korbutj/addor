namespace Addor.Core.PullRequests;

/// <summary>
/// Describes the type of reviewer membership transition detected on a pull request.
/// </summary>
public enum PullRequestReviewerChangeKind
{
    Assigned,
    Readded,
    Removed,
    ChangedToRequired,
    ChangedToOptional
}

/// <summary>
/// Represents an alert notifying the current user that they have been assigned, re-added,
/// removed, or had their required/optional status changed as a reviewer on an active Azure DevOps pull request.
/// </summary>
public sealed record PullRequestReviewerAlert
{
    /// <summary>
    /// Gets the deterministic deduplication key for the reviewer alert.
    /// </summary>
    public required string AlertKey { get; init; }

    /// <summary>
    /// Gets the type of reviewer transition represented by this alert.
    /// </summary>
    public PullRequestReviewerChangeKind ChangeKind { get; init; } = PullRequestReviewerChangeKind.Assigned;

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
    /// Gets the display name of the pull request creator.
    /// </summary>
    public string CreatorDisplayName { get; init; } = "Unknown";

    /// <summary>
    /// Gets the unique name (email or UPN) of the pull request creator, if available.
    /// </summary>
    public string? CreatorUniqueName { get; init; }

    /// <summary>
    /// Gets the timestamp when the pull request was created.
    /// </summary>
    public DateTimeOffset PullRequestCreatedAt { get; init; }

    /// <summary>
    /// Gets a value indicating whether the current user is assigned as a required reviewer.
    /// </summary>
    public bool IsRequiredReviewer { get; init; }

    /// <summary>
    /// Gets the browser deep-link URL pointing to the pull request.
    /// </summary>
    public string DeepLinkUrl { get; init; } = string.Empty;

    /// <summary>
    /// Creates a deterministic, stable key identifying a reviewer assignment alert for a specific
    /// pull request and user.
    /// </summary>
    /// <param name="repositoryId">The Git repository ID.</param>
    /// <param name="pullRequestId">The pull request ID.</param>
    /// <param name="userId">The reviewer's Azure DevOps identity ID.</param>
    /// <returns>A formatted reviewer alert key.</returns>
    public static string CreateReviewerAlertKey(string repositoryId, int pullRequestId, Guid userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestId);

        if (userId == Guid.Empty)
        {
            throw new ArgumentException("User ID must be a non-empty GUID.", nameof(userId));
        }

        return $"pr:{repositoryId.Trim()}:{pullRequestId}:reviewer:{userId:D}";
    }

    /// <summary>
    /// Creates a deterministic key identifying a reviewer membership transition for a specific
    /// pull request, user, change kind, and transition sequence.
    /// </summary>
    public static string CreateReviewerTransitionAlertKey(
        string repositoryId,
        int pullRequestId,
        Guid userId,
        PullRequestReviewerChangeKind changeKind,
        int transitionSequence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transitionSequence);

        if (userId == Guid.Empty)
        {
            throw new ArgumentException("User ID must be a non-empty GUID.", nameof(userId));
        }

        if (changeKind == PullRequestReviewerChangeKind.Assigned && transitionSequence == 1)
        {
            return CreateReviewerAlertKey(repositoryId, pullRequestId, userId);
        }

        var kindSegment = changeKind switch
        {
            PullRequestReviewerChangeKind.Assigned => "assigned",
            PullRequestReviewerChangeKind.Readded => "readded",
            PullRequestReviewerChangeKind.Removed => "removed",
            PullRequestReviewerChangeKind.ChangedToRequired => "required",
            PullRequestReviewerChangeKind.ChangedToOptional => "optional",
            _ => "changed"
        };

        return $"pr:{repositoryId.Trim()}:{pullRequestId}:reviewer:{userId:D}:{kindSegment}:{transitionSequence}";
    }
}
