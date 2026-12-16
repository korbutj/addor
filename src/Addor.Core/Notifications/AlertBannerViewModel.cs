using System.ComponentModel;

namespace Addor.Core.Notifications;

/// <summary>
/// View-model for a single corner alert banner displaying one or more grouped mention notifications and their actions.
/// </summary>
public sealed class AlertBannerViewModel : INotifyPropertyChanged
{
    private readonly Action<string>? _onOpen;
    private readonly Action<string>? _onDismiss;
    private readonly Action<string, TimeSpan>? _onSnooze;
    private readonly Action<string, bool>? _onPeekToggled;
    private readonly Action<string>? _onRetargetToClaude;

    private readonly List<MentionNotificationViewModel> _mentions = [];
    private MentionNotificationViewModel _fallbackMention;
    private int _selectedCommentIndex;
    private DateTimeOffset _lastNowUtc;
    private string _previewText = string.Empty;
    private string _fullMessage = string.Empty;
    private bool _hasPeekableMessage;
    private string _relativeTimestamp = string.Empty;
    private int _queuedOverflowCount;

    public AlertBannerViewModel(
        MentionNotificationViewModel mention,
        DateTimeOffset nowUtc,
        Action<string>? onOpen = null,
        Action<string>? onDismiss = null,
        Action<string, TimeSpan>? onSnooze = null,
        Action<string, bool>? onPeekToggled = null,
        Action<string>? onRetargetToClaude = null)
        : this(
            [mention ?? throw new ArgumentNullException(nameof(mention))],
            nowUtc,
            onOpen,
            onDismiss,
            onSnooze,
            onPeekToggled,
            onRetargetToClaude)
    {
    }

