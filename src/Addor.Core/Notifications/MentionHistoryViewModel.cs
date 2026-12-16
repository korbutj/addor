using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Addor.Core.Triage;

namespace Addor.Core.Notifications;

/// <summary>
/// Filter modes available in the mention history popover.
/// </summary>
public enum MentionHistoryFilter
{
    All,
    Unread,
    Ai,
    H00man
}

/// <summary>
/// View-model driving the tray-accessible mention history popover, synchronized live with <see cref="INotificationService"/>.
/// </summary>
public sealed class MentionHistoryViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly INotificationService _notificationService;
    private readonly INotificationTriageService? _triageService;

    private MentionHistoryFilter _selectedFilter = MentionHistoryFilter.All;
    private int _lastUnreadCount;
    private int _lastTotalCount;
    private int _lastAiCount;
    private int _lastH00manCount;
    private bool _lastIsEmpty;
    private bool _disposed;

    public MentionHistoryViewModel(
        INotificationService notificationService,
        INotificationTriageService? triageService = null)
    {
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _triageService = triageService;

        _notificationService.Mentions.CollectionChanged += OnMentionsCollectionChanged;
        _notificationService.MentionStateChanged += OnMentionStateChanged;
        _notificationService.UnreadCountChanged += OnUnreadCountChanged;

        TogglePeekCommand = new RelayCommand(ExecuteTogglePeekCommand, CanExecuteTogglePeekCommand);

        _lastUnreadCount = _notificationService.UnreadCount;
        _lastTotalCount = TotalCount;
        _lastAiCount = AiCount;
        _lastH00manCount = H00manCount;
        RefreshFilteredMentions(notifyEmptyChanged: false);
        _lastIsEmpty = FilteredMentions.Count == 0;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MentionHistoryFilter SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (_selectedFilter == value)
            {
                return;
            }

            _selectedFilter = value;
            OnPropertyChanged(nameof(SelectedFilter));
            OnPropertyChanged(nameof(IsAllFilterSelected));
            OnPropertyChanged(nameof(IsUnreadFilterSelected));
            OnPropertyChanged(nameof(IsAiFilterSelected));
            OnPropertyChanged(nameof(IsH00manFilterSelected));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateMessage));
            // Collapse any expanded peeks on items that leave FilteredMentions while preserving visible ones.
            RefreshFilteredMentions();
        }
    }

    public bool IsAllFilterSelected => _selectedFilter == MentionHistoryFilter.All;

    public bool IsUnreadFilterSelected => _selectedFilter == MentionHistoryFilter.Unread;

    public bool IsAiFilterSelected => _selectedFilter == MentionHistoryFilter.Ai;

    public bool IsH00manFilterSelected => _selectedFilter == MentionHistoryFilter.H00man;

    public int TotalCount => _notificationService.Mentions.Count(m => !m.IsArchived);

    public int UnreadCount => _notificationService.UnreadCount;

    public int AiCount => _notificationService.Mentions.Count(m => !m.IsArchived && m.TriageCategory == NotificationTriageCategory.Ai);

    public int H00manCount => _notificationService.Mentions.Count(m => !m.IsArchived && m.TriageCategory == NotificationTriageCategory.H00man);

    public bool HasUnread => UnreadCount > 0;

    public bool IsCategorizeAvailable => _triageService is not null;

    public ObservableCollection<MentionNotificationViewModel> FilteredMentions { get; } = [];

    public ICommand TogglePeekCommand { get; }

    public bool IsEmpty => FilteredMentions.Count == 0;

    public string EmptyStateTitle => _selectedFilter switch
    {
        MentionHistoryFilter.Unread => "All caught up!",
        MentionHistoryFilter.Ai => "No AI mentions",
        MentionHistoryFilter.H00man => "No H00man mentions",
        _ => "No mentions yet"
    };

    public string EmptyStateMessage => _selectedFilter switch
    {
        MentionHistoryFilter.Unread => "No unread mentions.",
        MentionHistoryFilter.Ai => "No mentions triaged as AI.",
        MentionHistoryFilter.H00man => "No mentions triaged as H00man.",
        _ => "Work item and pull request mentions will appear here."
    };

    public void SetFilter(MentionHistoryFilter filter)
    {
        if (_disposed)
        {
            return;
        }

        SelectedFilter = filter;
    }

    public void OpenMention(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return;
        }

        _notificationService.OpenMention(mentionId);
    }

    public void ToggleRead(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return;
        }

        var mention = _notificationService.FindById(mentionId);
        if (mention is null)
        {
            return;
        }

        if (mention.IsUnread)
        {
            _notificationService.MarkRead(mention.Id);
        }
        else
        {
            _notificationService.MarkUnread(mention.Id);
        }
    }

    public void TogglePeek(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return;
        }

        var mention = _notificationService.FindById(mentionId);
        mention?.TogglePeek();
    }

    public void MarkAllRead()
    {
        if (_disposed)
        {
            return;
        }

        _notificationService.MarkAllRead();
    }

    public Task RetriageItemAsync(string mentionId, CancellationToken cancellationToken = default)
    {
        if (_disposed || _triageService is null || string.IsNullOrWhiteSpace(mentionId))
        {
            return Task.CompletedTask;
        }

        return _triageService.RetriageItemAsync(mentionId, cancellationToken: cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notificationService.Mentions.CollectionChanged -= OnMentionsCollectionChanged;
        _notificationService.MentionStateChanged -= OnMentionStateChanged;
        _notificationService.UnreadCountChanged -= OnUnreadCountChanged;
    }

    private void OnMentionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RefreshFilteredMentions();
        NotifyCountsIfChanged();
    }

    private void OnMentionStateChanged(object? sender, MentionStateChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RefreshFilteredMentions();
        NotifyCountsIfChanged();
    }

    private void OnUnreadCountChanged(object? sender, UnreadCountChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        NotifyCountsIfChanged();
    }

    private void NotifyCountsIfChanged()
    {
        var currentTotal = TotalCount;
        if (_lastTotalCount != currentTotal)
        {
            _lastTotalCount = currentTotal;
            OnPropertyChanged(nameof(TotalCount));
        }

        var currentUnread = _notificationService.UnreadCount;
        if (_lastUnreadCount != currentUnread)
        {
            var wasHasUnread = _lastUnreadCount > 0;
            _lastUnreadCount = currentUnread;
            OnPropertyChanged(nameof(UnreadCount));

            if (wasHasUnread != (currentUnread > 0))
            {
                OnPropertyChanged(nameof(HasUnread));
            }
        }

        var currentAi = AiCount;
        if (_lastAiCount != currentAi)
        {
            _lastAiCount = currentAi;
            OnPropertyChanged(nameof(AiCount));
        }

        var currentH00man = H00manCount;
        if (_lastH00manCount != currentH00man)
        {
            _lastH00manCount = currentH00man;
            OnPropertyChanged(nameof(H00manCount));
        }
    }

    private void RefreshFilteredMentions(bool notifyEmptyChanged = true)
    {
        var activeMentions = _notificationService.Mentions.Where(m => !m.IsArchived);
        var desired = _selectedFilter switch
        {
            MentionHistoryFilter.Unread => activeMentions.Where(m => m.IsUnread).ToList(),
            MentionHistoryFilter.Ai => activeMentions.Where(m => m.TriageCategory == NotificationTriageCategory.Ai).ToList(),
            MentionHistoryFilter.H00man => activeMentions.Where(m => m.TriageCategory == NotificationTriageCategory.H00man).ToList(),
            _ => activeMentions.ToList()
        };

        var desiredSet = new HashSet<MentionNotificationViewModel>(desired);

        for (var i = FilteredMentions.Count - 1; i >= 0; i--)
        {
            var existing = FilteredMentions[i];
            if (!desiredSet.Contains(existing))
            {
                existing.CollapsePeek();
                FilteredMentions.RemoveAt(i);
            }
        }

        for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var item = desired[targetIndex];
            if (targetIndex < FilteredMentions.Count && ReferenceEquals(FilteredMentions[targetIndex], item))
            {
                continue;
            }

            var existingIndex = -1;
            for (var searchIndex = targetIndex + 1; searchIndex < FilteredMentions.Count; searchIndex++)
            {
                if (ReferenceEquals(FilteredMentions[searchIndex], item))
                {
                    existingIndex = searchIndex;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                FilteredMentions.Move(existingIndex, targetIndex);
            }
            else
            {
                FilteredMentions.Insert(targetIndex, item);
            }
        }

        var isEmptyNow = FilteredMentions.Count == 0;
        if (notifyEmptyChanged && _lastIsEmpty != isEmptyNow)
        {
            _lastIsEmpty = isEmptyNow;
            OnPropertyChanged(nameof(IsEmpty));
        }
        else
        {
            _lastIsEmpty = isEmptyNow;
        }
    }

    private bool CanExecuteTogglePeekCommand(object? parameter) => !_disposed && parameter switch
    {
        MentionNotificationViewModel mention => mention.HasPeekableMessage,
        string mentionId => !string.IsNullOrWhiteSpace(mentionId)
            && (_notificationService.FindById(mentionId)?.HasPeekableMessage ?? false),
        _ => false
    };

    private void ExecuteTogglePeekCommand(object? parameter)
    {
        if (_disposed)
        {
            return;
        }

        switch (parameter)
        {
            case MentionNotificationViewModel mention:
                TogglePeek(mention.Id);
                break;
            case string mentionId:
                TogglePeek(mentionId);
                break;
        }
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
