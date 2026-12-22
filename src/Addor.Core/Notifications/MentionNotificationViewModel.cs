using System.ComponentModel;
using System.Windows.Input;

namespace Addor.Core.Notifications;

/// <summary>
/// Observable view-model representing a mention notification and its read, opened, dismissed, and snooze state.
/// </summary>
public sealed class MentionNotificationViewModel : INotifyPropertyChanged
{
    private bool _isOpened;
    private bool _isRead;
    private bool _isPeekExpanded;
    private bool _isTriaging;
    private NotificationTriageCategory _triageCategory;
    private NotificationPriority _priority;
    private IReadOnlyList<string> _tags;
    private DateTimeOffset? _openedAtUtc;
    private DateTimeOffset? _dismissedAtUtc;
    private DateTimeOffset? _snoozedUntilUtc;
    private DateTimeOffset? _archivedAtUtc;

    private MentionNotificationViewModel(
        string id,
        NotificationSourceKind sourceKind,
        NotificationTriageCategory triageCategory,
        NotificationPriority priority,
        IReadOnlyList<string>? tags,
        int itemId,
        string sourceLabel,
        string title,
        string project,
        string repositoryName,
        string? repositoryId,
        int? threadId,
        int? commentId,
        string? sourceBranch,
        string authorDisplayName,
        string snippet,
        string? fullMessage,
        string deepLinkUrl,
        DateTimeOffset mentionedAtUtc,
        DateTimeOffset receivedAtUtc,
        bool isOpened,
        bool isRead,
        DateTimeOffset? openedAtUtc,
        DateTimeOffset? dismissedAtUtc,
        DateTimeOffset? snoozedUntilUtc,
        DateTimeOffset? archivedAtUtc)
    {
        Id = id;
        SourceKind = sourceKind;
        _triageCategory = triageCategory;
        _priority = priority;
        _tags = NormalizeTags(tags);
        ItemId = itemId;
        SourceLabel = sourceLabel;
        Title = title;
        Project = project;
        RepositoryName = repositoryName ?? string.Empty;
        RepositoryId = repositoryId;
        ThreadId = threadId;
        CommentId = commentId;
        SourceBranch = sourceBranch;
        AuthorDisplayName = authorDisplayName;
        Snippet = snippet;
        FullMessage = fullMessage;
        DeepLinkUrl = deepLinkUrl;
        MentionedAtUtc = mentionedAtUtc;
        ReceivedAtUtc = receivedAtUtc;
        _isOpened = isOpened;
        _isRead = isRead;
        _openedAtUtc = openedAtUtc;
        _dismissedAtUtc = dismissedAtUtc;
        _snoozedUntilUtc = snoozedUntilUtc;
        _archivedAtUtc = archivedAtUtc;
        TogglePeekCommand = new RelayCommand(_ => TogglePeek(), _ => HasPeekableMessage);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }

    public NotificationSourceKind SourceKind { get; }

    public NotificationTriageCategory TriageCategory => _triageCategory;

    public NotificationPriority Priority => _priority;

    public bool HasPriority => _priority != NotificationPriority.Unknown;

    public bool IsMinorFix => _priority is NotificationPriority.P2 or NotificationPriority.P3;

    public string PriorityBadgeText => _priority switch
    {
        NotificationPriority.P0 => "P0",
        NotificationPriority.P1 => "P1",
        NotificationPriority.P2 => "P2",
        NotificationPriority.P3 => "P3",
        _ => string.Empty
    };

    public IReadOnlyList<string> Tags => _tags;

    public bool HasTags => _tags.Count > 0;

    public bool IsTriaging
    {
        get => _isTriaging;
        internal set
        {
            if (_isTriaging == value)
            {
                return;
            }

            _isTriaging = value;
            OnPropertyChanged(nameof(IsTriaging));
        }
    }

    public int ItemId { get; }

    public string SourceLabel { get; }

    public string Title { get; }

    public string Project { get; }

    public string RepositoryName { get; }

    public string? RepositoryId { get; }

    public int? ThreadId { get; }

    public int? CommentId { get; }

    public string? SourceBranch { get; }

    public string AuthorDisplayName { get; }

    public string Snippet { get; }

    public string? FullMessage { get; }

    public string DeepLinkUrl { get; }

    public DateTimeOffset MentionedAtUtc { get; }

    public DateTimeOffset ReceivedAtUtc { get; }

    public bool IsOpened => _isOpened;

    public bool IsRead => _isRead;

    public bool IsUnread => !_isRead;

    public DateTimeOffset? OpenedAtUtc => _openedAtUtc;

    public DateTimeOffset? DismissedAtUtc => _dismissedAtUtc;

    public DateTimeOffset? SnoozedUntilUtc => _snoozedUntilUtc;

    public DateTimeOffset? ArchivedAtUtc => _archivedAtUtc;

