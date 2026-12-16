using Addor.Core.ClaudeCode;
using Addor.Core.Notifications;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging;
using SystemParameters = System.Windows.SystemParameters;

namespace Addor.Notifications;

/// <summary>
/// Coordinates up to <see cref="AlertBannerLayoutCalculator.MaxVisibleBanners"/> stacked corner banners
/// anchored to the bottom-right of the desktop work area, with PR grouping, FIFO queueing, and overflow reporting.
/// </summary>
public sealed class AlertBannerManager : IAlertBannerManager
{
    private static readonly TimeSpan TimestampRefreshInterval = TimeSpan.FromSeconds(30);

    private readonly INotificationService _notificationService;
    private readonly TimeProvider _timeProvider;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly Func<AlertBannerViewModel, IAlertBannerWindowHandle> _windowFactory;
    private readonly Func<BannerRect> _workAreaProvider;
    private readonly ILogger<AlertBannerManager>? _logger;
    private readonly TimeSpan? _autoDismissDuration;
    private readonly IClaudeRetargetDialogService? _retargetDialogService;

    private readonly List<VisibleBannerEntry> _visibleBanners = [];
    private readonly List<QueuedBannerEntry> _queuedMentions = [];
    private ITimer? _timestampRefreshTimer;
    private int _disposed;

    public AlertBannerManager(
        INotificationService notificationService,
        TimeProvider? timeProvider = null,
        IUiThreadDispatcher? uiDispatcher = null,
        Func<AlertBannerViewModel, IAlertBannerWindowHandle>? windowFactory = null,
        Func<BannerRect>? workAreaProvider = null,
        ILogger<AlertBannerManager>? logger = null,
        TimeSpan? autoDismissDuration = null,
        IClaudeRetargetDialogService? retargetDialogService = null)
    {
        if (autoDismissDuration.HasValue && autoDismissDuration.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(autoDismissDuration),
                autoDismissDuration,
                "Auto-dismiss duration must be greater than zero.");
        }

        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _uiDispatcher = uiDispatcher ?? new WpfUiThreadDispatcher();
        _windowFactory = windowFactory ?? (vm => new WpfAlertBannerWindowHandle(new AlertBannerWindow(vm)));
        _workAreaProvider = workAreaProvider ?? GetSystemWorkArea;
        _logger = logger;
        _autoDismissDuration = autoDismissDuration;
        _retargetDialogService = retargetDialogService;

