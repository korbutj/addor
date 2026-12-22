using System.Text.Json.Serialization;

namespace Addor.Core.Notifications;

/// <summary>
/// Persistence DTO representing a mention notification and its read/opened/dismissed/snooze/archive state.
/// </summary>
public sealed record NotificationStateEntry
{
    public required string Id { get; init; }

    public required NotificationSourceKind SourceKind { get; init; }

    public NotificationTriageCategory TriageCategory { get; init; } = NotificationTriageCategory.Unknown;

    public NotificationPriority Priority { get; init; } = NotificationPriority.Unknown;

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

    public required DateTimeOffset ReceivedAtUtc { get; init; }

    public bool IsOpened { get; init; }

    public bool IsRead { get; init; }

    public DateTimeOffset? OpenedAtUtc { get; init; }

    public DateTimeOffset? DismissedAtUtc { get; init; }

    public DateTimeOffset? SnoozedUntilUtc { get; init; }

    public DateTimeOffset? ArchivedAtUtc { get; init; }

    [JsonIgnore]
    public bool IsArchived => ArchivedAtUtc.HasValue;
}

/// <summary>
/// Persists and loads notification history and read/snooze state across application restarts.
/// </summary>
public interface INotificationStateStore
{
    IReadOnlyList<NotificationStateEntry> Load();

    void Save(IReadOnlyList<NotificationStateEntry> entries);
}