    public bool IsDismissed => _dismissedAtUtc.HasValue;

    public bool IsSnoozed => _snoozedUntilUtc.HasValue;

    public bool IsArchived => _archivedAtUtc.HasValue;

    public bool HasPeekableMessage
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FullMessage))
            {
                return false;
            }

            if (FullMessage.Contains('\n') || FullMessage.Contains('\r'))
            {
                return true;
            }

            var trimmedFull = FullMessage.Trim();
            var trimmedSnippet = (Snippet ?? string.Empty).Trim();

            return !string.Equals(trimmedFull, trimmedSnippet, StringComparison.Ordinal)
                || trimmedFull.Length > trimmedSnippet.Length;
        }
    }

    public bool IsPeekExpanded
    {
        get => _isPeekExpanded;
        set
        {
            var next = value && HasPeekableMessage;
            if (_isPeekExpanded == next)
            {
                return;
            }

            _isPeekExpanded = next;
            OnPropertyChanged(nameof(IsPeekExpanded));
        }
    }

    public ICommand TogglePeekCommand { get; }

    public string SourceBadgeText => SourceKind switch
    {
        NotificationSourceKind.WorkItem => "Work Item",
        NotificationSourceKind.WorkItemAssignment => "Assignment",
        NotificationSourceKind.PullRequest => "PR",
        NotificationSourceKind.PullRequestReviewer => "PR Review",
        NotificationSourceKind.OwnedPullRequestComment => "PR Comment",
        _ => "Notification"
    };

    public bool HasTriageCategory => _triageCategory != NotificationTriageCategory.Unknown;

    public bool IsUncategorized => _triageCategory == NotificationTriageCategory.Unknown;

    public string TriageBadgeText => _triageCategory switch
    {
        NotificationTriageCategory.Ai => "AI",
        NotificationTriageCategory.H00man => "H00man",
        _ => string.Empty
    };

    public string ItemReference => SourceKind is NotificationSourceKind.WorkItem or NotificationSourceKind.WorkItemAssignment
        ? $"#{ItemId}"
        : $"PR #{ItemId}";

    /// <summary>
    /// Creates a <see cref="MentionNotificationViewModel"/> from a persisted <see cref="NotificationStateEntry"/>.
    /// </summary>
    public static MentionNotificationViewModel FromStateEntry(NotificationStateEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return new MentionNotificationViewModel(
            entry.Id,
            entry.SourceKind,
            entry.TriageCategory,
            entry.Priority,
            entry.Tags,
            entry.ItemId,
            entry.SourceLabel,
            entry.Title,
            entry.Project,
            entry.RepositoryName ?? string.Empty,
            entry.RepositoryId,
            entry.ThreadId,
            entry.CommentId,
            entry.SourceBranch,
            entry.AuthorDisplayName,
            entry.Snippet,
            entry.FullMessage,
            entry.DeepLinkUrl,
            entry.MentionedAtUtc,
            entry.ReceivedAtUtc,
            entry.IsOpened,
            entry.IsRead,
            entry.OpenedAtUtc,
            entry.DismissedAtUtc,
            entry.SnoozedUntilUtc,
            entry.ArchivedAtUtc);
    }

    /// <summary>
    /// Converts this view-model into a <see cref="MentionNotification"/> payload suitable for triage classification.
    /// </summary>
    public MentionNotification ToNotification() => new()
    {
        Id = Id,
        SourceKind = SourceKind,
        TriageCategory = _triageCategory,
        Priority = _priority,
        Tags = _tags,
        ItemId = ItemId,
        SourceLabel = SourceLabel,
        Title = Title,
        Project = Project,
        RepositoryName = RepositoryName,
        RepositoryId = RepositoryId,
        ThreadId = ThreadId,
        CommentId = CommentId,
        SourceBranch = SourceBranch,
        AuthorDisplayName = AuthorDisplayName,
        Snippet = Snippet,
        FullMessage = FullMessage,
        DeepLinkUrl = DeepLinkUrl,
        MentionedAtUtc = MentionedAtUtc
    };

    /// <summary>
    /// Converts this view-model's current state into a persistence <see cref="NotificationStateEntry"/>.
    /// </summary>
    public NotificationStateEntry ToStateEntry() => new()
    {
        Id = Id,
        SourceKind = SourceKind,
        TriageCategory = _triageCategory,
        Priority = _priority,
        Tags = _tags,
        ItemId = ItemId,
        SourceLabel = SourceLabel,
        Title = Title,
        Project = Project,
        RepositoryName = RepositoryName,
        RepositoryId = RepositoryId,
        ThreadId = ThreadId,
        CommentId = CommentId,
        SourceBranch = SourceBranch,
        AuthorDisplayName = AuthorDisplayName,
        Snippet = Snippet,
        FullMessage = FullMessage,
        DeepLinkUrl = DeepLinkUrl,
        MentionedAtUtc = MentionedAtUtc,
        ReceivedAtUtc = ReceivedAtUtc,
        IsOpened = _isOpened,
        IsRead = _isRead,
        OpenedAtUtc = _openedAtUtc,
        DismissedAtUtc = _dismissedAtUtc,
        SnoozedUntilUtc = _snoozedUntilUtc,
        ArchivedAtUtc = _archivedAtUtc
    };

    internal void ApplyState(NotificationStateEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        ApplyTriageCategory(entry.TriageCategory);
        ApplyPriority(entry.Priority);
        ApplyTags(entry.Tags);
        ApplyState(
            entry.IsOpened,
            entry.IsRead,
            entry.OpenedAtUtc,
            entry.DismissedAtUtc,
            entry.SnoozedUntilUtc,
            entry.ArchivedAtUtc);
    }

    internal void ApplyTriageCategory(NotificationTriageCategory triageCategory)
    {
        if (_triageCategory == triageCategory)
        {
            return;
        }

        var hadTriageCategory = HasTriageCategory;
        var wasUncategorized = IsUncategorized;
        _triageCategory = triageCategory;

        OnPropertyChanged(nameof(TriageCategory));
        OnPropertyChanged(nameof(TriageBadgeText));

        if (hadTriageCategory != HasTriageCategory)
        {
            OnPropertyChanged(nameof(HasTriageCategory));
        }

        if (wasUncategorized != IsUncategorized)
        {
            OnPropertyChanged(nameof(IsUncategorized));
        }
    }

    internal void ApplyPriority(NotificationPriority priority)
    {
        if (_priority == priority)
        {
            return;
        }

        var hadPriority = HasPriority;
        var wasMinorFix = IsMinorFix;
        _priority = priority;

        OnPropertyChanged(nameof(Priority));
        OnPropertyChanged(nameof(PriorityBadgeText));

        if (hadPriority != HasPriority)
        {
            OnPropertyChanged(nameof(HasPriority));
        }

        if (wasMinorFix != IsMinorFix)
        {
            OnPropertyChanged(nameof(IsMinorFix));
        }
    }

    internal void ApplyTags(IReadOnlyList<string>? tags)
    {
        var normalized = NormalizeTags(tags);
        if (_tags.SequenceEqual(normalized, StringComparer.Ordinal))
        {
            return;
        }

        var hadTags = HasTags;
        _tags = normalized;
        OnPropertyChanged(nameof(Tags));

        if (hadTags != HasTags)
        {
            OnPropertyChanged(nameof(HasTags));
        }
    }

    private static IReadOnlyList<string> NormalizeTags(IReadOnlyList<string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(tags.Count);
        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            var trimmed = tag.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result.Count == 0 ? [] : result;
    }

    internal void ApplyState(
        bool isOpened,
        bool isRead,
        DateTimeOffset? openedAtUtc,
        DateTimeOffset? dismissedAtUtc,
        DateTimeOffset? snoozedUntilUtc,
        DateTimeOffset? archivedAtUtc)
    {
        if (_isOpened != isOpened)
        {
            _isOpened = isOpened;
            OnPropertyChanged(nameof(IsOpened));
        }

        if (_isRead != isRead)
        {
            _isRead = isRead;
            OnPropertyChanged(nameof(IsRead));
            OnPropertyChanged(nameof(IsUnread));
        }

        if (_openedAtUtc != openedAtUtc)
        {
            _openedAtUtc = openedAtUtc;
            OnPropertyChanged(nameof(OpenedAtUtc));
        }

        if (_dismissedAtUtc != dismissedAtUtc)
        {
            var wasDismissed = IsDismissed;
            _dismissedAtUtc = dismissedAtUtc;
            OnPropertyChanged(nameof(DismissedAtUtc));
            if (wasDismissed != IsDismissed)
            {
                OnPropertyChanged(nameof(IsDismissed));
            }
        }

        if (_snoozedUntilUtc != snoozedUntilUtc)
        {
            var wasSnoozed = IsSnoozed;
            _snoozedUntilUtc = snoozedUntilUtc;
            OnPropertyChanged(nameof(SnoozedUntilUtc));
            if (wasSnoozed != IsSnoozed)
            {
                OnPropertyChanged(nameof(IsSnoozed));
            }
        }

        if (_archivedAtUtc != archivedAtUtc)
        {
            var wasArchived = IsArchived;
            _archivedAtUtc = archivedAtUtc;
            OnPropertyChanged(nameof(ArchivedAtUtc));
            if (wasArchived != IsArchived)
            {
                OnPropertyChanged(nameof(IsArchived));
            }
        }
    }

    public void TogglePeek()
    {
        if (!HasPeekableMessage)
        {
            return;
        }

        IsPeekExpanded = !_isPeekExpanded;
    }

    public void CollapsePeek()
    {
        IsPeekExpanded = false;
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
