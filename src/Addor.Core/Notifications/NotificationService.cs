using System.Collections.ObjectModel;
using System.ComponentModel;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Notifications;

/// <summary>
/// Shared notification and mention read-state service managing unread tracking,
/// snooze timers, browser deep-link launching, and persistent notification history.
/// </summary>
public sealed class NotificationService : INotificationService
{
    private readonly INotificationStateStore _stateStore;
    private readonly IBrowserLauncher _browserLauncher;
    private readonly TimeProvider _timeProvider;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly ILogger<NotificationService>? _logger;

    private readonly object _syncRoot = new();
    private readonly Dictionary<string, MentionRecord> _entriesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MentionRecord> _orderedRecords = [];
    private readonly Dictionary<string, ActiveSnoozeTimer> _snoozeTimers = new(StringComparer.OrdinalIgnoreCase);

    private int _authoritativeUnreadCount;
    private int _uiUnreadCount;
    private int _disposed;

    public NotificationService(
        INotificationStateStore stateStore,
        IBrowserLauncher browserLauncher,
        TimeProvider? timeProvider = null,
        IUiThreadDispatcher? uiDispatcher = null,
        ILogger<NotificationService>? logger = null)
    {
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _browserLauncher = browserLauncher ?? throw new ArgumentNullException(nameof(browserLauncher));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _uiDispatcher = uiDispatcher ?? new SynchronousUiThreadDispatcher();
        _logger = logger;
    }

    public int UnreadCount => _uiUnreadCount;

