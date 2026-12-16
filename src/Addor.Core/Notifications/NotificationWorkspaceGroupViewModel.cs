using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;

namespace Addor.Core.Notifications;

/// <summary>
/// Wraps a <see cref="MentionNotificationViewModel"/> with checkbox selection state for group drill-down lists.
/// </summary>
public sealed class WorkspaceCommentSelectionItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public WorkspaceCommentSelectionItem(MentionNotificationViewModel mention, bool isSelected = false)
    {
        Mention = mention ?? throw new ArgumentNullException(nameof(mention));
        _isSelected = isSelected;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MentionNotificationViewModel Mention { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
}

/// <summary>
/// Represents a single grouped card (PR or Work Item) in the Notification Workspace master list,
/// containing one or more <see cref="MentionNotificationViewModel"/> items with per-comment navigation.
/// </summary>
public sealed class NotificationWorkspaceGroupViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly List<MentionNotificationViewModel> _mentions = [];
    private int _activeIndex;
    private bool _suppressSelectionNotifications;
    private bool _disposed;

    public NotificationWorkspaceGroupViewModel(
        AlertBannerGroupKey key,
        IReadOnlyList<MentionNotificationViewModel> mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);
        if (mentions.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(mentions));
        }

        Key = key;
        AttachMentions(mentions);
        InitializeCommentItems();
        ApplyDefaultSelection();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AlertBannerGroupKey Key { get; }

    public IReadOnlyList<MentionNotificationViewModel> Mentions => _mentions;

    public ObservableCollection<WorkspaceCommentSelectionItem> CommentItems { get; } = [];

    public int SelectedCount => CommentItems.Count(static item => item.IsSelected);

    public bool HasSelectedItems => SelectedCount > 0;

    public string SelectedCountLabel => $"{SelectedCount} selected";

    public string CommentsHeaderLabel => _mentions.Count == 1 ? "1 comment" : $"{_mentions.Count} comments";

    public string BackToCommentsLabel => $"← Back to comments ({_mentions.Count})";

    public MentionNotificationViewModel LatestMention => _mentions[0];

    public MentionNotificationViewModel ActiveMention => _mentions[_activeIndex];

    public int ActiveIndex => _activeIndex;

    public int Count => _mentions.Count;

    public bool IsGrouped => _mentions.Count > 1;

    public string CountBadgeText => _mentions.Count.ToString(CultureInfo.InvariantCulture);

    public string CountTooltip => $"{_mentions.Count} grouped notifications";

    public string PositionLabel => $"{_activeIndex + 1} / {_mentions.Count}";

    public bool CanGoPrevious => _mentions.Count > 1 && _activeIndex > 0;

    public bool CanGoNext => _mentions.Count > 1 && _activeIndex < _mentions.Count - 1;

    public bool IsUnread => _mentions.Any(m => m.IsUnread);

    public bool HasAnyArchived => _mentions.Any(m => m.IsArchived);

    public bool HasAnyUnarchived => _mentions.Any(m => !m.IsArchived);

    public NotificationSourceKind SourceKind => LatestMention.SourceKind;

    public string SourceBadgeText => LatestMention.SourceBadgeText;

    public string ItemReference => LatestMention.ItemReference;

    public string Title => LatestMention.Title;

    public DateTimeOffset MentionedAtUtc => LatestMention.MentionedAtUtc;

    public string AuthorDisplayName => LatestMention.AuthorDisplayName;

    public string Snippet => LatestMention.Snippet;

    public bool HasTriageCategory => LatestMention.HasTriageCategory;

    public NotificationTriageCategory TriageCategory => LatestMention.TriageCategory;

    public string TriageBadgeText => LatestMention.TriageBadgeText;

    public bool ContainsId(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        var normalized = mentionId.Trim();
        return _mentions.Any(m => string.Equals(m.Id, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public bool SelectMention(MentionNotificationViewModel mention)
    {
        ArgumentNullException.ThrowIfNull(mention);
        var index = _mentions.IndexOf(mention);
        if (index < 0)
        {
            index = _mentions.FindIndex(m => string.Equals(m.Id, mention.Id, StringComparison.OrdinalIgnoreCase));
        }

        if (index < 0)
        {
            return false;
        }

        SelectComment(index);
        return true;
    }

    public bool SelectMentionById(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        var normalized = mentionId.Trim();
        var index = _mentions.FindIndex(m => string.Equals(m.Id, normalized, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        SelectComment(index);
        return true;
    }

    public bool PreviousComment()
    {
        if (!CanGoPrevious)
        {
            return false;
        }

        SelectComment(_activeIndex - 1);
        return true;
    }

    public bool NextComment()
    {
        if (!CanGoNext)
        {
            return false;
        }

        SelectComment(_activeIndex + 1);
        return true;
    }

    public void SelectComment(int index)
    {
        if (index < 0 || index >= _mentions.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Comment index is out of range.");
        }

        if (_activeIndex == index)
        {
            return;
        }

        _activeIndex = index;
        NotifyActiveCommentChanged();
    }

    public void ApplyDefaultSelection()
    {
        if (_disposed)
        {
            return;
        }

        UpdateSelectionBatch(static item => ShouldDefaultSelect(item.Mention));
    }

    public void SelectAllComments()
    {
        if (_disposed)
        {
            return;
        }

        UpdateSelectionBatch(static _ => true);
    }

    public void SelectMinorComments()
    {
        if (_disposed)
        {
            return;
        }

        UpdateSelectionBatch(static item => item.Mention.IsMinorFix);
    }

    public void ClearCommentSelection()
    {
        if (_disposed)
        {
            return;
        }

        UpdateSelectionBatch(static _ => false);
    }

    public bool SetCommentSelected(string mentionId, bool isSelected)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        var normalized = mentionId.Trim();
        var item = CommentItems.FirstOrDefault(i =>
            string.Equals(i.Mention.Id, normalized, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return false;
        }

        item.IsSelected = isSelected;
        return true;
    }

    public IReadOnlyList<MentionNotificationViewModel> GetSelectedMentions() =>
        CommentItems
            .Where(static item => item.IsSelected)
            .Select(static item => item.Mention)
            .ToList();

    public void UpdateMentions(IReadOnlyList<MentionNotificationViewModel> mentions, string? preferredActiveId = null)
    {
        ArgumentNullException.ThrowIfNull(mentions);
        if (mentions.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(mentions));
        }

        var targetId = !string.IsNullOrWhiteSpace(preferredActiveId)
            ? preferredActiveId.Trim()
            : ActiveMention.Id;

        var previouslyKnownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previouslyCheckedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in CommentItems)
        {
            previouslyKnownIds.Add(item.Mention.Id);
            if (item.IsSelected)
            {
                previouslyCheckedIds.Add(item.Mention.Id);
            }
        }

        DetachMentions();
        AttachMentions(mentions);

        var restoredIndex = _mentions.FindIndex(m =>
            string.Equals(m.Id, targetId, StringComparison.OrdinalIgnoreCase));
        _activeIndex = restoredIndex >= 0 ? restoredIndex : 0;

        ReconcileCommentItems(previouslyKnownIds, previouslyCheckedIds);
        NotifyAllGroupPropertiesChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachCommentItems();
        DetachMentions();
    }

    private void AttachMentions(IReadOnlyList<MentionNotificationViewModel> mentions)
    {
        foreach (var mention in mentions)
        {
            if (mention is null)
            {
                continue;
            }

            _mentions.Add(mention);
            mention.PropertyChanged += OnMemberPropertyChanged;
        }
    }

    private void DetachMentions()
    {
        foreach (var mention in _mentions)
        {
            mention.PropertyChanged -= OnMemberPropertyChanged;
        }

        _mentions.Clear();
    }

    private void OnMemberPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.PropertyName is nameof(MentionNotificationViewModel.IsRead)
            or nameof(MentionNotificationViewModel.IsUnread))
        {
            OnPropertyChanged(nameof(IsUnread));
        }
        else if (e.PropertyName is nameof(MentionNotificationViewModel.IsArchived))
        {
            OnPropertyChanged(nameof(HasAnyArchived));
            OnPropertyChanged(nameof(HasAnyUnarchived));
        }
        else if (e.PropertyName is nameof(MentionNotificationViewModel.TriageCategory)
            or nameof(MentionNotificationViewModel.HasTriageCategory)
            or nameof(MentionNotificationViewModel.TriageBadgeText))
        {
            OnPropertyChanged(nameof(HasTriageCategory));
            OnPropertyChanged(nameof(TriageCategory));
            OnPropertyChanged(nameof(TriageBadgeText));
        }
    }

    private static bool ShouldDefaultSelect(MentionNotificationViewModel mention) =>
        mention.IsUnread && mention.IsMinorFix;

    private void InitializeCommentItems()
    {
        foreach (var mention in _mentions)
        {
            var item = new WorkspaceCommentSelectionItem(mention);
            item.PropertyChanged += OnCommentItemPropertyChanged;
            CommentItems.Add(item);
        }
    }

    private void ReconcileCommentItems(
        HashSet<string> previouslyKnownIds,
        HashSet<string> previouslyCheckedIds)
    {
        _suppressSelectionNotifications = true;
        try
        {
            var desiredIds = new HashSet<string>(_mentions.Select(static m => m.Id), StringComparer.OrdinalIgnoreCase);

            for (var i = CommentItems.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(CommentItems[i].Mention.Id))
                {
                    CommentItems[i].PropertyChanged -= OnCommentItemPropertyChanged;
                    CommentItems.RemoveAt(i);
                }
            }

            for (var targetIndex = 0; targetIndex < _mentions.Count; targetIndex++)
            {
                var mention = _mentions[targetIndex];
                var shouldBeSelected = previouslyKnownIds.Contains(mention.Id)
                    ? previouslyCheckedIds.Contains(mention.Id)
                    : ShouldDefaultSelect(mention);

                if (targetIndex < CommentItems.Count && ReferenceEquals(CommentItems[targetIndex].Mention, mention))
                {
                    CommentItems[targetIndex].IsSelected = shouldBeSelected;
                    continue;
                }

                var existingIndex = -1;
                for (var searchIndex = targetIndex; searchIndex < CommentItems.Count; searchIndex++)
                {
                    if (ReferenceEquals(CommentItems[searchIndex].Mention, mention)
                        || string.Equals(CommentItems[searchIndex].Mention.Id, mention.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        existingIndex = searchIndex;
                        break;
                    }
                }

                if (existingIndex >= 0)
                {
                    var existingItem = CommentItems[existingIndex];
                    if (ReferenceEquals(existingItem.Mention, mention))
                    {
                        existingItem.IsSelected = shouldBeSelected;
                        if (existingIndex != targetIndex)
                        {
                            CommentItems.Move(existingIndex, targetIndex);
                        }
                    }
                    else
                    {
                        existingItem.PropertyChanged -= OnCommentItemPropertyChanged;
                        var replacement = new WorkspaceCommentSelectionItem(mention, shouldBeSelected);
                        replacement.PropertyChanged += OnCommentItemPropertyChanged;
                        CommentItems[existingIndex] = replacement;
                        if (existingIndex != targetIndex)
                        {
                            CommentItems.Move(existingIndex, targetIndex);
                        }
                    }
                }
                else
                {
                    var newItem = new WorkspaceCommentSelectionItem(mention, shouldBeSelected);
                    newItem.PropertyChanged += OnCommentItemPropertyChanged;
                    CommentItems.Insert(targetIndex, newItem);
                }
            }

            for (var i = CommentItems.Count - 1; i >= _mentions.Count; i--)
            {
                CommentItems[i].PropertyChanged -= OnCommentItemPropertyChanged;
                CommentItems.RemoveAt(i);
            }
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }
    }

    private void UpdateSelectionBatch(Func<WorkspaceCommentSelectionItem, bool> selector)
    {
        var anyChanged = false;
        _suppressSelectionNotifications = true;
        try
        {
            foreach (var item in CommentItems)
            {
                var next = selector(item);
                if (item.IsSelected != next)
                {
                    item.IsSelected = next;
                    anyChanged = true;
                }
            }
        }
        finally
        {
            _suppressSelectionNotifications = false;
        }

        if (anyChanged)
        {
            NotifySelectionPropertiesChanged();
        }
    }

    private void DetachCommentItems()
    {
        foreach (var item in CommentItems)
        {
            item.PropertyChanged -= OnCommentItemPropertyChanged;
        }

        CommentItems.Clear();
    }

    private void OnCommentItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _suppressSelectionNotifications)
        {
            return;
        }

        if (e.PropertyName is nameof(WorkspaceCommentSelectionItem.IsSelected))
        {
            NotifySelectionPropertiesChanged();
        }
    }

    private void NotifySelectionPropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelectedItems));
        OnPropertyChanged(nameof(SelectedCountLabel));
    }

    private void NotifyActiveCommentChanged()
    {
        OnPropertyChanged(nameof(ActiveIndex));
        OnPropertyChanged(nameof(ActiveMention));
        OnPropertyChanged(nameof(PositionLabel));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
    }

    private void NotifyAllGroupPropertiesChanged()
    {
        OnPropertyChanged(nameof(Mentions));
        OnPropertyChanged(nameof(LatestMention));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(IsGrouped));
        OnPropertyChanged(nameof(CountBadgeText));
        OnPropertyChanged(nameof(CountTooltip));
        OnPropertyChanged(nameof(CommentsHeaderLabel));
        OnPropertyChanged(nameof(BackToCommentsLabel));
        OnPropertyChanged(nameof(IsUnread));
        OnPropertyChanged(nameof(HasAnyArchived));
        OnPropertyChanged(nameof(HasAnyUnarchived));
        OnPropertyChanged(nameof(SourceKind));
        OnPropertyChanged(nameof(SourceBadgeText));
        OnPropertyChanged(nameof(ItemReference));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(MentionedAtUtc));
        OnPropertyChanged(nameof(AuthorDisplayName));
        OnPropertyChanged(nameof(Snippet));
        OnPropertyChanged(nameof(HasTriageCategory));
        OnPropertyChanged(nameof(TriageCategory));
        OnPropertyChanged(nameof(TriageBadgeText));
        NotifySelectionPropertiesChanged();
        NotifyActiveCommentChanged();
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
