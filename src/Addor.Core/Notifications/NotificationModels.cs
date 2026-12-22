using Addor.Core.PullRequests;
using Addor.Core.WorkItems;

namespace Addor.Core.Notifications;

/// <summary>
/// Identifies the Azure DevOps source kind of a mention or reviewer notification.
/// </summary>
public enum NotificationSourceKind
{
    WorkItem,
    WorkItemAssignment,
    PullRequest,
    PullRequestReviewer,
    OwnedPullRequestComment
}

/// <summary>
/// Categorizes a notification's triage origin (e.g., AI-related or H00man-related).
/// </summary>
public enum NotificationTriageCategory
{
    Unknown,
    Ai,
    H00man
}

/// <summary>
/// Assigns an AI-triaged priority level (P0-P3) to a notification.
/// </summary>
public enum NotificationPriority
{
    Unknown,
    P0,
    P1,
    P2,
    P3
}

/// <summary>
/// Normalized notification payload produced by polling services before read/snooze state is attached.
/// </summary>
public sealed record MentionNotification
{
    public required string Id { get; init; }

    public required NotificationSourceKind SourceKind { get; init; }

    public NotificationTriageCategory TriageCategory { get; init; } = NotificationTriageCategory.Unknown;

    public NotificationPriority Priority { get; init; } = NotificationPriority.Unknown;

    public bool IsMinorFix => Priority is NotificationPriority.P2 or NotificationPriority.P3;

    public IReadOnlyList<string> Tags { get; init; } = [];

    public required int ItemId { get; init; }

    public required string SourceLabel { get; init; }

    public required string Title { get; init; }

    public string Project { get; init; } = string.Empty;

    public string RepositoryName { get; init; } = string.Empty;

    public string? RepositoryId { get; init; }

    public int? ThreadId { get; init; }

    public int? CommentId { get; init; }

    public string? SourceBranch { get; init; }

    public string AuthorDisplayName { get; init; } = "Unknown";

    public string Snippet { get; init; } = string.Empty;

    public string? FullMessage { get; init; }

    public string DeepLinkUrl { get; init; } = string.Empty;

    public required DateTimeOffset MentionedAtUtc { get; init; }

    /// <summary>
    /// Creates a <see cref="MentionNotification"/> from a work item comment mention.
    /// </summary>
    public static MentionNotification FromWorkItemMention(WorkItemMention mention)
    {
        ArgumentNullException.ThrowIfNull(mention);

        return new MentionNotification
        {
            Id = mention.MentionKey,
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = mention.WorkItemId,
            SourceLabel = string.IsNullOrWhiteSpace(mention.WorkItemType) ? "Work Item" : mention.WorkItemType.Trim(),
            Title = mention.Title,
            Project = mention.Project ?? string.Empty,
            AuthorDisplayName = string.IsNullOrWhiteSpace(mention.AuthorDisplayName) ? "Unknown" : mention.AuthorDisplayName,
            Snippet = mention.Snippet ?? string.Empty,
            FullMessage = string.IsNullOrWhiteSpace(mention.FullMessage) ? null : mention.FullMessage,
            DeepLinkUrl = mention.DeepLinkUrl ?? string.Empty,
            MentionedAtUtc = mention.MentionedAt.ToUniversalTime()
        };
    }

    /// <summary>
    /// Creates a <see cref="MentionNotification"/> from a pull request comment mention.
    /// </summary>
    public static MentionNotification FromPullRequestMention(PullRequestMention mention)
    {
        ArgumentNullException.ThrowIfNull(mention);

        return new MentionNotification
        {
            Id = mention.MentionKey,
            SourceKind = NotificationSourceKind.PullRequest,
            ItemId = mention.PullRequestId,
            SourceLabel = "Pull Request",
            Title = mention.PullRequestTitle ?? string.Empty,
            Project = mention.ProjectName ?? string.Empty,
            RepositoryName = mention.RepositoryName ?? string.Empty,
            RepositoryId = string.IsNullOrWhiteSpace(mention.RepositoryId) ? null : mention.RepositoryId.Trim(),
            ThreadId = mention.ThreadId > 0 ? mention.ThreadId : null,
            CommentId = mention.CommentId > 0 ? mention.CommentId : null,
            SourceBranch = string.IsNullOrWhiteSpace(mention.SourceBranch) ? null : mention.SourceBranch.Trim(),
            AuthorDisplayName = string.IsNullOrWhiteSpace(mention.AuthorDisplayName) ? "Unknown" : mention.AuthorDisplayName,
            Snippet = mention.Snippet ?? string.Empty,
            FullMessage = string.IsNullOrWhiteSpace(mention.FullMessage) ? null : mention.FullMessage,
            DeepLinkUrl = mention.DeepLinkUrl ?? string.Empty,
            MentionedAtUtc = mention.CommentTimestamp.ToUniversalTime()
        };
    }