    public ObservableCollection<MentionNotificationViewModel> Mentions { get; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<NotificationRaisedEventArgs>? NotificationRaised;

    public event EventHandler<UnreadCountChangedEventArgs>? UnreadCountChanged;

    public event EventHandler<MentionStateChangedEventArgs>? MentionStateChanged;

    public void Load()
    {
        if (IsDisposed)
        {
            return;
        }

        var loadedEntries = _stateStore.Load();
        int previousUnread;
        int currentUnread;
        List<MentionNotificationViewModel> snapshotOrder;

        lock (_syncRoot)
        {
            if (IsDisposed)
            {
                return;
            }

            previousUnread = _authoritativeUnreadCount;
            CancelAllSnoozeTimersLocked();
            _entriesById.Clear();
            _orderedRecords.Clear();

            var now = _timeProvider.GetUtcNow();
            foreach (var entry in loadedEntries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Id))
                {
                    continue;
                }

                var normalizedId = entry.Id.Trim();
                if (_entriesById.ContainsKey(normalizedId))
                {
                    continue;
                }

                var normalizedEntry = normalizedId == entry.Id ? entry : entry with { Id = normalizedId };
                var viewModel = MentionNotificationViewModel.FromStateEntry(normalizedEntry);
                var record = new MentionRecord(normalizedEntry, viewModel);

                _entriesById[normalizedId] = record;
                _orderedRecords.Add(record);

                if (normalizedEntry.SnoozedUntilUtc is { } snoozedUntil)
                {
                    var delay = snoozedUntil > now ? snoozedUntil - now : TimeSpan.Zero;
                    ScheduleSnoozeTimerLocked(normalizedId, delay);
                }
            }

            _authoritativeUnreadCount = CountUnreadLocked();
            currentUnread = _authoritativeUnreadCount;
            snapshotOrder = _orderedRecords.Select(r => r.ViewModel).ToList();
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            ReconcileMentionsCollection(snapshotOrder);
            UpdateUiUnreadCount(currentUnread);

            if (previousUnread != currentUnread)
            {
                UnreadCountChanged?.Invoke(this, new UnreadCountChangedEventArgs(previousUnread, currentUnread));
            }
        });
    }

    public IReadOnlyList<MentionNotificationViewModel> AddMentions(IEnumerable<MentionNotification> mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);

        if (IsDisposed)
        {
            return [];
        }

        var candidateList = new List<MentionNotification>();
        var batchSeenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mention in mentions)
        {
            if (mention is null || string.IsNullOrWhiteSpace(mention.Id))
            {
                continue;
            }

            var trimmedId = mention.Id.Trim();
            if (!batchSeenIds.Add(trimmedId))
            {
                continue;
            }

            candidateList.Add(trimmedId == mention.Id ? mention : mention with { Id = trimmedId });
        }

        if (candidateList.Count == 0)
        {
            return [];
        }

        int previousUnread;
        int currentUnread;
        List<MentionNotificationViewModel> addedViewModels;
        List<MentionNotificationViewModel> snapshotOrder;

        lock (_syncRoot)
        {
            if (IsDisposed)
            {
                return [];
            }

            var newItems = candidateList
                .Where(m => !_entriesById.ContainsKey(m.Id))
                .OrderByDescending(m => m.MentionedAtUtc)
                .ToList();

            if (newItems.Count == 0)
            {
                return [];
            }

            var now = _timeProvider.GetUtcNow();
            var newRecords = new List<MentionRecord>(newItems.Count);
            foreach (var item in newItems)
            {
                var entry = new NotificationStateEntry
                {
                    Id = item.Id,
                    SourceKind = item.SourceKind,
                    TriageCategory = item.TriageCategory,
                    Priority = item.Priority,
                    Tags = NotificationTagExtractor.NormalizeTags(item.Tags),
                    ItemId = item.ItemId,
                    SourceLabel = item.SourceLabel,
                    Title = item.Title,
                    Project = item.Project,
                    RepositoryName = item.RepositoryName ?? string.Empty,
                    RepositoryId = item.RepositoryId,
                    ThreadId = item.ThreadId,
                    CommentId = item.CommentId,
                    SourceBranch = item.SourceBranch,
                    AuthorDisplayName = item.AuthorDisplayName,
                    Snippet = item.Snippet,
                    FullMessage = item.FullMessage,
                    DeepLinkUrl = item.DeepLinkUrl,
                    MentionedAtUtc = item.MentionedAtUtc,
                    ReceivedAtUtc = now,
                    IsOpened = false,
                    IsRead = false,
                    OpenedAtUtc = null,
                    DismissedAtUtc = null,
                    SnoozedUntilUtc = null,
                    ArchivedAtUtc = null
                };

                var vm = MentionNotificationViewModel.FromStateEntry(entry);
                newRecords.Add(new MentionRecord(entry, vm));
            }

            var candidateSaveEntries = new List<NotificationStateEntry>(newRecords.Count + _orderedRecords.Count);
            candidateSaveEntries.AddRange(newRecords.Select(r => r.State));
            candidateSaveEntries.AddRange(_orderedRecords.Select(r => r.State));

            _stateStore.Save(candidateSaveEntries);

            _orderedRecords.InsertRange(0, newRecords);
            foreach (var record in newRecords)
            {
                _entriesById[record.State.Id] = record;
            }

            previousUnread = _authoritativeUnreadCount;
            _authoritativeUnreadCount = CountUnreadLocked();
            currentUnread = _authoritativeUnreadCount;

            addedViewModels = newRecords.Select(r => r.ViewModel).ToList();
            snapshotOrder = _orderedRecords.Select(r => r.ViewModel).ToList();
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            List<MentionNotificationViewModel> latestOrder;
            int latestUnread;
            lock (_syncRoot)
            {
                latestOrder = _orderedRecords.Select(r => r.ViewModel).ToList();
                latestUnread = _authoritativeUnreadCount;
            }

            ReconcileMentionsCollection(latestOrder.Count > 0 ? latestOrder : snapshotOrder);
            UpdateUiUnreadCount(latestUnread);

            if (previousUnread != currentUnread)
            {
                UnreadCountChanged?.Invoke(this, new UnreadCountChangedEventArgs(previousUnread, currentUnread));
            }

            NotificationRaised?.Invoke(this, new NotificationRaisedEventArgs(addedViewModels, isSnoozeRetrigger: false));
        });

        return addedViewModels;
    }

    public MentionNotificationViewModel? FindById(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId))
        {
            return null;
        }

        lock (_syncRoot)
        {
            return _entriesById.TryGetValue(mentionId.Trim(), out var record)
                ? record.ViewModel
                : null;
        }
    }

    public bool OpenMention(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        string deepLinkUrl;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out var existing))
            {
                return false;
            }

            deepLinkUrl = existing.State.DeepLinkUrl;
        }

        if (!_browserLauncher.TryOpenUrl(deepLinkUrl))
        {
            _logger?.LogWarning("Failed to open mention {MentionId} URL {DeepLinkUrl}.", normalizedId, deepLinkUrl);
            return false;
        }

        MentionRecord? targetRecord;
        int previousUnread;
        int currentUnread;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            var updatedState = targetRecord.State with
            {
                IsOpened = true,
                IsRead = true,
                OpenedAtUtc = now,
                DismissedAtUtc = targetRecord.State.DismissedAtUtc ?? now,
                SnoozedUntilUtc = null
            };

            SaveUpdatedRecordLocked(targetRecord, updatedState);
            CancelSnoozeTimerLocked(normalizedId);

            previousUnread = _authoritativeUnreadCount;
            _authoritativeUnreadCount = CountUnreadLocked();
            currentUnread = _authoritativeUnreadCount;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            int latestUnread;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
                latestUnread = _authoritativeUnreadCount;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            UpdateUiUnreadCount(latestUnread);

            if (previousUnread != currentUnread)
            {
                UnreadCountChanged?.Invoke(this, new UnreadCountChangedEventArgs(previousUnread, currentUnread));
            }

            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, "Opened"));
        });

        return true;
    }

    public bool MarkRead(string mentionId) => SetReadState(mentionId, isRead: true, reason: "MarkedRead");

    public bool MarkUnread(string mentionId) => SetReadState(mentionId, isRead: false, reason: "MarkedUnread");

    public bool UpdateTriageCategory(string mentionId, NotificationTriageCategory category)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        MentionRecord? targetRecord;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            if (targetRecord.State.TriageCategory == category)
            {
                return true;
            }

            var updatedState = targetRecord.State with { TriageCategory = category };
            SaveUpdatedRecordLocked(targetRecord, updatedState);
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, "TriageUpdated"));
        });

        return true;
    }

    public int UpdateTriageCategories(IReadOnlyDictionary<string, NotificationTriageCategory> categoriesById)
    {
        ArgumentNullException.ThrowIfNull(categoriesById);

        if (IsDisposed || categoriesById.Count == 0)
        {
            return 0;
        }

        var normalizedUpdates = new Dictionary<string, NotificationTriageCategory>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, category) in categoriesById)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                normalizedUpdates[id.Trim()] = category;
            }
        }

        if (normalizedUpdates.Count == 0)
        {
            return 0;
        }

        List<MentionRecord> changedRecords;

        lock (_syncRoot)
        {
            if (IsDisposed)
            {
                return 0;
            }

            changedRecords = [];
            var updatedEntries = new List<NotificationStateEntry>(_orderedRecords.Count);
            foreach (var record in _orderedRecords)
            {
                if (normalizedUpdates.TryGetValue(record.State.Id, out var newCategory) &&
                    record.State.TriageCategory != newCategory)
                {
                    var updatedState = record.State with { TriageCategory = newCategory };
                    updatedEntries.Add(updatedState);
                    changedRecords.Add(record);
                }
                else
                {
                    updatedEntries.Add(record.State);
                }
            }

            if (changedRecords.Count == 0)
            {
                return 0;
            }

            _stateStore.Save(updatedEntries);

            var changedIndex = 0;
            for (var i = 0; i < _orderedRecords.Count && changedIndex < changedRecords.Count; i++)
            {
                if (ReferenceEquals(_orderedRecords[i], changedRecords[changedIndex]))
                {
                    _orderedRecords[i].State = updatedEntries[i];
                    changedIndex++;
                }
            }
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var latestStates = new List<(MentionNotificationViewModel ViewModel, NotificationStateEntry State)>(changedRecords.Count);
            lock (_syncRoot)
            {
                foreach (var record in changedRecords)
                {
                    latestStates.Add((record.ViewModel, record.State));
                }
            }

            foreach (var (viewModel, state) in latestStates)
            {
                viewModel.ApplyState(state);
            }

            foreach (var (viewModel, _) in latestStates)
            {
                MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(viewModel, "TriageUpdated"));
            }
        });

        return changedRecords.Count;
    }

    public bool UpdateTriageResult(
        string mentionId,
        NotificationTriageCategory category,
        IReadOnlyList<string> tags,
        NotificationPriority priority = NotificationPriority.Unknown)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        var normalizedTags = NotificationTagExtractor.NormalizeTags(tags);
        MentionRecord? targetRecord;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            if (targetRecord.State.TriageCategory == category &&
                targetRecord.State.Priority == priority &&
                targetRecord.State.Tags.SequenceEqual(normalizedTags, StringComparer.Ordinal))
            {
                return true;
            }

            var updatedState = targetRecord.State with
            {
                TriageCategory = category,
                Priority = priority,
                Tags = normalizedTags
            };
            SaveUpdatedRecordLocked(targetRecord, updatedState);
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, "TriageUpdated"));
        });

        return true;
    }

    public int UpdateTriageResults(IReadOnlyDictionary<string, (NotificationTriageCategory Category, IReadOnlyList<string> Tags)> resultsById)
    {
        ArgumentNullException.ThrowIfNull(resultsById);

        if (IsDisposed || resultsById.Count == 0)
        {
            return 0;
        }

        var converted = new Dictionary<string, NotificationTriageResult>(resultsById.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, result) in resultsById)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                converted[id.Trim()] = new NotificationTriageResult(result.Category, result.Tags, NotificationPriority.Unknown);
            }
        }

        return UpdateTriageResults(converted);
    }

    public int UpdateTriageResults(IReadOnlyDictionary<string, NotificationTriageResult> resultsById)
    {
        ArgumentNullException.ThrowIfNull(resultsById);

        if (IsDisposed || resultsById.Count == 0)
        {
            return 0;
        }

        var normalizedUpdates = new Dictionary<string, NotificationTriageResult>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var (id, result) in resultsById)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                normalizedUpdates[id.Trim()] = new NotificationTriageResult(
                    result.Category,
                    NotificationTagExtractor.NormalizeTags(result.Tags),
                    result.Priority);
            }
        }

        if (normalizedUpdates.Count == 0)
        {
            return 0;
        }

        List<MentionRecord> changedRecords;

        lock (_syncRoot)
        {
            if (IsDisposed)
            {
                return 0;
            }

            changedRecords = [];
            var updatedEntries = new List<NotificationStateEntry>(_orderedRecords.Count);
            foreach (var record in _orderedRecords)
            {
                if (normalizedUpdates.TryGetValue(record.State.Id, out var newResult) &&
                    (record.State.TriageCategory != newResult.Category ||
                     record.State.Priority != newResult.Priority ||
                     !record.State.Tags.SequenceEqual(newResult.Tags, StringComparer.Ordinal)))
                {
                    var updatedState = record.State with
                    {
                        TriageCategory = newResult.Category,
                        Priority = newResult.Priority,
                        Tags = newResult.Tags
                    };
                    updatedEntries.Add(updatedState);
                    changedRecords.Add(record);
                }
                else
                {
                    updatedEntries.Add(record.State);
                }
            }

            if (changedRecords.Count == 0)
            {
                return 0;
            }

            _stateStore.Save(updatedEntries);

            var changedIndex = 0;
            for (var i = 0; i < _orderedRecords.Count && changedIndex < changedRecords.Count; i++)
            {
                if (ReferenceEquals(_orderedRecords[i], changedRecords[changedIndex]))
                {
                    _orderedRecords[i].State = updatedEntries[i];
                    changedIndex++;
                }
            }
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var latestStates = new List<(MentionNotificationViewModel ViewModel, NotificationStateEntry State)>(changedRecords.Count);
            lock (_syncRoot)
            {
                foreach (var record in changedRecords)
                {
                    latestStates.Add((record.ViewModel, record.State));
                }
            }

            foreach (var (viewModel, state) in latestStates)
            {
                viewModel.ApplyState(state);
            }

            foreach (var (viewModel, _) in latestStates)
            {
                MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(viewModel, "TriageUpdated"));
            }
        });

        return changedRecords.Count;
    }

    public int MarkAllRead()
    {
        if (IsDisposed)
        {
            return 0;
        }

        List<MentionRecord> changedRecords;
        int previousUnread;
        int currentUnread;

        lock (_syncRoot)
        {
            if (IsDisposed)
            {
                return 0;
            }

            changedRecords = _orderedRecords.Where(r => !r.State.IsArchived && !r.State.IsRead).ToList();
            if (changedRecords.Count == 0)
            {
                return 0;
            }

            var updatedEntries = _orderedRecords
                .Select(r => (r.State.IsArchived || r.State.IsRead) ? r.State : r.State with { IsRead = true })
                .ToList();

            _stateStore.Save(updatedEntries);

            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                _orderedRecords[i].State = updatedEntries[i];
            }

            previousUnread = _authoritativeUnreadCount;
            _authoritativeUnreadCount = CountUnreadLocked();
            currentUnread = _authoritativeUnreadCount;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var latestStates = new List<(MentionNotificationViewModel ViewModel, NotificationStateEntry State)>(changedRecords.Count);
            int latestUnread;
            lock (_syncRoot)
            {
                foreach (var record in changedRecords)
                {
                    latestStates.Add((record.ViewModel, record.State));
                }

                latestUnread = _authoritativeUnreadCount;
            }

            foreach (var (viewModel, state) in latestStates)
            {
                viewModel.ApplyState(state);
            }

            UpdateUiUnreadCount(latestUnread);

            if (previousUnread != currentUnread)
            {
                UnreadCountChanged?.Invoke(this, new UnreadCountChangedEventArgs(previousUnread, currentUnread));
            }

            foreach (var (viewModel, _) in latestStates)
            {
                MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(viewModel, "MarkedRead"));
            }
        });

        return changedRecords.Count;
    }

    public bool Dismiss(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        MentionRecord? targetRecord;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            var updatedState = targetRecord.State with
            {
                DismissedAtUtc = now,
                SnoozedUntilUtc = null
            };

            SaveUpdatedRecordLocked(targetRecord, updatedState);
            CancelSnoozeTimerLocked(normalizedId);
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, "Dismissed"));
        });

        return true;
    }

    public bool Archive(string mentionId) => SetArchiveState(mentionId, archive: true, reason: "Archived");

    public bool Unarchive(string mentionId) => SetArchiveState(mentionId, archive: false, reason: "Unarchived");

    public bool Snooze(string mentionId, TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Snooze duration cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        MentionRecord? targetRecord;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            var updatedState = targetRecord.State with
            {
                SnoozedUntilUtc = now + duration
            };

            SaveUpdatedRecordLocked(targetRecord, updatedState);
            ScheduleSnoozeTimerLocked(normalizedId, duration);
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, "Snoozed"));
        });

        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        lock (_syncRoot)
        {
            CancelAllSnoozeTimersLocked();
        }
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    private bool SetReadState(string mentionId, bool isRead, string reason)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        MentionRecord? targetRecord;
        bool stateChanged;
        int previousUnread;
        int currentUnread;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            if (targetRecord.State.IsRead == isRead)
            {
                return true;
            }

            var updatedState = targetRecord.State with { IsRead = isRead };
            SaveUpdatedRecordLocked(targetRecord, updatedState);

            stateChanged = true;
            previousUnread = _authoritativeUnreadCount;
            _authoritativeUnreadCount = CountUnreadLocked();
            currentUnread = _authoritativeUnreadCount;
        }

        if (!stateChanged)
        {
            return true;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            int latestUnread;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
                latestUnread = _authoritativeUnreadCount;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            UpdateUiUnreadCount(latestUnread);

            if (previousUnread != currentUnread)
            {
                UnreadCountChanged?.Invoke(this, new UnreadCountChangedEventArgs(previousUnread, currentUnread));
            }

            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, reason));
        });

        return true;
    }

    private bool SetArchiveState(string mentionId, bool archive, string reason)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return false;
        }

        var normalizedId = mentionId.Trim();
        MentionRecord? targetRecord;
        int previousUnread;
        int currentUnread;

        lock (_syncRoot)
        {
            if (IsDisposed || !_entriesById.TryGetValue(normalizedId, out targetRecord))
            {
                return false;
            }

            if (targetRecord.State.IsArchived == archive)
            {
                return true;
            }

            var updatedState = archive
                ? targetRecord.State with
                {
                    ArchivedAtUtc = _timeProvider.GetUtcNow(),
                    SnoozedUntilUtc = null
                }
                : targetRecord.State with
                {
                    ArchivedAtUtc = null
                };

            SaveUpdatedRecordLocked(targetRecord, updatedState);
            if (archive)
            {
                CancelSnoozeTimerLocked(normalizedId);
            }

            previousUnread = _authoritativeUnreadCount;
            _authoritativeUnreadCount = CountUnreadLocked();
            currentUnread = _authoritativeUnreadCount;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            int latestUnread;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
                latestUnread = _authoritativeUnreadCount;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            UpdateUiUnreadCount(latestUnread);

            if (previousUnread != currentUnread)
            {
                UnreadCountChanged?.Invoke(this, new UnreadCountChangedEventArgs(previousUnread, currentUnread));
            }

            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, reason));
        });

        return true;
    }

    private int CountUnreadLocked() => _orderedRecords.Count(r => !r.State.IsRead && !r.State.IsArchived);

    private void SaveUpdatedRecordLocked(MentionRecord targetRecord, NotificationStateEntry updatedState)
    {
        var candidateEntries = new List<NotificationStateEntry>(_orderedRecords.Count);
        foreach (var record in _orderedRecords)
        {
            candidateEntries.Add(ReferenceEquals(record, targetRecord) ? updatedState : record.State);
        }

        _stateStore.Save(candidateEntries);
        targetRecord.State = updatedState;
    }

    private void ScheduleSnoozeTimerLocked(string mentionId, TimeSpan delay)
    {
        CancelSnoozeTimerLocked(mentionId);

        var effectiveDelay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        var token = new object();
        var timerState = new SnoozeTimerState(mentionId, token);
        var timer = _timeProvider.CreateTimer(OnSnoozeTimerExpired, timerState, effectiveDelay, Timeout.InfiniteTimeSpan);
        _snoozeTimers[mentionId] = new ActiveSnoozeTimer(timer, token);
    }

    private void CancelSnoozeTimerLocked(string mentionId)
    {
        if (_snoozeTimers.Remove(mentionId, out var existing))
        {
            existing.Timer.Dispose();
        }
    }

    private void CancelAllSnoozeTimersLocked()
    {
        foreach (var active in _snoozeTimers.Values)
        {
            active.Timer.Dispose();
        }

        _snoozeTimers.Clear();
    }

    private void OnSnoozeTimerExpired(object? state)
    {
        if (state is not SnoozeTimerState timerState || IsDisposed)
        {
            return;
        }

        MentionRecord? targetRecord;

        lock (_syncRoot)
        {
            if (IsDisposed)
            {
                return;
            }

            if (!_snoozeTimers.TryGetValue(timerState.MentionId, out var active) ||
                !ReferenceEquals(active.Token, timerState.Token))
            {
                return;
            }

            _snoozeTimers.Remove(timerState.MentionId);
            active.Timer.Dispose();

            if (!_entriesById.TryGetValue(timerState.MentionId, out targetRecord))
            {
                return;
            }

            var updatedState = targetRecord.State with
            {
                SnoozedUntilUtc = null,
                DismissedAtUtc = null
            };

            SaveUpdatedRecordLocked(targetRecord, updatedState);
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            NotificationStateEntry latestState;
            lock (_syncRoot)
            {
                latestState = targetRecord.State;
            }

            targetRecord.ViewModel.ApplyState(latestState);
            MentionStateChanged?.Invoke(this, new MentionStateChangedEventArgs(targetRecord.ViewModel, "SnoozeExpired"));
            NotificationRaised?.Invoke(
                this,
                new NotificationRaisedEventArgs([targetRecord.ViewModel], isSnoozeRetrigger: true));
        });
    }

    private void ReconcileMentionsCollection(IReadOnlyList<MentionNotificationViewModel> desiredOrder)
    {
        if (Mentions.Count == 0 && desiredOrder.Count == 0)
        {
            return;
        }

        // Fast path: prepending new items while keeping existing tail intact.
        var prependedCount = desiredOrder.Count - Mentions.Count;
        if (prependedCount > 0 && Mentions.Count > 0)
        {
            var tailMatches = true;
            for (var i = 0; i < Mentions.Count; i++)
            {
                if (!ReferenceEquals(Mentions[i], desiredOrder[i + prependedCount]))
                {
                    tailMatches = false;
                    break;
                }
            }

            if (tailMatches)
            {
                for (var i = 0; i < prependedCount; i++)
                {
                    Mentions.Insert(i, desiredOrder[i]);
                }

                return;
            }
        }

        Mentions.Clear();
        foreach (var item in desiredOrder)
        {
            Mentions.Add(item);
        }
    }

    private void UpdateUiUnreadCount(int newUnreadCount)
    {
        if (_uiUnreadCount == newUnreadCount)
        {
            return;
        }

        _uiUnreadCount = newUnreadCount;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadCount)));
    }

    private sealed class MentionRecord(NotificationStateEntry state, MentionNotificationViewModel viewModel)
    {
        public NotificationStateEntry State { get; set; } = state;

        public MentionNotificationViewModel ViewModel { get; } = viewModel;
    }

    private sealed record ActiveSnoozeTimer(ITimer Timer, object Token);

    private sealed record SnoozeTimerState(string MentionId, object Token);
}