        _notificationService.MentionStateChanged += OnMentionStateChanged;
    }

    public int VisibleCount => Volatile.Read(ref _disposed) == 1 ? 0 : _visibleBanners.Count;

    public int QueuedCount => Volatile.Read(ref _disposed) == 1 ? 0 : _queuedMentions.Count;

    public void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);

        if (IsDisposed)
        {
            return;
        }

        var snapshot = mentions.Where(m => m is not null).ToList();
        if (snapshot.Count == 0)
        {
            return;
        }

        var groups = AlertBannerGrouper.GroupBatch(snapshot);
        if (groups.Count == 0)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var newlyShown = new List<VisibleBannerEntry>();
            var mergedIntoVisible = false;
            var nowUtc = _timeProvider.GetUtcNow();

            foreach (var group in groups)
            {
                if (IsDisposed)
                {
                    break;
                }

                var newMentions = group.Mentions
                    .Where(m => !IsAlreadyTrackedLocked(m.Id))
                    .ToList();
                if (newMentions.Count == 0)
                {
                    continue;
                }

                if (group.Key.IsGrouped)
                {
                    var existingVisible = _visibleBanners.FirstOrDefault(
                        v => !v.IsClosing && v.GroupKey == group.Key);
                    if (existingVisible is not null)
                    {
                        if (existingVisible.ViewModel.MergeNotifications(newMentions, nowUtc) > 0)
                        {
                            mergedIntoVisible = true;
                            if (_autoDismissDuration.HasValue && !existingVisible.ViewModel.IsPeekExpanded)
                            {
                                StartAutoDismissTimer(existingVisible);
                            }
                        }

                        continue;
                    }

                    var existingQueued = _queuedMentions.FirstOrDefault(q => q.GroupKey == group.Key);
                    if (existingQueued is not null)
                    {
                        existingQueued.Merge(newMentions);
                        continue;
                    }
                }

                if (_visibleBanners.Count < AlertBannerLayoutCalculator.MaxVisibleBanners)
                {
                    var entry = CreateAndStageVisibleBanner(group.Key, newMentions);
                    newlyShown.Add(entry);
                }
                else
                {
                    _queuedMentions.Add(new QueuedBannerEntry(group.Key, newMentions));
                }
            }

            if (newlyShown.Count == 0 && !mergedIntoVisible && _visibleBanners.Count == 0)
            {
                return;
            }

            UpdateOverflowIndicators();
            RepositionVisibleBanners();
            ShowAndArmVisibleEntries(newlyShown);

            if (newlyShown.Count > 0 || mergedIntoVisible)
            {
                RepositionVisibleBanners();
                EnsureTimestampTimerRunning();
            }
        });
    }

    public void DismissBanner(string mentionId)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || IsDisposed)
        {
            return;
        }

        var normalizedId = mentionId.Trim();
        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            RemoveMentionFromUi(normalizedId);
        });
    }

    public void DismissAll()
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            CloseAllBannersInternal();
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _notificationService.MentionStateChanged -= OnMentionStateChanged;

        try
        {
            _uiDispatcher.Invoke(CloseAllBannersInternal);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Ignored error while closing alert banners during dispose.");
        }
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    private void OnMentionStateChanged(object? sender, MentionStateChangedEventArgs e)
    {
        if (IsDisposed || e.Mention is null || string.IsNullOrWhiteSpace(e.Mention.Id))
        {
            return;
        }

        var shouldClose =
            string.Equals(e.Reason, "Opened", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Reason, "MarkedRead", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Reason, "Dismissed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Reason, "Snoozed", StringComparison.OrdinalIgnoreCase) ||
            (!string.Equals(e.Reason, "SnoozeExpired", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(e.Reason, "MarkedUnread", StringComparison.OrdinalIgnoreCase) &&
             (e.Mention.IsRead || e.Mention.IsDismissed || e.Mention.IsSnoozed));

        if (!shouldClose)
        {
            return;
        }

        var mentionId = e.Mention.Id;
        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            RemoveMentionFromUi(mentionId);
        });
    }

    private void HandleOpenAction(string mentionId)
    {
        if (IsDisposed)
        {
            return;
        }

        if (_notificationService.OpenMention(mentionId))
        {
            RemoveMentionFromUi(mentionId);
        }
    }

    private void HandleDismissAction(string mentionId)
    {
        if (IsDisposed)
        {
            return;
        }

        string[] idsToDismiss = [];
        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var entry = _visibleBanners.FirstOrDefault(v => v.ViewModel.ContainsMention(mentionId));
            if (entry is not null)
            {
                idsToDismiss = entry.ViewModel.Mentions.Select(m => m.Id).ToArray();
                CloseVisibleBannerEntry(entry);
            }
            else
            {
                idsToDismiss = [mentionId];
                RemoveMentionFromUi(mentionId);
            }
        });

        foreach (var id in idsToDismiss)
        {
            _notificationService.Dismiss(id);
        }
    }

    private void HandleRetargetToClaudeAction(string mentionId)
    {
        if (IsDisposed || _retargetDialogService is null)
        {
            return;
        }

        var normalizedId = mentionId.Trim();
        var mention = _visibleBanners
            .SelectMany(e => e.ViewModel.Mentions)
            .FirstOrDefault(m => string.Equals(m.Id.Trim(), normalizedId, StringComparison.OrdinalIgnoreCase))
            ?? _queuedMentions
                .SelectMany(q => q.Mentions)
                .FirstOrDefault(m => string.Equals(m.Id.Trim(), normalizedId, StringComparison.OrdinalIgnoreCase));
        if (mention is null)
        {
            return;
        }

        RemoveMentionFromUi(mentionId);
        _retargetDialogService.ShowRetargetDialog(mention.ToNotification());
    }

    private void HandleSnoozeAction(string mentionId, TimeSpan duration)
    {
        if (IsDisposed)
        {
            return;
        }

        string[] idsToSnooze = [];
        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var entry = _visibleBanners.FirstOrDefault(v => v.ViewModel.ContainsMention(mentionId));
            if (entry is not null)
            {
                idsToSnooze = entry.ViewModel.Mentions.Select(m => m.Id).ToArray();
                CloseVisibleBannerEntry(entry);
            }
            else
            {
                idsToSnooze = [mentionId];
                RemoveMentionFromUi(mentionId);
            }
        });

        foreach (var id in idsToSnooze)
        {
            _notificationService.Snooze(id, duration);
        }
    }

    private void HandlePeekToggled(string mentionId, bool isExpanded)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            var entry = _visibleBanners.FirstOrDefault(
                v => v.ViewModel.ContainsMention(mentionId));
            if (entry is null || entry.IsClosing)
            {
                return;
            }

            if (isExpanded)
            {
                PauseAutoDismissTimer(entry);
            }
            else
            {
                ResumeAutoDismissTimer(entry);
            }

            if (!entry.IsClosing && _visibleBanners.Contains(entry))
            {
                RepositionVisibleBanners();
            }
        });
    }

    private VisibleBannerEntry CreateAndStageVisibleBanner(
        AlertBannerGroupKey groupKey,
        IReadOnlyList<MentionNotificationViewModel> mentions)
    {
        var viewModel = new AlertBannerViewModel(
            mentions,
            _timeProvider.GetUtcNow(),
            HandleOpenAction,
            HandleDismissAction,
            HandleSnoozeAction,
            HandlePeekToggled,
            _retargetDialogService is null ? null : HandleRetargetToClaudeAction);

        var handle = _windowFactory(viewModel);
        var entry = new VisibleBannerEntry(groupKey, viewModel, handle);
        entry.AttachHandlers(
            (_, _) => OnBannerHandleClosed(entry),
            (_, _) => OnBannerHandleSizeChanged(entry));
        _visibleBanners.Add(entry);
        return entry;
    }

    private void OnBannerHandleSizeChanged(VisibleBannerEntry entry)
    {
        if (IsDisposed || entry.IsClosing)
        {
            return;
        }

        _uiDispatcher.BeginInvoke(() =>
        {
            if (IsDisposed || entry.IsClosing || !_visibleBanners.Contains(entry))
            {
                return;
            }

            RepositionVisibleBanners();
        });
    }

    private void OnBannerHandleClosed(VisibleBannerEntry entry)
    {
        if (IsDisposed || entry.IsClosing)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (IsDisposed || entry.IsClosing)
            {
                return;
            }

            entry.IsClosing = true;
            entry.StopAutoDismissTimer();
            entry.DetachHandlers();
            if (!_visibleBanners.Remove(entry))
            {
                return;
            }

            var promoted = PromoteQueuedBanners();
            UpdateOverflowIndicators();
            RepositionVisibleBanners();
            ShowPromotedBanners(promoted);
            StopTimestampTimerIfIdle();
        });
    }

    private bool CloseVisibleBannerEntry(VisibleBannerEntry entry)
    {
        if (!_visibleBanners.Remove(entry))
        {
            return false;
        }

        entry.IsClosing = true;
        entry.StopAutoDismissTimer();
        entry.DetachHandlers();
        entry.Handle.Close();

        var promoted = PromoteQueuedBanners();
        UpdateOverflowIndicators();
        RepositionVisibleBanners();
        ShowPromotedBanners(promoted);
        StopTimestampTimerIfIdle();
        return true;
    }

    private void RemoveMentionFromUi(string mentionId)
    {
        var normalized = mentionId.Trim();
        var removedVisible = false;
        var updatedVisible = false;

        for (var i = _visibleBanners.Count - 1; i >= 0; i--)
        {
            var entry = _visibleBanners[i];
            if (!entry.ViewModel.ContainsMention(normalized))
            {
                continue;
            }

            entry.ViewModel.RemoveNotification(normalized);
            if (entry.ViewModel.TotalCommentCount == 0)
            {
                _visibleBanners.RemoveAt(i);
                entry.IsClosing = true;
                entry.StopAutoDismissTimer();
                entry.DetachHandlers();
                entry.Handle.Close();
                removedVisible = true;
            }
            else
            {
                updatedVisible = true;
            }
        }

        var removedQueued = false;
        for (var i = _queuedMentions.Count - 1; i >= 0; i--)
        {
            var queued = _queuedMentions[i];
            var removedInQueued = queued.Mentions.RemoveAll(
                m => string.Equals(m.Id.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
            if (removedInQueued > 0)
            {
                removedQueued = true;
                if (queued.Mentions.Count == 0)
                {
                    _queuedMentions.RemoveAt(i);
                }
            }
        }

        if (!removedVisible && !updatedVisible && !removedQueued)
        {
            return;
        }

        var promoted = removedVisible ? PromoteQueuedBanners() : [];
        UpdateOverflowIndicators();
        RepositionVisibleBanners();
        ShowPromotedBanners(promoted);
        StopTimestampTimerIfIdle();
    }

    private List<VisibleBannerEntry> PromoteQueuedBanners()
    {
        var promoted = new List<VisibleBannerEntry>();

        while (_visibleBanners.Count < AlertBannerLayoutCalculator.MaxVisibleBanners && _queuedMentions.Count > 0)
        {
            var next = _queuedMentions[0];
            _queuedMentions.RemoveAt(0);

            var remainingMentions = next.Mentions
                .Where(m => !IsAlreadyTrackedVisible(m.Id))
                .ToList();
            if (remainingMentions.Count == 0)
            {
                continue;
            }

            if (next.GroupKey.IsGrouped)
            {
                var existingVisible = _visibleBanners.FirstOrDefault(
                    v => !v.IsClosing && v.GroupKey == next.GroupKey);
                if (existingVisible is not null)
                {
                    existingVisible.ViewModel.MergeNotifications(remainingMentions, _timeProvider.GetUtcNow());
                    continue;
                }
            }

            promoted.Add(CreateAndStageVisibleBanner(next.GroupKey, remainingMentions));
        }

        return promoted;
    }

    private void ShowPromotedBanners(IReadOnlyList<VisibleBannerEntry> promoted)
    {
        if (promoted.Count == 0)
        {
            return;
        }

        ShowAndArmVisibleEntries(promoted);
        RepositionVisibleBanners();
        EnsureTimestampTimerRunning();
    }

    private void ShowAndArmVisibleEntries(IEnumerable<VisibleBannerEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsClosing || !_visibleBanners.Contains(entry))
            {
                continue;
            }

            entry.Handle.Show();
            if (!entry.IsClosing && _visibleBanners.Contains(entry))
            {
                StartAutoDismissTimer(entry);
            }
        }
    }

    private void UpdateOverflowIndicators()
    {
        if (_visibleBanners.Count == 0)
        {
            return;
        }

        var topIndex = _visibleBanners.Count - 1;
        for (var i = 0; i < _visibleBanners.Count; i++)
        {
            _visibleBanners[i].ViewModel.UpdateOverflowCount(i == topIndex ? _queuedMentions.Count : 0);
        }
    }

    private void RepositionVisibleBanners()
    {
        if (_visibleBanners.Count == 0)
        {
            return;
        }

        var workArea = _workAreaProvider();
        var heights = new double[_visibleBanners.Count];
        var width = AlertBannerLayoutCalculator.DefaultBannerWidth;

        for (var i = 0; i < _visibleBanners.Count; i++)
        {
            var handle = _visibleBanners[i].Handle;
            heights[i] = handle.Height > 0 ? handle.Height : AlertBannerLayoutCalculator.DefaultBannerHeight;
            if (i == 0 && handle.Width > 0)
            {
                width = handle.Width;
            }
        }

        var rects = AlertBannerLayoutCalculator.CalculateStackPositions(workArea, heights, width);
        for (var i = 0; i < _visibleBanners.Count; i++)
        {
            var rect = rects[i];
            _visibleBanners[i].Handle.SetPosition(rect.Left, rect.Top);
        }
    }

    private void CloseAllBannersInternal()
    {
        _queuedMentions.Clear();

        if (_visibleBanners.Count > 0)
        {
            var toClose = _visibleBanners.ToArray();
            _visibleBanners.Clear();

            foreach (var entry in toClose)
            {
                entry.IsClosing = true;
                entry.StopAutoDismissTimer();
                entry.DetachHandlers();
                entry.Handle.Close();
            }
        }

        StopTimestampTimer();
    }

    private bool IsAlreadyTrackedLocked(string mentionId)
    {
        var normalized = mentionId.Trim();
        return IsAlreadyTrackedVisible(normalized) ||
            _queuedMentions.Any(q => q.Mentions.Any(
                m => string.Equals(m.Id.Trim(), normalized, StringComparison.OrdinalIgnoreCase)));
    }

    private bool IsAlreadyTrackedVisible(string mentionId)
    {
        var normalized = mentionId.Trim();
        return _visibleBanners.Any(v => v.ViewModel.ContainsMention(normalized));
    }

    private void EnsureTimestampTimerRunning()
    {
        if (IsDisposed || _visibleBanners.Count == 0 || _timestampRefreshTimer is not null)
        {
            return;
        }

        _timestampRefreshTimer = _timeProvider.CreateTimer(
            OnTimestampRefreshTick,
            state: null,
            TimestampRefreshInterval,
            TimestampRefreshInterval);
    }

    private void StopTimestampTimerIfIdle()
    {
        if (_visibleBanners.Count == 0)
        {
            StopTimestampTimer();
        }
    }

    private void StopTimestampTimer()
    {
        var timer = Interlocked.Exchange(ref _timestampRefreshTimer, null);
        timer?.Dispose();
    }

    private void OnTimestampRefreshTick(object? state)
    {
        if (IsDisposed)
        {
            return;
        }

        _uiDispatcher.BeginInvoke(() =>
        {
            if (IsDisposed || _visibleBanners.Count == 0)
            {
                return;
            }

            var nowUtc = _timeProvider.GetUtcNow();
            foreach (var entry in _visibleBanners)
            {
                entry.ViewModel.RefreshTimestamp(nowUtc);
            }
        });
    }

    private void StartAutoDismissTimer(VisibleBannerEntry entry)
    {
        if (_autoDismissDuration is not { } duration || IsDisposed || entry.IsClosing)
        {
            return;
        }

        entry.RemainingAutoDismiss = duration;
        if (entry.ViewModel.IsPeekExpanded)
        {
            entry.AutoDismissDeadlineUtc = null;
            return;
        }

        ArmAutoDismissTimer(entry, duration);
    }

    private void PauseAutoDismissTimer(VisibleBannerEntry entry)
    {
        if (!_autoDismissDuration.HasValue)
        {
            return;
        }

        entry.StopAutoDismissTimer();

        if (entry.AutoDismissDeadlineUtc is { } deadline)
        {
            var remaining = deadline - _timeProvider.GetUtcNow();
            entry.RemainingAutoDismiss = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            entry.AutoDismissDeadlineUtc = null;
        }
        else
        {
            entry.RemainingAutoDismiss ??= _autoDismissDuration.Value;
        }
    }

    private void ResumeAutoDismissTimer(VisibleBannerEntry entry)
    {
        if (_autoDismissDuration is not { } defaultDuration || IsDisposed || entry.IsClosing || entry.ViewModel.IsPeekExpanded)
        {
            return;
        }

        var remaining = entry.RemainingAutoDismiss ?? defaultDuration;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        entry.RemainingAutoDismiss = remaining;
        if (remaining == TimeSpan.Zero)
        {
            CloseVisibleBannerEntry(entry);
            return;
        }

        ArmAutoDismissTimer(entry, remaining);
    }

    private void ArmAutoDismissTimer(VisibleBannerEntry entry, TimeSpan delay)
    {
        entry.StopAutoDismissTimer();
        var clampedDelay = delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        entry.RemainingAutoDismiss = clampedDelay;
        entry.AutoDismissDeadlineUtc = _timeProvider.GetUtcNow() + clampedDelay;
        entry.AutoDismissTimer = _timeProvider.CreateTimer(
            OnAutoDismissTimerTick,
            entry,
            clampedDelay,
            Timeout.InfiniteTimeSpan);
    }

    private void OnAutoDismissTimerTick(object? state)
    {
        if (IsDisposed || state is not VisibleBannerEntry entry || entry.IsClosing)
        {
            return;
        }

        _uiDispatcher.BeginInvoke(() =>
        {
            if (IsDisposed || entry.IsClosing || entry.ViewModel.IsPeekExpanded)
            {
                return;
            }

            if (!_visibleBanners.Contains(entry))
            {
                return;
            }

            CloseVisibleBannerEntry(entry);
        });
    }

    private static BannerRect GetSystemWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        return new BannerRect(workArea.Left, workArea.Top, workArea.Width, workArea.Height);
    }

    private sealed class QueuedBannerEntry(
        AlertBannerGroupKey groupKey,
        IEnumerable<MentionNotificationViewModel> mentions)
    {
        public AlertBannerGroupKey GroupKey { get; } = groupKey;

        public List<MentionNotificationViewModel> Mentions { get; } = [.. mentions];

        public int Merge(IEnumerable<MentionNotificationViewModel> incoming)
        {
            var seen = new HashSet<string>(
                Mentions.Select(m => m.Id.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var added = 0;

            foreach (var item in incoming)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Id))
                {
                    continue;
                }

                if (seen.Add(item.Id.Trim()))
                {
                    Mentions.Add(item);
                    added++;
                }
            }

            return added;
        }
    }

    private sealed class VisibleBannerEntry(
        AlertBannerGroupKey groupKey,
        AlertBannerViewModel viewModel,
        IAlertBannerWindowHandle handle)
    {
        private EventHandler? _closedHandler;
        private EventHandler? _sizeChangedHandler;

        public AlertBannerGroupKey GroupKey { get; } = groupKey;

        public MentionNotificationViewModel Mention => ViewModel.Mention;

        public AlertBannerViewModel ViewModel { get; } = viewModel;

        public IAlertBannerWindowHandle Handle { get; } = handle;

        public bool IsClosing { get; set; }

        public ITimer? AutoDismissTimer { get; set; }

        public DateTimeOffset? AutoDismissDeadlineUtc { get; set; }

        public TimeSpan? RemainingAutoDismiss { get; set; }

        public void AttachHandlers(EventHandler closedHandler, EventHandler sizeChangedHandler)
        {
            _closedHandler = closedHandler;
            _sizeChangedHandler = sizeChangedHandler;
            Handle.Closed += closedHandler;
            Handle.SizeChanged += sizeChangedHandler;
        }

        public void DetachHandlers()
        {
            if (_closedHandler is not null)
            {
                Handle.Closed -= _closedHandler;
                _closedHandler = null;
            }

            if (_sizeChangedHandler is not null)
            {
                Handle.SizeChanged -= _sizeChangedHandler;
                _sizeChangedHandler = null;
            }
        }

        public void StopAutoDismissTimer()
        {
            var timer = AutoDismissTimer;
            AutoDismissTimer = null;
            timer?.Dispose();
        }
    }
}