    /// <summary>
    /// Creates a <see cref="MentionNotification"/> from a work item assignment or reassignment alert.
    /// </summary>
    public static MentionNotification FromWorkItemAssignmentAlert(WorkItemAssignmentAlert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var snippet = alert.ChangeKind switch
        {
            WorkItemAssignmentChangeKind.AssignedToMe => "Assigned to you",
            WorkItemAssignmentChangeKind.ReassignedAway => !string.IsNullOrWhiteSpace(alert.NewAssigneeDisplayName)
                ? $"Reassigned to {alert.NewAssigneeDisplayName.Trim()}"
                : "Reassigned away from you",
            WorkItemAssignmentChangeKind.Unassigned => "Unassigned",
            _ => "Assignment updated"
        };

        return new MentionNotification
        {
            Id = alert.AlertKey,
            SourceKind = NotificationSourceKind.WorkItemAssignment,
            ItemId = alert.WorkItemId,
            SourceLabel = string.IsNullOrWhiteSpace(alert.WorkItemType) ? "Work Item" : alert.WorkItemType.Trim(),
            Title = alert.Title ?? string.Empty,
            Project = alert.Project ?? string.Empty,
            AuthorDisplayName = string.IsNullOrWhiteSpace(alert.ChangedByDisplayName) ? "Unknown" : alert.ChangedByDisplayName.Trim(),
            Snippet = snippet,
            FullMessage = null,
            DeepLinkUrl = alert.DeepLinkUrl ?? string.Empty,
            MentionedAtUtc = alert.ChangedAt.ToUniversalTime()
        };
    }

    /// <summary>
    /// Creates a <see cref="MentionNotification"/> from a pull request reviewer assignment or transition alert.
    /// </summary>
    public static MentionNotification FromPullRequestReviewerAlert(PullRequestReviewerAlert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var snippet = alert.ChangeKind switch
        {
            PullRequestReviewerChangeKind.Assigned => alert.IsRequiredReviewer
                ? "Assigned as required reviewer"
                : "Assigned as optional reviewer",
            PullRequestReviewerChangeKind.Readded => alert.IsRequiredReviewer
                ? "Re-added as required reviewer"
                : "Re-added as optional reviewer",
            PullRequestReviewerChangeKind.Removed => "Removed as reviewer",
            PullRequestReviewerChangeKind.ChangedToRequired => "Changed to required reviewer",
            PullRequestReviewerChangeKind.ChangedToOptional => "Changed to optional reviewer",
            _ => alert.IsRequiredReviewer
                ? "Assigned as required reviewer"
                : "Assigned as optional reviewer"
        };

        return new MentionNotification
        {
            Id = alert.AlertKey,
            SourceKind = NotificationSourceKind.PullRequestReviewer,
            ItemId = alert.PullRequestId,
            SourceLabel = "PR Reviewer",
            Title = alert.PullRequestTitle ?? string.Empty,
            Project = alert.ProjectName ?? string.Empty,
            RepositoryName = alert.RepositoryName ?? string.Empty,
            AuthorDisplayName = string.IsNullOrWhiteSpace(alert.CreatorDisplayName) ? "Unknown" : alert.CreatorDisplayName,
            Snippet = snippet,
            FullMessage = null,
            DeepLinkUrl = alert.DeepLinkUrl ?? string.Empty,
            MentionedAtUtc = alert.PullRequestCreatedAt.ToUniversalTime()
        };
    }

    /// <summary>
    /// Creates a <see cref="MentionNotification"/> from a comment alert on an owned pull request.
    /// </summary>
    public static MentionNotification FromOwnedPullRequestCommentAlert(OwnedPullRequestCommentAlert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);

        return new MentionNotification
        {
            Id = alert.AlertKey,
            SourceKind = NotificationSourceKind.OwnedPullRequestComment,
            ItemId = alert.PullRequestId,
            SourceLabel = "PR Comment",
            Title = alert.PullRequestTitle ?? string.Empty,
            Project = alert.ProjectName ?? string.Empty,
            RepositoryName = alert.RepositoryName ?? string.Empty,
            RepositoryId = string.IsNullOrWhiteSpace(alert.RepositoryId) ? null : alert.RepositoryId.Trim(),
            ThreadId = alert.ThreadId > 0 ? alert.ThreadId : null,
            CommentId = alert.CommentId > 0 ? alert.CommentId : null,
            SourceBranch = string.IsNullOrWhiteSpace(alert.SourceBranch) ? null : alert.SourceBranch.Trim(),
            AuthorDisplayName = string.IsNullOrWhiteSpace(alert.AuthorDisplayName) ? "Unknown" : alert.AuthorDisplayName,
            Snippet = alert.Snippet ?? string.Empty,
            FullMessage = string.IsNullOrWhiteSpace(alert.FullMessage) ? null : alert.FullMessage,
            DeepLinkUrl = alert.DeepLinkUrl ?? string.Empty,
            MentionedAtUtc = alert.CommentTimestamp.ToUniversalTime()
        };
    }
}

/// <summary>
/// Event arguments raised when new mentions arrive or a snoozed mention re-triggers.
/// </summary>
public sealed class NotificationRaisedEventArgs(IReadOnlyList<MentionNotificationViewModel> mentions, bool isSnoozeRetrigger) : EventArgs
{
    public IReadOnlyList<MentionNotificationViewModel> Mentions { get; } =
        mentions ?? throw new ArgumentNullException(nameof(mentions));

    public bool IsSnoozeRetrigger { get; } = isSnoozeRetrigger;
}

/// <summary>
/// Event arguments raised when <see cref="INotificationService.UnreadCount"/> changes.
/// </summary>
public sealed class UnreadCountChangedEventArgs(int previousCount, int currentCount) : EventArgs
{
    public int PreviousCount { get; } = previousCount;

    public int CurrentCount { get; } = currentCount;
}

/// <summary>
/// Event arguments raised when a mention's read, opened, dismissed, or snoozed state changes.
/// </summary>
public sealed class MentionStateChangedEventArgs(MentionNotificationViewModel mention, string reason) : EventArgs
{
    public MentionNotificationViewModel Mention { get; } =
        mention ?? throw new ArgumentNullException(nameof(mention));

    public string Reason { get; } =
        reason ?? throw new ArgumentNullException(nameof(reason));
}