    public AlertBannerViewModel(
        IEnumerable<MentionNotificationViewModel> mentions,
        DateTimeOffset nowUtc,
        Action<string>? onOpen = null,
        Action<string>? onDismiss = null,
        Action<string, TimeSpan>? onSnooze = null,
        Action<string, bool>? onPeekToggled = null,
        Action<string>? onRetargetToClaude = null)
    {
        ArgumentNullException.ThrowIfNull(mentions);

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in mentions)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            if (seenIds.Add(item.Id.Trim()))
            {
                _mentions.Add(item);
            }
        }

        if (_mentions.Count == 0)
        {
            throw new ArgumentException("At least one valid notification is required.", nameof(mentions));
        }

        _fallbackMention = _mentions[0];
        _selectedCommentIndex = 0;
        _lastNowUtc = nowUtc;
        _onOpen = onOpen;
        _onDismiss = onDismiss;
        _onSnooze = onSnooze;
        _onPeekToggled = onPeekToggled;
        _onRetargetToClaude = onRetargetToClaude;

        RecomputeSelectedCommentFields();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? OpenRequested;

    public event EventHandler? DismissRequested;

    public event EventHandler<TimeSpan>? SnoozeRequested;

    public event EventHandler<bool>? PeekExpandedChanged;

    public IReadOnlyList<MentionNotificationViewModel> Mentions => _mentions;

    public MentionNotificationViewModel Mention =>
        _mentions.Count > 0 ? _mentions[_selectedCommentIndex] : _fallbackMention;

    public bool IsGrouped => _mentions.Count > 1;

    public int TotalCommentCount => _mentions.Count;

    public int SelectedCommentIndex => _selectedCommentIndex;

    public string PositionLabel =>
        _mentions.Count == 0 ? "0 / 0" : $"{_selectedCommentIndex + 1} / {_mentions.Count}";

    public bool CanGoPrevious => _mentions.Count > 1 && _selectedCommentIndex > 0;

    public bool CanGoNext => _mentions.Count > 1 && _selectedCommentIndex < _mentions.Count - 1;

    public string Id => Mention.Id;

    public NotificationSourceKind SourceKind => Mention.SourceKind;

    public string SourceBadgeText => Mention.SourceBadgeText;

    public NotificationTriageCategory TriageCategory => Mention.TriageCategory;

    public bool HasTriageCategory => Mention.HasTriageCategory;

    public string TriageBadgeText => Mention.TriageBadgeText;

    public IReadOnlyList<string> Tags => Mention.Tags;

    public bool HasTags => Mention.HasTags;

    public string ItemReference => Mention.ItemReference;

    public string Title => Mention.Title;

    public string AuthorDisplayName => Mention.AuthorDisplayName;

    public string PreviewText => _previewText;

    public string FullMessage => _fullMessage;

    public bool HasPeekableMessage => _hasPeekableMessage;

    public bool IsPeekExpanded { get; private set; }

    public string PeekButtonText => IsPeekExpanded ? "Hide" : "Peek";

    public string RelativeTimestamp => _relativeTimestamp;

    public int QueuedOverflowCount => _queuedOverflowCount;

    public bool HasOverflow => _queuedOverflowCount > 0;

    public string OverflowText => _queuedOverflowCount > 0
        ? $"+{_queuedOverflowCount} more queued"
        : string.Empty;

    public bool ContainsMention(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        var normalized = mentionId.Trim();
        return _mentions.Any(m => string.Equals(m.Id.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public void NextComment()
    {
        if (CanGoNext)
        {
            SelectComment(_selectedCommentIndex + 1);
        }
    }

    public void PreviousComment()
    {
        if (CanGoPrevious)
        {
            SelectComment(_selectedCommentIndex - 1);
        }
    }

    public void SelectComment(int index)
    {
        if (index < 0 || index >= _mentions.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Comment index is out of range.");
        }

        if (index == _selectedCommentIndex)
        {
            return;
        }

        _selectedCommentIndex = index;
        _fallbackMention = _mentions[index];
        RecomputeSelectedCommentFields();

        if (IsPeekExpanded && !_hasPeekableMessage)
        {
            SetPeekExpanded(false);
        }

        RaiseSelectedCommentAndNavigationChanged();
    }

    public int MergeNotifications(IEnumerable<MentionNotificationViewModel> notifications, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(notifications);

        var existingIds = new HashSet<string>(
            _mentions.Select(m => m.Id.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var addedCount = 0;
        foreach (var item in notifications)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            if (existingIds.Add(item.Id.Trim()))
            {
                _mentions.Add(item);
                addedCount++;
            }
        }

        if (nowUtc.HasValue)
        {
            RefreshTimestamp(nowUtc.Value);
        }

        if (addedCount > 0)
        {
            RaiseGroupStructureChanged();
        }

        return addedCount;
    }

    public bool RemoveNotification(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        var normalized = mentionId.Trim();
        var removedIndex = _mentions.FindIndex(
            m => string.Equals(m.Id.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
        if (removedIndex < 0)
        {
            return false;
        }

        _mentions.RemoveAt(removedIndex);

        if (_mentions.Count == 0)
        {
            _selectedCommentIndex = 0;
            if (IsPeekExpanded)
            {
                SetPeekExpanded(false);
            }

            RaiseGroupStructureChanged();
            OnPropertyChanged(nameof(SelectedCommentIndex));
            return true;
        }

        if (removedIndex < _selectedCommentIndex)
        {
            _selectedCommentIndex--;
            RaiseGroupStructureChanged();
            OnPropertyChanged(nameof(SelectedCommentIndex));
            return true;
        }

        if (removedIndex == _selectedCommentIndex)
        {
            _selectedCommentIndex = Math.Min(_selectedCommentIndex, _mentions.Count - 1);
            _fallbackMention = _mentions[_selectedCommentIndex];
            RecomputeSelectedCommentFields();

            if (IsPeekExpanded && !_hasPeekableMessage)
            {
                SetPeekExpanded(false);
            }

            RaiseGroupStructureChanged();
            RaiseSelectedCommentAndNavigationChanged();
            return true;
        }

        RaiseGroupStructureChanged();
        return true;
    }

    public void Open()
    {
        _onOpen?.Invoke(Id);
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dismiss()
    {
        _onDismiss?.Invoke(Id);
        DismissRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Snooze5Minutes() => Snooze(TimeSpan.FromMinutes(5));

    public void Snooze15Minutes() => Snooze(TimeSpan.FromMinutes(15));

    public void Snooze30Minutes() => Snooze(TimeSpan.FromMinutes(30));

    public void Snooze(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Snooze duration cannot be negative.");
        }

        _onSnooze?.Invoke(Id, duration);
        SnoozeRequested?.Invoke(this, duration);
    }

    public bool CanRetargetToClaude => _onRetargetToClaude is not null;

    public void RetargetToClaude()
    {
        _onRetargetToClaude?.Invoke(Id);
    }

    public void TogglePeek() => SetPeekExpanded(!IsPeekExpanded);

    public void SetPeekExpanded(bool expanded)
    {
        var target = expanded && _hasPeekableMessage;
        if (IsPeekExpanded == target)
        {
            return;
        }

        IsPeekExpanded = target;
        OnPropertyChanged(nameof(IsPeekExpanded));
        OnPropertyChanged(nameof(PeekButtonText));
        _onPeekToggled?.Invoke(Id, IsPeekExpanded);
        PeekExpandedChanged?.Invoke(this, IsPeekExpanded);
    }

    public void UpdateOverflowCount(int count)
    {
        var normalized = Math.Max(0, count);
        if (_queuedOverflowCount == normalized)
        {
            return;
        }

        var hadOverflow = HasOverflow;
        _queuedOverflowCount = normalized;
        OnPropertyChanged(nameof(QueuedOverflowCount));
        if (hadOverflow != HasOverflow)
        {
            OnPropertyChanged(nameof(HasOverflow));
        }

        OnPropertyChanged(nameof(OverflowText));
    }

    public void RefreshTimestamp(DateTimeOffset nowUtc)
    {
        _lastNowUtc = nowUtc;
        var formatted = AlertBannerLayoutCalculator.FormatRelativeTimestamp(Mention.MentionedAtUtc, nowUtc);
        if (string.Equals(_relativeTimestamp, formatted, StringComparison.Ordinal))
        {
            return;
        }

        _relativeTimestamp = formatted;
        OnPropertyChanged(nameof(RelativeTimestamp));
    }

    private void RecomputeSelectedCommentFields()
    {
        var current = Mention;
        _previewText = AlertBannerLayoutCalculator.SanitizePreview(current.Snippet);
        _fullMessage = string.IsNullOrWhiteSpace(current.FullMessage)
            ? string.Empty
            : current.FullMessage.Trim();
        _hasPeekableMessage = !string.IsNullOrWhiteSpace(_fullMessage)
            && (_fullMessage.Contains('\n')
                || _fullMessage.Contains('\r')
                || !string.Equals(_fullMessage, _previewText, StringComparison.Ordinal));
        _relativeTimestamp = AlertBannerLayoutCalculator.FormatRelativeTimestamp(current.MentionedAtUtc, _lastNowUtc);
    }

    private void RaiseGroupStructureChanged()
    {
        OnPropertyChanged(nameof(Mentions));
        OnPropertyChanged(nameof(TotalCommentCount));
        OnPropertyChanged(nameof(IsGrouped));
        OnPropertyChanged(nameof(PositionLabel));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
    }

    private void RaiseSelectedCommentAndNavigationChanged()
    {
        OnPropertyChanged(nameof(SelectedCommentIndex));
        OnPropertyChanged(nameof(PositionLabel));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(Mention));
        OnPropertyChanged(nameof(Id));
        OnPropertyChanged(nameof(SourceKind));
        OnPropertyChanged(nameof(SourceBadgeText));
        OnPropertyChanged(nameof(TriageCategory));
        OnPropertyChanged(nameof(HasTriageCategory));
        OnPropertyChanged(nameof(TriageBadgeText));
        OnPropertyChanged(nameof(Tags));
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(ItemReference));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AuthorDisplayName));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(FullMessage));
        OnPropertyChanged(nameof(HasPeekableMessage));
        OnPropertyChanged(nameof(RelativeTimestamp));
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
