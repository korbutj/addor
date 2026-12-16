using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Addor.Core.Triage;

namespace Addor.Core.Notifications;

/// <summary>
/// Primary tab filters available in the full-size Notification Workspace window.
/// </summary>
public enum NotificationWorkspaceTab
{
    All,
    Unread,
    Ai,
    H00man,
    Archived
}

/// <summary>
/// Source-kind filter options available in the Notification Workspace window.
/// </summary>
public enum NotificationWorkspaceSourceFilter
{
    All,
    WorkItem,
    WorkItemAssignment,
    PullRequest,
    PullRequestReviewer,
    OwnedPullRequestComment
}

/// <summary>
/// Display option for binding source-kind filter choices in UI controls.
/// </summary>
public sealed record NotificationSourceFilterOption(NotificationWorkspaceSourceFilter Value, string DisplayName);

/// <summary>
/// Active detail-pane presentation mode for a selected workspace group.
/// </summary>
public enum WorkspaceDetailMode
{
    GroupList,
    CommentPreview
}

/// <summary>
/// Platform-agnostic view-model driving the full-size Notification Workspace window,
/// synchronized live with <see cref="INotificationService"/>.
/// </summary>
public sealed class NotificationWorkspaceViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly INotificationService _notificationService;
    private readonly INotificationTriageService? _triageService;

    private NotificationWorkspaceTab _selectedTab = NotificationWorkspaceTab.All;
    private NotificationWorkspaceSourceFilter _selectedSourceFilter = NotificationWorkspaceSourceFilter.All;
    private string _searchQuery = string.Empty;
    private NotificationWorkspaceGroupViewModel? _selectedGroup;
    private MentionNotificationViewModel? _selectedMention;
    private WorkspaceDetailMode _detailMode = WorkspaceDetailMode.GroupList;
    private bool _syncingSelection;

    private int _lastTotalCount;
    private int _lastUnreadCount;
    private int _lastAiCount;
    private int _lastH00manCount;
    private int _lastArchivedCount;
    private bool _lastIsEmpty;
    private bool _disposed;

    public NotificationWorkspaceViewModel(
        INotificationService notificationService,
        INotificationTriageService? triageService = null,
        MentionHistoryFilter initialFilter = MentionHistoryFilter.All,
        string? initialMentionId = null)
    {
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _triageService = triageService;

        _notificationService.Mentions.CollectionChanged += OnMentionsCollectionChanged;
        _notificationService.MentionStateChanged += OnMentionStateChanged;
        _notificationService.UnreadCountChanged += OnUnreadCountChanged;

        OpenSelectedCommand = new RelayCommand(_ => OpenSelected(), _ => !_disposed && _selectedMention is not null);
        ToggleReadSelectedCommand = new RelayCommand(_ => ToggleReadSelected(), _ => !_disposed && _selectedMention is not null);
        ToggleArchiveSelectedCommand = new RelayCommand(_ => ToggleArchiveSelected(), _ => !_disposed && _selectedMention is not null);
        MarkAllReadCommand = new RelayCommand(_ => MarkAllRead(), _ => !_disposed && HasUnread);
        RetriageSelectedCommand = new RelayCommand(_ => _ = RetriageSelectedAsync(), _ => !_disposed && IsCategorizeAvailable && _selectedMention is not null);
        ClearSearchCommand = new RelayCommand(_ => ClearSearch(), _ => !_disposed && HasSearchQuery);
        PreviousCommentCommand = new RelayCommand(_ => PreviousComment(), _ => !_disposed && CanGoPreviousComment);
        NextCommentCommand = new RelayCommand(_ => NextComment(), _ => !_disposed && CanGoNextComment);
        MarkGroupReadCommand = new RelayCommand(_ => MarkGroupRead(), _ => !_disposed && CanMarkGroupRead);
        ToggleArchiveGroupCommand = new RelayCommand(_ => ToggleArchiveGroup(), _ => !_disposed && CanArchiveGroup);
        OpenCommentPreviewCommand = new RelayCommand(ExecuteOpenCommentPreview, CanExecuteOpenCommentPreview);
        BackToGroupListCommand = new RelayCommand(_ => BackToGroupList(), _ => !_disposed && CanNavigateBackToGroupList);
        SelectAllCommentsCommand = new RelayCommand(_ => SelectAllGroupComments(), _ => !_disposed && _selectedGroup is not null);
        SelectMinorCommentsCommand = new RelayCommand(_ => SelectMinorGroupComments(), _ => !_disposed && _selectedGroup is not null);
        ClearSelectionCommand = new RelayCommand(_ => ClearGroupCommentSelection(), _ => !_disposed && HasCheckedComments);

        _selectedTab = MapFilter(initialFilter);
        RefreshCountsCache();
        RefreshFilteredMentions(notifyEmptyChanged: false, preserveSelection: false);
        _lastIsEmpty = FilteredMentions.Count == 0;

        if (!string.IsNullOrWhiteSpace(initialMentionId))
        {
            SelectById(initialMentionId);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static IReadOnlyList<NotificationSourceFilterOption> SourceFilterOptions { get; } =
    [
        new(NotificationWorkspaceSourceFilter.All, "All Sources"),
        new(NotificationWorkspaceSourceFilter.WorkItem, "Work Item"),
        new(NotificationWorkspaceSourceFilter.WorkItemAssignment, "Assignment"),
        new(NotificationWorkspaceSourceFilter.PullRequest, "PR"),
        new(NotificationWorkspaceSourceFilter.PullRequestReviewer, "PR Review"),
        new(NotificationWorkspaceSourceFilter.OwnedPullRequestComment, "PR Comment")
    ];

    public NotificationWorkspaceTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (_selectedTab == value)
            {
                return;
            }

            _selectedTab = value;
            OnPropertyChanged(nameof(SelectedTab));
            OnPropertyChanged(nameof(IsAllTabSelected));
            OnPropertyChanged(nameof(IsUnreadTabSelected));
            OnPropertyChanged(nameof(IsAiTabSelected));
            OnPropertyChanged(nameof(IsH00manTabSelected));
            OnPropertyChanged(nameof(IsArchivedTabSelected));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateMessage));
            RefreshFilteredMentions();
        }
    }

    public bool IsAllTabSelected => _selectedTab == NotificationWorkspaceTab.All;

    public bool IsUnreadTabSelected => _selectedTab == NotificationWorkspaceTab.Unread;

    public bool IsAiTabSelected => _selectedTab == NotificationWorkspaceTab.Ai;

    public bool IsH00manTabSelected => _selectedTab == NotificationWorkspaceTab.H00man;

    public bool IsArchivedTabSelected => _selectedTab == NotificationWorkspaceTab.Archived;

    public NotificationWorkspaceSourceFilter SelectedSourceFilter
    {
        get => _selectedSourceFilter;
        set
        {
            if (_selectedSourceFilter == value)
            {
                return;
            }

            _selectedSourceFilter = value;
            OnPropertyChanged(nameof(SelectedSourceFilter));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateMessage));
            RefreshFilteredMentions();
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            var normalized = value ?? string.Empty;
            if (string.Equals(_searchQuery, normalized, StringComparison.Ordinal))
            {
                return;
            }

            var hadSearch = HasSearchQuery;
            _searchQuery = normalized;
            OnPropertyChanged(nameof(SearchQuery));
            if (hadSearch != HasSearchQuery)
            {
                OnPropertyChanged(nameof(HasSearchQuery));
                ((RelayCommand)ClearSearchCommand).RaiseCanExecuteChanged();
            }

            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateMessage));
            RefreshFilteredMentions();
        }
    }

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(_searchQuery);

    public NotificationWorkspaceGroupViewModel? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (ReferenceEquals(_selectedGroup, value))
            {
                return;
            }

            if (_selectedGroup is not null)
            {
                _selectedGroup.PropertyChanged -= OnSelectedGroupPropertyChanged;
            }

            var previousDetailMode = _detailMode;
            _selectedGroup = value;
            if (_selectedGroup is not null)
            {
                _selectedGroup.ApplyDefaultSelection();
                _selectedGroup.PropertyChanged += OnSelectedGroupPropertyChanged;
                _detailMode = _selectedGroup.IsGrouped
                    ? WorkspaceDetailMode.GroupList
                    : WorkspaceDetailMode.CommentPreview;
            }
            else
            {
                _detailMode = WorkspaceDetailMode.GroupList;
            }

            if (!_syncingSelection)
            {
                _syncingSelection = true;
                try
                {
                    SetSelectedMentionCore(_selectedGroup?.ActiveMention);
                }
                finally
                {
                    _syncingSelection = false;
                }
            }

            OnPropertyChanged(nameof(SelectedGroup));
            if (previousDetailMode != _detailMode)
            {
                OnPropertyChanged(nameof(DetailMode));
            }

            NotifySelectedGroupProperties();
            NotifyDetailModeProperties();
            NotifyRetargetProperties();
            RaiseGroupCommandCanExecuteChanged();
        }
    }

    public MentionNotificationViewModel? SelectedMention
    {
        get => _selectedMention;
        set
        {
            if (ReferenceEquals(_selectedMention, value)
                && (value is null || (_selectedGroup is not null && ReferenceEquals(_selectedGroup.ActiveMention, value))))
            {
                return;
            }

            if (!_syncingSelection)
            {
                _syncingSelection = true;
                try
                {
                    if (value is null)
                    {
                        SelectedGroup = null;
                        SetSelectedMentionCore(null);
                    }
                    else
                    {
                        var group = FindGroupContaining(value);
                        if (group is not null)
                        {
                            group.SelectMention(value);
                            SelectedGroup = group;
                            SetSelectedMentionCore(group.ActiveMention);
                        }
                        else
                        {
                            SetSelectedMentionCore(value);
                        }
                    }
                }
                finally
                {
                    _syncingSelection = false;
                }

                return;
            }

            SetSelectedMentionCore(value);
        }
    }

    public bool HasSelection => _selectedMention is not null;

    public WorkspaceDetailMode DetailMode
    {
        get => _detailMode;
        private set
        {
            if (_detailMode == value)
            {
                return;
            }

            _detailMode = value;
            OnPropertyChanged(nameof(DetailMode));
            NotifyDetailModeProperties();
            NotifyRetargetProperties();
            RaiseGroupCommandCanExecuteChanged();
        }
    }

    public bool IsGroupListMode => HasSelection && IsSelectedGroupMultiItem && _detailMode == WorkspaceDetailMode.GroupList;

    public bool IsCommentPreviewMode => HasSelection && (!IsSelectedGroupMultiItem || _detailMode == WorkspaceDetailMode.CommentPreview);

    public bool CanNavigateBackToGroupList => IsCommentPreviewMode && IsSelectedGroupMultiItem;

    public bool IsSelectedGroupMultiItem => _selectedGroup?.IsGrouped == true;

    public string SelectedGroupPositionLabel => _selectedGroup?.PositionLabel ?? string.Empty;

    public int CheckedCommentCount => _selectedGroup?.SelectedCount ?? 0;

    public bool HasCheckedComments => CheckedCommentCount > 0;

    public string CheckedCommentsCountLabel => $"{CheckedCommentCount} selected";

    public string SelectedGroupCommentsHeaderLabel => _selectedGroup?.CommentsHeaderLabel ?? string.Empty;

    public string BackToCommentsLabel => _selectedGroup?.BackToCommentsLabel ?? string.Empty;

    public bool CanRetargetToClaude => !_disposed && (HasCheckedComments || (IsCommentPreviewMode && _selectedMention is not null));

    public string RetargetButtonLabel => HasCheckedComments
        ? $"Re-target Selected ({CheckedCommentCount}) to Claude"
        : "Re-target to Claude";

    public string RetargetButtonTooltip
    {
        get
        {
            if (HasCheckedComments)
            {
                return $"Re-target {CheckedCommentCount} selected comment(s) to Claude Code";
            }

            if (IsCommentPreviewMode && _selectedMention is not null)
            {
                return "Re-target this comment to Claude Code";
            }

            return "Check one or more comments or open a comment to re-target to Claude Code";
        }
    }

    public bool CanGoPreviousComment => _selectedGroup?.CanGoPrevious == true;

    public bool CanGoNextComment => _selectedGroup?.CanGoNext == true;

    public bool CanMarkGroupRead => !_disposed && _selectedGroup is { IsGrouped: true, IsUnread: true };

    public bool CanArchiveGroup => !_disposed && _selectedGroup is { IsGrouped: true };

    public string SelectedGroupArchiveLabel =>
        _selectedGroup is { HasAnyUnarchived: false, HasAnyArchived: true }
            ? "Unarchive Group"
            : "Archive Group";

    public string SelectedToggleReadLabel => _selectedMention?.IsUnread == true ? "Mark Read" : "Mark Unread";

    public string SelectedArchiveLabel => _selectedMention?.IsArchived == true ? "Unarchive" : "Archive";

    public string SelectedDisplayBody => _selectedMention is null
        ? string.Empty
        : string.IsNullOrWhiteSpace(_selectedMention.FullMessage)
            ? _selectedMention.Snippet
            : _selectedMention.FullMessage;

    public int TotalCount => _notificationService.Mentions.Count(m => !m.IsArchived);

    public int UnreadCount => _notificationService.UnreadCount;

    public int AiCount => _notificationService.Mentions.Count(m => !m.IsArchived && m.TriageCategory == NotificationTriageCategory.Ai);

    public int H00manCount => _notificationService.Mentions.Count(m => !m.IsArchived && m.TriageCategory == NotificationTriageCategory.H00man);

    public int ArchivedCount => _notificationService.Mentions.Count(m => m.IsArchived);

    public bool HasUnread => UnreadCount > 0;

    public bool IsCategorizeAvailable => _triageService is not null;

    public ObservableCollection<MentionNotificationViewModel> FilteredMentions { get; } = [];

    public ObservableCollection<NotificationWorkspaceGroupViewModel> FilteredGroups { get; } = [];

    public bool IsEmpty => FilteredGroups.Count == 0;

    public string EmptyStateTitle
    {
        get
        {
            if (HasSearchQuery || _selectedSourceFilter != NotificationWorkspaceSourceFilter.All)
            {
                return "No matching notifications";
            }

            return _selectedTab switch
            {
                NotificationWorkspaceTab.Unread => "All caught up!",
                NotificationWorkspaceTab.Ai => "No AI notifications",
                NotificationWorkspaceTab.H00man => "No H00man notifications",
                NotificationWorkspaceTab.Archived => "No archived notifications",
                _ => "No notifications yet"
            };
        }
    }

    public string EmptyStateMessage
    {
        get
        {
            if (HasSearchQuery || _selectedSourceFilter != NotificationWorkspaceSourceFilter.All)
            {
                return "Try clearing your search query or adjusting the active filters.";
            }

            return _selectedTab switch
            {
                NotificationWorkspaceTab.Unread => "No unread notifications.",
                NotificationWorkspaceTab.Ai => "No notifications triaged as AI.",
                NotificationWorkspaceTab.H00man => "No notifications triaged as H00man.",
                NotificationWorkspaceTab.Archived => "Archived notifications will appear here.",
                _ => "Work item and pull request notifications will appear here."
            };
        }
    }

    public string DetailEmptyStateTitle => IsEmpty ? EmptyStateTitle : "Select a notification";

    public string DetailEmptyStateMessage => IsEmpty
        ? EmptyStateMessage
        : "Choose a notification from the list to read the full message and take action.";

    public ICommand OpenSelectedCommand { get; }

    public ICommand ToggleReadSelectedCommand { get; }

    public ICommand ToggleArchiveSelectedCommand { get; }

    public ICommand MarkAllReadCommand { get; }

    public ICommand RetriageSelectedCommand { get; }

    public ICommand ClearSearchCommand { get; }

    public ICommand PreviousCommentCommand { get; }

    public ICommand NextCommentCommand { get; }

    public ICommand MarkGroupReadCommand { get; }

    public ICommand ToggleArchiveGroupCommand { get; }

    public ICommand OpenCommentPreviewCommand { get; }

    public ICommand BackToGroupListCommand { get; }

    public ICommand SelectAllCommentsCommand { get; }

    public ICommand SelectMinorCommentsCommand { get; }

    public ICommand ClearSelectionCommand { get; }

    public void InitializeFrom(MentionHistoryFilter filter, string? mentionId = null)
    {
        if (_disposed)
        {
            return;
        }

        _searchQuery = string.Empty;
        _selectedSourceFilter = NotificationWorkspaceSourceFilter.All;
        _selectedTab = MapFilter(filter);

        OnPropertyChanged(nameof(SearchQuery));
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(SelectedSourceFilter));
        OnPropertyChanged(nameof(SelectedTab));
        OnPropertyChanged(nameof(IsAllTabSelected));
        OnPropertyChanged(nameof(IsUnreadTabSelected));
        OnPropertyChanged(nameof(IsAiTabSelected));
        OnPropertyChanged(nameof(IsH00manTabSelected));
        OnPropertyChanged(nameof(IsArchivedTabSelected));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateMessage));
        ((RelayCommand)ClearSearchCommand).RaiseCanExecuteChanged();

        RefreshFilteredMentions(preserveSelection: false);

        if (!string.IsNullOrWhiteSpace(mentionId))
        {
            SelectById(mentionId);
        }
    }

    public void SetTab(NotificationWorkspaceTab tab)
    {
        if (_disposed)
        {
            return;
        }

        SelectedTab = tab;
    }

    public void ClearSearch()
    {
        if (_disposed)
        {
            return;
        }

        SearchQuery = string.Empty;
    }

    public bool SelectById(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        if (TrySelectGroupByMentionId(normalizedId))
        {
            return true;
        }

        var serviceMatch = _notificationService.FindById(normalizedId);
        if (serviceMatch is not null && serviceMatch.IsArchived && _selectedTab != NotificationWorkspaceTab.Archived)
        {
            SelectedTab = NotificationWorkspaceTab.Archived;
            return TrySelectGroupByMentionId(normalizedId);
        }

        return false;
    }

    public void SelectNext()
    {
        if (_disposed || FilteredGroups.Count == 0)
        {
            return;
        }

        if (_selectedGroup is null)
        {
            SelectedGroup = FilteredGroups[0];
            return;
        }

        var index = FilteredGroups.IndexOf(_selectedGroup);
        if (index < 0)
        {
            SelectedGroup = FilteredGroups[0];
            return;
        }

        if (index + 1 < FilteredGroups.Count)
        {
            SelectedGroup = FilteredGroups[index + 1];
        }
    }

    public void SelectPrevious()
    {
        if (_disposed || FilteredGroups.Count == 0)
        {
            return;
        }

        if (_selectedGroup is null)
        {
            SelectedGroup = FilteredGroups[^1];
            return;
        }

        var index = FilteredGroups.IndexOf(_selectedGroup);
        if (index < 0)
        {
            SelectedGroup = FilteredGroups[0];
            return;
        }

        if (index > 0)
        {
            SelectedGroup = FilteredGroups[index - 1];
        }
    }

    public bool PreviousComment() =>
        !_disposed && _selectedGroup is not null && _selectedGroup.PreviousComment();

    public bool NextComment() =>
        !_disposed && _selectedGroup is not null && _selectedGroup.NextComment();

    public void SelectComment(int index)
    {
        if (_disposed || _selectedGroup is null)
        {
            return;
        }

        _selectedGroup.SelectComment(index);
    }

    public void OpenCommentPreview(MentionNotificationViewModel mention)
    {
        ArgumentNullException.ThrowIfNull(mention);
        if (_disposed)
        {
            return;
        }

        if (_selectedGroup is not null && _selectedGroup.SelectMention(mention))
        {
            DetailMode = WorkspaceDetailMode.CommentPreview;
            return;
        }

        var group = FindGroupContaining(mention);
        if (group is not null)
        {
            if (!ReferenceEquals(_selectedGroup, group))
            {
                SelectedGroup = group;
            }

            group.SelectMention(mention);
            DetailMode = WorkspaceDetailMode.CommentPreview;
        }
    }

    public void BackToGroupList()
    {
        if (_disposed || _selectedGroup is not { IsGrouped: true })
        {
            return;
        }

        DetailMode = WorkspaceDetailMode.GroupList;
    }

    public void SelectAllGroupComments()
    {
        if (_disposed)
        {
            return;
        }

        _selectedGroup?.SelectAllComments();
    }

    public void SelectMinorGroupComments()
    {
        if (_disposed)
        {
            return;
        }

        _selectedGroup?.SelectMinorComments();
    }

    public void ClearGroupCommentSelection()
    {
        if (_disposed)
        {
            return;
        }

        _selectedGroup?.ClearCommentSelection();
    }

    public IReadOnlyList<MentionNotification> GetRetargetTargets()
    {
        if (_disposed)
        {
            return [];
        }

        if (HasCheckedComments && _selectedGroup is not null)
        {
            return _selectedGroup.GetSelectedMentions()
                .Select(static m => m.ToNotification())
                .ToList();
        }

        if (IsCommentPreviewMode && _selectedMention is not null)
        {
            return [_selectedMention.ToNotification()];
        }

        return [];
    }

    public bool OpenSelected() => _selectedMention is not null && OpenMention(_selectedMention.Id);

    public bool OpenMention(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        return _notificationService.OpenMention(mentionId);
    }

    public void ToggleReadSelected()
    {
        if (_selectedMention is not null)
        {
            ToggleRead(_selectedMention.Id);
        }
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

    public void ToggleArchiveSelected()
    {
        if (_selectedMention is null)
        {
            return;
        }

        if (_selectedMention.IsArchived)
        {
            UnarchiveMention(_selectedMention.Id);
        }
        else
        {
            ArchiveMention(_selectedMention.Id);
        }
    }

    public bool ArchiveMention(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        return _notificationService.Archive(mentionId);
    }

    public bool UnarchiveMention(string mentionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mentionId))
        {
            return false;
        }

        return _notificationService.Unarchive(mentionId);
    }

    public int MarkAllRead()
    {
        if (_disposed)
        {
            return 0;
        }

        return _notificationService.MarkAllRead();
    }

    public int MarkGroupRead()
    {
        if (_disposed || _selectedGroup is null)
        {
            return 0;
        }

        var idsToMark = _selectedGroup.Mentions
            .Where(m => m.IsUnread)
            .Select(m => m.Id)
            .ToList();

        var marked = 0;
        foreach (var id in idsToMark)
        {
            if (_notificationService.MarkRead(id))
            {
                marked++;
            }
        }

        return marked;
    }

    public int ToggleArchiveGroup()
    {
        if (_disposed || _selectedGroup is null)
        {
            return 0;
        }

        var shouldArchive = _selectedGroup.HasAnyUnarchived;
        var targetIds = _selectedGroup.Mentions
            .Where(m => shouldArchive ? !m.IsArchived : m.IsArchived)
            .Select(m => m.Id)
            .ToList();

        var updated = 0;
        foreach (var id in targetIds)
        {
            var changed = shouldArchive
                ? _notificationService.Archive(id)
                : _notificationService.Unarchive(id);
            if (changed)
            {
                updated++;
            }
        }

        return updated;
    }

    public Task RetriageSelectedAsync(CancellationToken cancellationToken = default)
    {
        if (_selectedMention is null)
        {
            return Task.CompletedTask;
        }

        return RetriageItemAsync(_selectedMention.Id, cancellationToken);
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

        if (_selectedGroup is not null)
        {
            _selectedGroup.PropertyChanged -= OnSelectedGroupPropertyChanged;
            _selectedGroup = null;
        }

        foreach (var group in FilteredGroups)
        {
            group.Dispose();
        }

        FilteredGroups.Clear();

        if (_selectedMention is not null)
        {
            _selectedMention.PropertyChanged -= OnSelectedMentionPropertyChanged;
            _selectedMention = null;
        }
    }

    private static NotificationWorkspaceTab MapFilter(MentionHistoryFilter filter) => filter switch
    {
        MentionHistoryFilter.Unread => NotificationWorkspaceTab.Unread,
        MentionHistoryFilter.Ai => NotificationWorkspaceTab.Ai,
        MentionHistoryFilter.H00man => NotificationWorkspaceTab.H00man,
        _ => NotificationWorkspaceTab.All
    };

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

    private void OnSelectedMentionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.PropertyName is nameof(MentionNotificationViewModel.IsRead)
            or nameof(MentionNotificationViewModel.IsUnread)
            or nameof(MentionNotificationViewModel.IsArchived))
        {
            NotifySelectedActionProperties();
        }
    }

    private void RefreshCountsCache()
    {
        _lastTotalCount = TotalCount;
        _lastUnreadCount = UnreadCount;
        _lastAiCount = AiCount;
        _lastH00manCount = H00manCount;
        _lastArchivedCount = ArchivedCount;
    }

    private void NotifyCountsIfChanged()
    {
        var currentTotal = TotalCount;
        if (_lastTotalCount != currentTotal)
        {
            _lastTotalCount = currentTotal;
            OnPropertyChanged(nameof(TotalCount));
        }

        var currentUnread = UnreadCount;
        if (_lastUnreadCount != currentUnread)
        {
            var wasHasUnread = _lastUnreadCount > 0;
            _lastUnreadCount = currentUnread;
            OnPropertyChanged(nameof(UnreadCount));

            if (wasHasUnread != (currentUnread > 0))
            {
                OnPropertyChanged(nameof(HasUnread));
                ((RelayCommand)MarkAllReadCommand).RaiseCanExecuteChanged();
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

        var currentArchived = ArchivedCount;
        if (_lastArchivedCount != currentArchived)
        {
            _lastArchivedCount = currentArchived;
            OnPropertyChanged(nameof(ArchivedCount));
        }
    }

    private void RefreshFilteredMentions(bool notifyEmptyChanged = true, bool preserveSelection = true)
    {
        var previousSelectedId = preserveSelection ? _selectedMention?.Id : null;
        var previousSelectedGroupKey = preserveSelection ? _selectedGroup?.Key : (AlertBannerGroupKey?)null;
        var previousGroupIndex = preserveSelection && _selectedGroup is not null
            ? FilteredGroups.IndexOf(_selectedGroup)
            : -1;

        var desired = _notificationService.Mentions
            .Where(MatchesCurrentFilters)
            .ToList();

        ReconcileFilteredMentions(desired);
        ReconcileFilteredGroups(desired, previousSelectedId);

        if (preserveSelection && (previousSelectedGroupKey.HasValue || previousSelectedId is not null))
        {
            var preservedGroup = previousSelectedGroupKey.HasValue
                ? FilteredGroups.FirstOrDefault(g => g.Key == previousSelectedGroupKey.Value)
                : null;
            preservedGroup ??= previousSelectedId is not null
                ? FilteredGroups.FirstOrDefault(g => g.ContainsId(previousSelectedId))
                : null;

            if (preservedGroup is not null)
            {
                if (previousSelectedId is not null)
                {
                    preservedGroup.SelectMentionById(previousSelectedId);
                }

                SelectedGroup = preservedGroup;
            }
            else if (previousGroupIndex >= 0 && FilteredGroups.Count > 0)
            {
                SelectedGroup = FilteredGroups[Math.Min(previousGroupIndex, FilteredGroups.Count - 1)];
            }
            else
            {
                SelectedGroup = null;
            }
        }

        var isEmptyNow = FilteredGroups.Count == 0;
        if (notifyEmptyChanged && _lastIsEmpty != isEmptyNow)
        {
            _lastIsEmpty = isEmptyNow;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(DetailEmptyStateTitle));
            OnPropertyChanged(nameof(DetailEmptyStateMessage));
        }
        else
        {
            _lastIsEmpty = isEmptyNow;
        }
    }

    private void ReconcileFilteredMentions(List<MentionNotificationViewModel> desired)
    {
        var desiredSet = new HashSet<MentionNotificationViewModel>(desired);

        for (var i = FilteredMentions.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(FilteredMentions[i]))
            {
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
    }

    private void ReconcileFilteredGroups(List<MentionNotificationViewModel> desired, string? preferredActiveId)
    {
        var grouped = AlertBannerGrouper.GroupBatch(desired);
        var desiredKeys = new HashSet<AlertBannerGroupKey>(grouped.Select(g => g.Key));

        for (var i = FilteredGroups.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(FilteredGroups[i].Key))
            {
                var removed = FilteredGroups[i];
                FilteredGroups.RemoveAt(i);
                if (!ReferenceEquals(removed, _selectedGroup))
                {
                    removed.Dispose();
                }
            }
        }

        for (var targetIndex = 0; targetIndex < grouped.Count; targetIndex++)
        {
            var group = grouped[targetIndex];
            var existingIndex = -1;
            for (var i = 0; i < FilteredGroups.Count; i++)
            {
                if (FilteredGroups[i].Key == group.Key)
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                var existing = FilteredGroups[existingIndex];
                var activeIdForGroup = ReferenceEquals(existing, _selectedGroup) ? preferredActiveId : null;
                existing.UpdateMentions(group.Mentions, activeIdForGroup);
                if (existingIndex != targetIndex)
                {
                    FilteredGroups.Move(existingIndex, targetIndex);
                }
            }
            else
            {
                FilteredGroups.Insert(targetIndex, new NotificationWorkspaceGroupViewModel(group.Key, group.Mentions));
            }
        }
    }

    private bool MatchesCurrentFilters(MentionNotificationViewModel mention)
    {
        var matchesTab = _selectedTab switch
        {
            NotificationWorkspaceTab.All => !mention.IsArchived,
            NotificationWorkspaceTab.Unread => !mention.IsArchived && mention.IsUnread,
            NotificationWorkspaceTab.Ai => !mention.IsArchived && mention.TriageCategory == NotificationTriageCategory.Ai,
            NotificationWorkspaceTab.H00man => !mention.IsArchived && mention.TriageCategory == NotificationTriageCategory.H00man,
            NotificationWorkspaceTab.Archived => mention.IsArchived,
            _ => !mention.IsArchived
        };

        if (!matchesTab)
        {
            return false;
        }

        var matchesSource = _selectedSourceFilter switch
        {
            NotificationWorkspaceSourceFilter.WorkItem => mention.SourceKind == NotificationSourceKind.WorkItem,
            NotificationWorkspaceSourceFilter.WorkItemAssignment => mention.SourceKind == NotificationSourceKind.WorkItemAssignment,
            NotificationWorkspaceSourceFilter.PullRequest => mention.SourceKind == NotificationSourceKind.PullRequest,
            NotificationWorkspaceSourceFilter.PullRequestReviewer => mention.SourceKind == NotificationSourceKind.PullRequestReviewer,
            NotificationWorkspaceSourceFilter.OwnedPullRequestComment => mention.SourceKind == NotificationSourceKind.OwnedPullRequestComment,
            _ => true
        };

        if (!matchesSource)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_searchQuery))
        {
            return true;
        }

        var query = _searchQuery.Trim();
        return ContainsIgnoreCase(mention.Title, query)
            || ContainsIgnoreCase(mention.AuthorDisplayName, query)
            || ContainsIgnoreCase(mention.Snippet, query)
            || ContainsIgnoreCase(mention.FullMessage, query)
            || ContainsIgnoreCase(mention.Project, query)
            || ContainsIgnoreCase(mention.ItemReference, query)
            || ContainsIgnoreCase(mention.ItemId.ToString(CultureInfo.InvariantCulture), query)
            || mention.Tags.Any(t => ContainsIgnoreCase(t, query));
    }

    private static bool ContainsIgnoreCase(string? value, string query) =>
        !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void NotifySelectedActionProperties()
    {
        OnPropertyChanged(nameof(SelectedToggleReadLabel));
        OnPropertyChanged(nameof(SelectedArchiveLabel));
        OnPropertyChanged(nameof(SelectedDisplayBody));
        OnPropertyChanged(nameof(DetailEmptyStateTitle));
        OnPropertyChanged(nameof(DetailEmptyStateMessage));
    }

    private void SetSelectedMentionCore(MentionNotificationViewModel? value)
    {
        if (ReferenceEquals(_selectedMention, value))
        {
            return;
        }

        var hadSelection = HasSelection;
        if (_selectedMention is not null)
        {
            _selectedMention.PropertyChanged -= OnSelectedMentionPropertyChanged;
        }

        _selectedMention = value;
        if (_selectedMention is not null)
        {
            _selectedMention.PropertyChanged += OnSelectedMentionPropertyChanged;
        }

        OnPropertyChanged(nameof(SelectedMention));
        if (hadSelection != HasSelection)
        {
            OnPropertyChanged(nameof(HasSelection));
            NotifyDetailModeProperties();
            RaiseGroupCommandCanExecuteChanged();
        }

        NotifySelectedActionProperties();
        NotifyRetargetProperties();
        RaiseSelectionCommandCanExecuteChanged();
    }

    private NotificationWorkspaceGroupViewModel? FindGroupContaining(MentionNotificationViewModel mention) =>
        FilteredGroups.FirstOrDefault(g => g.Mentions.Contains(mention))
        ?? FilteredGroups.FirstOrDefault(g => g.ContainsId(mention.Id));

    private bool TrySelectGroupByMentionId(string mentionId)
    {
        var group = FilteredGroups.FirstOrDefault(g => g.ContainsId(mentionId));
        if (group is null)
        {
            return false;
        }

        group.SelectMentionById(mentionId);
        SelectedGroup = group;
        DetailMode = WorkspaceDetailMode.CommentPreview;
        return true;
    }

    private bool CanExecuteOpenCommentPreview(object? parameter) =>
        !_disposed
        && _selectedGroup is not null
        && parameter is WorkspaceCommentSelectionItem or MentionNotificationViewModel;

    private void ExecuteOpenCommentPreview(object? parameter)
    {
        if (parameter is WorkspaceCommentSelectionItem item)
        {
            OpenCommentPreview(item.Mention);
        }
        else if (parameter is MentionNotificationViewModel mention)
        {
            OpenCommentPreview(mention);
        }
    }

    private void OnSelectedGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.PropertyName is nameof(NotificationWorkspaceGroupViewModel.ActiveMention))
        {
            if (!_syncingSelection)
            {
                _syncingSelection = true;
                try
                {
                    SetSelectedMentionCore(_selectedGroup?.ActiveMention);
                }
                finally
                {
                    _syncingSelection = false;
                }
            }
        }

        if (e.PropertyName is nameof(NotificationWorkspaceGroupViewModel.IsGrouped)
            && _selectedGroup is { IsGrouped: false }
            && _detailMode != WorkspaceDetailMode.CommentPreview)
        {
            DetailMode = WorkspaceDetailMode.CommentPreview;
        }

        if (e.PropertyName is nameof(NotificationWorkspaceGroupViewModel.IsGrouped)
            or nameof(NotificationWorkspaceGroupViewModel.PositionLabel)
            or nameof(NotificationWorkspaceGroupViewModel.CanGoPrevious)
            or nameof(NotificationWorkspaceGroupViewModel.CanGoNext)
            or nameof(NotificationWorkspaceGroupViewModel.IsUnread)
            or nameof(NotificationWorkspaceGroupViewModel.HasAnyArchived)
            or nameof(NotificationWorkspaceGroupViewModel.HasAnyUnarchived)
            or nameof(NotificationWorkspaceGroupViewModel.ActiveMention)
            or nameof(NotificationWorkspaceGroupViewModel.SelectedCount)
            or nameof(NotificationWorkspaceGroupViewModel.HasSelectedItems)
            or nameof(NotificationWorkspaceGroupViewModel.SelectedCountLabel)
            or nameof(NotificationWorkspaceGroupViewModel.CommentsHeaderLabel)
            or nameof(NotificationWorkspaceGroupViewModel.BackToCommentsLabel))
        {
            NotifySelectedGroupProperties();
            NotifyDetailModeProperties();
            NotifyRetargetProperties();
            RaiseGroupCommandCanExecuteChanged();
        }
    }

    private void NotifySelectedGroupProperties()
    {
        OnPropertyChanged(nameof(IsSelectedGroupMultiItem));
        OnPropertyChanged(nameof(SelectedGroupPositionLabel));
        OnPropertyChanged(nameof(CanGoPreviousComment));
        OnPropertyChanged(nameof(CanGoNextComment));
        OnPropertyChanged(nameof(CanMarkGroupRead));
        OnPropertyChanged(nameof(CanArchiveGroup));
        OnPropertyChanged(nameof(SelectedGroupArchiveLabel));
        OnPropertyChanged(nameof(CheckedCommentCount));
        OnPropertyChanged(nameof(HasCheckedComments));
        OnPropertyChanged(nameof(CheckedCommentsCountLabel));
        OnPropertyChanged(nameof(SelectedGroupCommentsHeaderLabel));
        OnPropertyChanged(nameof(BackToCommentsLabel));
    }

    private void NotifyDetailModeProperties()
    {
        OnPropertyChanged(nameof(IsGroupListMode));
        OnPropertyChanged(nameof(IsCommentPreviewMode));
        OnPropertyChanged(nameof(CanNavigateBackToGroupList));
    }

    private void NotifyRetargetProperties()
    {
        OnPropertyChanged(nameof(CanRetargetToClaude));
        OnPropertyChanged(nameof(RetargetButtonLabel));
        OnPropertyChanged(nameof(RetargetButtonTooltip));
    }

    private void RaiseGroupCommandCanExecuteChanged()
    {
        ((RelayCommand)PreviousCommentCommand).RaiseCanExecuteChanged();
        ((RelayCommand)NextCommentCommand).RaiseCanExecuteChanged();
        ((RelayCommand)MarkGroupReadCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ToggleArchiveGroupCommand).RaiseCanExecuteChanged();
        ((RelayCommand)OpenCommentPreviewCommand).RaiseCanExecuteChanged();
        ((RelayCommand)BackToGroupListCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SelectAllCommentsCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SelectMinorCommentsCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ClearSelectionCommand).RaiseCanExecuteChanged();
    }

    private void RaiseSelectionCommandCanExecuteChanged()
    {
        ((RelayCommand)OpenSelectedCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ToggleReadSelectedCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ToggleArchiveSelectedCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RetriageSelectedCommand).RaiseCanExecuteChanged();
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
