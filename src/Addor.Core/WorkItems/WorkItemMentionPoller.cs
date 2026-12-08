using System.Net;
using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Reliability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.WorkItems;

/// <summary>
/// Periodically polls Azure DevOps for work item comment mentions, performs first-run seeding
/// without emitting alerts, and notifies subscribers of newly unseen mentions.
/// </summary>
public sealed class WorkItemMentionPoller : IWorkItemMentionPoller, IHostedService, IDisposable
{
    private const string HealthSourceName = "WorkItemMentions";

    private readonly IConfigService _configService;
    private readonly IUserIdentityService _userIdentityService;
    private readonly IWorkItemApiClient _workItemApiClient;
    private readonly IWorkItemMentionExtractor _mentionExtractor;
    private readonly ISeenMentionStore _seenMentionStore;
    private readonly IWorkItemAssignmentStateStore? _assignmentStateStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkItemMentionPoller> _logger;
    private readonly PollingBackoffState _backoffState;
    private readonly IPollingHealthReporter? _healthReporter;

    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _activePollCts;
    private ITimer? _activeWaitTimer;
    private TaskCompletionSource<WaitWakeReason>? _activeWaitTcs;
    private TaskCompletionSource<bool>? _resumeSignalTcs;
    private bool _isDegradedWait;
    private bool _isSuspended;
    private bool _immediateCatchUpPending;
    private Task? _loopTask;
    private int _isPolling;
    private bool _isRunning;
    private bool _disposed;

    private enum WaitWakeReason
    {
        TimerElapsed,
        Suspended,
        ImmediateCatchUpRequested
    }

    public WorkItemMentionPoller(
        IConfigService configService,
        IUserIdentityService userIdentityService,
        IWorkItemApiClient workItemApiClient,
        IWorkItemMentionExtractor mentionExtractor,
        ISeenMentionStore seenMentionStore,
        TimeProvider? timeProvider = null,
        ILogger<WorkItemMentionPoller>? logger = null,
        PollingBackoffState? backoffState = null,
        IPollingHealthReporter? healthReporter = null,
        IWorkItemAssignmentStateStore? assignmentStateStore = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _userIdentityService = userIdentityService ?? throw new ArgumentNullException(nameof(userIdentityService));
        _workItemApiClient = workItemApiClient ?? throw new ArgumentNullException(nameof(workItemApiClient));
        _mentionExtractor = mentionExtractor ?? throw new ArgumentNullException(nameof(mentionExtractor));
        _seenMentionStore = seenMentionStore ?? throw new ArgumentNullException(nameof(seenMentionStore));
        _assignmentStateStore = assignmentStateStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<WorkItemMentionPoller>.Instance;
        _backoffState = backoffState ?? new PollingBackoffState();
        _healthReporter = healthReporter;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _isRunning;
            }
        }
    }

    public bool IsPolling => Volatile.Read(ref _isPolling) == 1;

    public int ConsecutiveTransientFailures => _backoffState.ConsecutiveFailures;

    public TimeSpan? CurrentBackoffDelay => _backoffState.CurrentBackoffDelay;

    public void ResetBackoff()
    {
        _backoffState.Reset();
        _healthReporter?.ResetSource(HealthSourceName);
        ResetWaitTimerIfDegraded();
    }

    public void SuspendPolling()
    {
        CancellationTokenSource? activePollCts;
        ITimer? waitTimer;
        TaskCompletionSource<WaitWakeReason>? waitTcs;
        bool shouldLog;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            shouldLog = !_isSuspended;
            _isSuspended = true;
            _immediateCatchUpPending = false;
            activePollCts = _activePollCts;
            waitTimer = _activeWaitTimer;
            waitTcs = _activeWaitTcs;
            _activeWaitTimer = null;
            _activeWaitTcs = null;
            _isDegradedWait = false;
        }

        if (activePollCts is not null)
        {
            try
            {
                activePollCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        waitTimer?.Dispose();
        waitTcs?.TrySetResult(WaitWakeReason.Suspended);

        if (shouldLog)
        {
            _logger.LogInformation("Suspended work item mention polling.");
        }
    }

    public void ResumePolling(bool triggerImmediateCatchUp = true)
    {
        TaskCompletionSource<bool>? resumeTcs = null;
        ITimer? waitTimer = null;
        TaskCompletionSource<WaitWakeReason>? waitTcs = null;

        _backoffState.Reset();
        _healthReporter?.ResetSource(HealthSourceName);

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            var wasSuspended = _isSuspended;
            _isSuspended = false;

            if (wasSuspended)
            {
                if (_resumeSignalTcs is not null)
                {
                    resumeTcs = _resumeSignalTcs;
                    _resumeSignalTcs = null;
                    _immediateCatchUpPending = false;
                }
                else
                {
                    _immediateCatchUpPending = triggerImmediateCatchUp;
                }
            }
            else if (triggerImmediateCatchUp && _isRunning)
            {
                if (_activeWaitTcs is not null)
                {
                    waitTimer = _activeWaitTimer;
                    waitTcs = _activeWaitTcs;
                    _activeWaitTimer = null;
                    _activeWaitTcs = null;
                    _isDegradedWait = false;
                }
                else
                {
                    _immediateCatchUpPending = true;
                }
            }
        }

        if (!triggerImmediateCatchUp)
        {
            ResetWaitTimerIfDegraded();
        }

        waitTimer?.Dispose();
        waitTcs?.TrySetResult(WaitWakeReason.ImmediateCatchUpRequested);
        resumeTcs?.TrySetResult(triggerImmediateCatchUp);

        _logger.LogInformation(
            "Resumed work item mention polling (triggerImmediateCatchUp={TriggerImmediateCatchUp}).",
            triggerImmediateCatchUp);
    }

    public event EventHandler<WorkItemMentionsDetectedEventArgs>? MentionsDetected;

    public event EventHandler<WorkItemAssignmentAlertsDetectedEventArgs>? AssignmentAlertsDetected;

    public event EventHandler<WorkItemPollCompletedEventArgs>? PollCompleted;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isRunning)
            {
                return Task.CompletedTask;
            }

            var interval = ResolvePollInterval(_configService.Current);
            _loopCts = new CancellationTokenSource();
            _isRunning = true;
            _configService.ConfigChanged += OnConfigChanged;
            _loopTask = RunLoopAsync(_loopCts.Token);

            _logger.LogInformation(
                "Started work item mention poller with interval {PollIntervalSeconds}s.",
                (int)interval.TotalSeconds);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? loopTask;
        CancellationTokenSource? loopCts;
        CancellationTokenSource? activePollCts;
        ITimer? waitTimer;
        TaskCompletionSource<WaitWakeReason>? waitTcs;
        TaskCompletionSource<bool>? resumeTcs;

        lock (_lifecycleLock)
        {
            if (!_isRunning && _loopTask is null)
            {
                _isSuspended = false;
                _immediateCatchUpPending = false;
                return;
            }

            _configService.ConfigChanged -= OnConfigChanged;
            _isRunning = false;
            _isSuspended = false;
            _immediateCatchUpPending = false;
            loopCts = _loopCts;
            activePollCts = _activePollCts;
            waitTimer = _activeWaitTimer;
            waitTcs = _activeWaitTcs;
            resumeTcs = _resumeSignalTcs;
            loopTask = _loopTask;
            _loopCts = null;
            _activeWaitTimer = null;
            _activeWaitTcs = null;
            _resumeSignalTcs = null;
            _isDegradedWait = false;
            _loopTask = null;
        }

        try
        {
            loopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            activePollCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        waitTimer?.Dispose();
        waitTcs?.TrySetCanceled();
        resumeTcs?.TrySetCanceled();

        if (loopTask is not null)
        {
            try
            {
                await loopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
            }
        }

        loopCts?.Dispose();
        _logger.LogInformation("Stopped work item mention poller.");
    }

    public async Task<WorkItemPollResult> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var startedAt = _timeProvider.GetUtcNow();
        if (!_pollGate.Wait(0))
        {
            _logger.LogDebug("Skipping work item poll because a previous poll is still in progress.");
            var skippedResult = new WorkItemPollResult
            {
                Outcome = WorkItemPollOutcome.SkippedAlreadyRunning,
                StartedAtUtc = startedAt,
                CompletedAtUtc = _timeProvider.GetUtcNow()
            };
            RaisePollCompleted(skippedResult);
            return skippedResult;
        }

        CancellationTokenSource pollCts;
        bool startCancelled;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                _pollGate.Release();
                throw new ObjectDisposedException(nameof(WorkItemMentionPoller));
            }

            pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activePollCts = pollCts;
            startCancelled = _isSuspended;
        }

        if (startCancelled)
        {
            pollCts.Cancel();
        }

        Interlocked.Exchange(ref _isPolling, 1);
        WorkItemPollResult result;
        try
        {
            result = await ExecutePollCoreAsync(startedAt, pollCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_activePollCts, pollCts))
                {
                    _activePollCts = null;
                }
            }

            pollCts.Dispose();
            Interlocked.Exchange(ref _isPolling, 0);
            _pollGate.Release();
        }

        if (result.Outcome is WorkItemPollOutcome.Succeeded or WorkItemPollOutcome.Seeded)
        {
            if (_backoffState.RecordSuccess())
            {
                _logger.LogInformation(
                    "Work item polling recovered from transient failures; resuming normal {PollIntervalSeconds}s interval.",
                    (int)ResolvePollInterval(_configService.Current).TotalSeconds);
                ResetWaitTimerIfDegraded();
            }

            _healthReporter?.ReportSuccess(HealthSourceName);
        }

        RaisePollCompleted(result);
        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CancellationTokenSource? loopCts;
        CancellationTokenSource? activePollCts;
        ITimer? waitTimer;
        TaskCompletionSource<WaitWakeReason>? waitTcs;
        TaskCompletionSource<bool>? resumeTcs;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isRunning = false;
            _isSuspended = false;
            _immediateCatchUpPending = false;
            _configService.ConfigChanged -= OnConfigChanged;
            loopCts = _loopCts;
            activePollCts = _activePollCts;
            waitTimer = _activeWaitTimer;
            waitTcs = _activeWaitTcs;
            resumeTcs = _resumeSignalTcs;
            _loopCts = null;
            _activeWaitTimer = null;
            _activeWaitTcs = null;
            _resumeSignalTcs = null;
            _isDegradedWait = false;
            _loopTask = null;
        }

        try
        {
            loopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            activePollCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        waitTimer?.Dispose();
        waitTcs?.TrySetCanceled();
        resumeTcs?.TrySetCanceled();
        loopCts?.Dispose();
        _pollGate.Dispose();
    }

    internal static TimeSpan ResolvePollInterval(AppConfig config)
    {
        var clampedSeconds = Math.Clamp(
            config.PollIntervalSeconds,
            AppConfig.MinPollIntervalSeconds,
            AppConfig.MaxPollIntervalSeconds);
        return TimeSpan.FromSeconds(clampedSeconds);
    }

    private async Task RunLoopAsync(CancellationToken loopToken)
    {
        try
        {
            while (!loopToken.IsCancellationRequested)
            {
                if (IsSuspendedLocked())
                {
                    var shouldPollImmediately = await WaitWhileSuspendedAsync(loopToken).ConfigureAwait(false);
                    if (loopToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!shouldPollImmediately)
                    {
                        var resumeWaitReason = await WaitNextDelayAsync(
                            ResolvePollInterval(_configService.Current),
                            isDegradedWait: false,
                            loopToken).ConfigureAwait(false);
                        if (resumeWaitReason == WaitWakeReason.Suspended)
                        {
                            continue;
                        }

                        if (loopToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }

                var result = await PollOnceAsync(loopToken).ConfigureAwait(false);
                if (loopToken.IsCancellationRequested)
                {
                    break;
                }

                if (TryConsumePostPollAction(out var waitBecauseSuspended, out var pollImmediatelyAgain))
                {
                    if (waitBecauseSuspended || pollImmediatelyAgain)
                    {
                        continue;
                    }
                }

                TimeSpan nextDelay;
                bool isDegradedWait;
                if (result.Outcome == WorkItemPollOutcome.Failed
                    && TransientFaultClassifier.IsTransient(result.Error, loopToken))
                {
                    var hasRetryAfter = TransientFaultClassifier.TryExtractRetryAfter(result.Error, out var retryAfter);
                    nextDelay = _backoffState.RecordFailure(hasRetryAfter ? retryAfter : null);
                    isDegradedWait = true;

                    _healthReporter?.ReportTransientFailure(HealthSourceName, result.Error, nextDelay);
                    _logger.LogWarning(
                        result.Error,
                        "Work item poll failed transiently (consecutive failures: {ConsecutiveFailures}); backing off for {BackoffSeconds:F1}s.",
                        _backoffState.ConsecutiveFailures,
                        nextDelay.TotalSeconds);
                }
                else
                {
                    nextDelay = ResolvePollInterval(_configService.Current);
                    isDegradedWait = false;
                }

                await WaitNextDelayAsync(nextDelay, isDegradedWait, loopToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (loopToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (loopToken.IsCancellationRequested || _disposed)
        {
        }
    }

    private bool IsSuspendedLocked()
    {
        lock (_lifecycleLock)
        {
            return _isSuspended;
        }
    }

    private bool TryConsumePostPollAction(out bool waitBecauseSuspended, out bool pollImmediatelyAgain)
    {
        lock (_lifecycleLock)
        {
            waitBecauseSuspended = _isSuspended;
            if (_isSuspended)
            {
                _immediateCatchUpPending = false;
                pollImmediatelyAgain = false;
                return true;
            }

            if (_immediateCatchUpPending)
            {
                _immediateCatchUpPending = false;
                pollImmediatelyAgain = true;
                return true;
            }

            pollImmediatelyAgain = false;
            return false;
        }
    }

    private async Task<bool> WaitWhileSuspendedAsync(CancellationToken loopToken)
    {
        TaskCompletionSource<bool> resumeTcs;
        lock (_lifecycleLock)
        {
            if (_disposed || !_isRunning || loopToken.IsCancellationRequested)
            {
                return false;
            }

            if (!_isSuspended)
            {
                var immediate = _immediateCatchUpPending;
                _immediateCatchUpPending = false;
                return immediate;
            }

            resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _resumeSignalTcs = resumeTcs;
        }

        using var registration = loopToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(),
            resumeTcs);

        try
        {
            return await resumeTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_resumeSignalTcs, resumeTcs))
                {
                    _resumeSignalTcs = null;
                }
            }
        }
    }

    private async Task<WaitWakeReason> WaitNextDelayAsync(TimeSpan delay, bool isDegradedWait, CancellationToken loopToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            loopToken.ThrowIfCancellationRequested();
            lock (_lifecycleLock)
            {
                if (_isSuspended)
                {
                    return WaitWakeReason.Suspended;
                }

                if (_immediateCatchUpPending)
                {
                    _immediateCatchUpPending = false;
                    return WaitWakeReason.ImmediateCatchUpRequested;
                }
            }

            await Task.Yield();
            return WaitWakeReason.TimerElapsed;
        }

        var tcs = new TaskCompletionSource<WaitWakeReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        ITimer? timer;

        lock (_lifecycleLock)
        {
            if (_disposed || !_isRunning || loopToken.IsCancellationRequested)
            {
                return WaitWakeReason.TimerElapsed;
            }

            if (_isSuspended)
            {
                return WaitWakeReason.Suspended;
            }

            if (_immediateCatchUpPending)
            {
                _immediateCatchUpPending = false;
                return WaitWakeReason.ImmediateCatchUpRequested;
            }

            var effectiveDelay = isDegradedWait ? delay : ResolvePollInterval(_configService.Current);
            timer = _timeProvider.CreateTimer(
                static state => ((TaskCompletionSource<WaitWakeReason>)state!).TrySetResult(WaitWakeReason.TimerElapsed),
                tcs,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _activeWaitTimer = timer;
            _activeWaitTcs = tcs;
            _isDegradedWait = isDegradedWait;
            timer.Change(effectiveDelay, Timeout.InfiniteTimeSpan);
        }

        using var registration = loopToken.Register(
            static state => ((TaskCompletionSource<WaitWakeReason>)state!).TrySetCanceled(),
            tcs);

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_activeWaitTimer, timer))
                {
                    _activeWaitTimer = null;
                    _isDegradedWait = false;
                }

                if (ReferenceEquals(_activeWaitTcs, tcs))
                {
                    _activeWaitTcs = null;
                }
            }

            timer.Dispose();
        }
    }

    private void ResetWaitTimerIfDegraded()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || !_isRunning || !_isDegradedWait || _activeWaitTimer is null)
            {
                return;
            }

            _isDegradedWait = false;
            var interval = ResolvePollInterval(_configService.Current);
            try
            {
                _activeWaitTimer.Change(interval, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task<WorkItemPollResult> ExecutePollCoreAsync(
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        var workItemsScanned = 0;
        var commentsScanned = 0;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var config = _configService.Current;
            if (string.IsNullOrWhiteSpace(config.OrganizationUrl))
            {
                _logger.LogDebug("Skipping work item poll because OrganizationUrl is not configured.");
                return new WorkItemPollResult
                {
                    Outcome = WorkItemPollOutcome.SkippedUnconfigured,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = _timeProvider.GetUtcNow()
                };
            }

            var identity = await _userIdentityService
                .GetCurrentUserAsync(config.OrganizationUrl, cancellationToken)
                .ConfigureAwait(false);

            var (distinctIds, fallbackProjectsById) = await CollectWorkItemIdsAsync(
                config.OrganizationUrl,
                config.Projects,
                cancellationToken).ConfigureAwait(false);

            var discoveredMentions = new List<WorkItemMention>();
            var seenDiscoveredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (distinctIds.Count > 0)
            {
                var metadataList = await _workItemApiClient
                    .GetWorkItemMetadataAsync(config.OrganizationUrl, null, distinctIds, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var item in metadataList)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    workItemsScanned++;

                    fallbackProjectsById.TryGetValue(item.Id, out var fallbackProject);
                    var project = !string.IsNullOrWhiteSpace(item.TeamProject)
                        ? item.TeamProject.Trim()
                        : fallbackProject;

                    if (string.IsNullOrWhiteSpace(project))
                    {
                        _logger.LogWarning(
                            "Skipping work item {WorkItemId} because neither TeamProject metadata nor configured project scope is available.",
                            item.Id);
                        continue;
                    }

                    var comments = await _workItemApiClient
                        .GetWorkItemCommentsAsync(config.OrganizationUrl, project, item.Id, cancellationToken)
                        .ConfigureAwait(false);

                    commentsScanned += comments.Count;

                    var extracted = _mentionExtractor.ExtractMentions(
                        item,
                        comments,
                        identity.Id,
                        organizationUrl: config.OrganizationUrl);

                    foreach (var mention in extracted)
                    {
                        if (seenDiscoveredKeys.Add(mention.MentionKey))
                        {
                            discoveredMentions.Add(mention);
                        }
                    }
                }
            }

            var allKeys = discoveredMentions.Select(m => m.MentionKey).ToArray();
            var mentionsSeeded = false;
            WorkItemMention[] emittedMentions = [];

            if (!_seenMentionStore.IsInitialized)
            {
                mentionsSeeded = true;
                if (allKeys.Length > 0)
                {
                    _seenMentionStore.MarkSeen(allKeys);
                }
                else
                {
                    _seenMentionStore.MarkInitialized();
                }

                _logger.LogInformation(
                    "First-run work item mention seeding completed: seeded {SeededCount} mention(s) across {WorkItemCount} work item(s) with 0 alerts emitted.",
                    allKeys.Length,
                    workItemsScanned);
            }
            else
            {
                var unseenKeys = _seenMentionStore.FilterUnseen(allKeys);
                if (unseenKeys.Count > 0)
                {
                    var unseenKeySet = new HashSet<string>(unseenKeys, StringComparer.OrdinalIgnoreCase);
                    emittedMentions = discoveredMentions
                        .Where(m => unseenKeySet.Contains(m.MentionKey))
                        .ToArray();

                    _seenMentionStore.MarkSeen(emittedMentions.Select(m => m.MentionKey));
                    RaiseMentionsDetected(emittedMentions, _timeProvider.GetUtcNow());
                }
            }

            var emittedAssignmentAlerts = await PollWorkItemAssignmentsAsync(
                config,
                identity,
                cancellationToken).ConfigureAwait(false);

            if (mentionsSeeded)
            {
                return new WorkItemPollResult
                {
                    Outcome = WorkItemPollOutcome.Seeded,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = _timeProvider.GetUtcNow(),
                    WorkItemsScanned = workItemsScanned,
                    CommentsScanned = commentsScanned,
                    MentionsDiscovered = discoveredMentions.Count,
                    EmittedMentions = [],
                    EmittedAssignmentAlerts = emittedAssignmentAlerts
                };
            }

            _logger.LogDebug(
                "Work item poll succeeded: scanned {WorkItemCount} work item(s), {CommentCount} comment(s), discovered {DiscoveredCount} mention(s), emitted {EmittedCount} new mention(s), emitted {AssignmentAlertCount} assignment alert(s).",
                workItemsScanned,
                commentsScanned,
                discoveredMentions.Count,
                emittedMentions.Length,
                emittedAssignmentAlerts.Length);

            return new WorkItemPollResult
            {
                Outcome = WorkItemPollOutcome.Succeeded,
                StartedAtUtc = startedAt,
                CompletedAtUtc = _timeProvider.GetUtcNow(),
                WorkItemsScanned = workItemsScanned,
                CommentsScanned = commentsScanned,
                MentionsDiscovered = discoveredMentions.Count,
                EmittedMentions = emittedMentions,
                EmittedAssignmentAlerts = emittedAssignmentAlerts
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Work item poll was cancelled.");
            return new WorkItemPollResult
            {
                Outcome = WorkItemPollOutcome.Cancelled,
                StartedAtUtc = startedAt,
                CompletedAtUtc = _timeProvider.GetUtcNow(),
                WorkItemsScanned = workItemsScanned,
                CommentsScanned = commentsScanned
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _logger.LogWarning(
                ex,
                "Work item poll hit HTTP 429 rate limiting; will retry on the next polling interval.");
            return CreateFailedResult(startedAt, workItemsScanned, commentsScanned, ex);
        }
        catch (AzdoAuthException ex)
        {
            _logger.LogWarning(
                ex,
                "Work item poll failed due to authentication error ({FailureKind}); will retry on the next polling interval.",
                ex.FailureKind);
            return CreateFailedResult(startedAt, workItemsScanned, commentsScanned, ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Work item poll failed transiently; will retry on the next polling interval.");
            return CreateFailedResult(startedAt, workItemsScanned, commentsScanned, ex);
        }
    }

    private async Task<WorkItemAssignmentAlert[]> PollWorkItemAssignmentsAsync(
        AppConfig config,
        AzdoUserIdentity identity,
        CancellationToken cancellationToken)
    {
        if (_assignmentStateStore is null
            || (!config.AlertOnWorkItemAssignedToMe && !config.AlertOnWorkItemReassignedAway))
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();

        var assignedIds = await CollectAssignedToMeWorkItemIdsAsync(
            config.OrganizationUrl,
            config.Projects,
            cancellationToken).ConfigureAwait(false);

        IReadOnlyList<WorkItemMetadata> assignedMetadata = assignedIds.Count > 0
            ? await _workItemApiClient
                .GetWorkItemMetadataAsync(config.OrganizationUrl, null, assignedIds, cancellationToken)
                .ConfigureAwait(false)
            : [];

        IReadOnlyList<WorkItemMetadata> verifiedMissingMetadata = [];
        if (_assignmentStateStore.IsInitialized)
        {
            var assignedIdSet = new HashSet<int>(assignedIds);
            var missingTrackedIds = _assignmentStateStore.GetTrackedWorkItemIds()
                .Where(id => !assignedIdSet.Contains(id))
                .ToList();

            if (missingTrackedIds.Count > 0)
            {
                verifiedMissingMetadata = await _workItemApiClient
                    .GetWorkItemMetadataAsync(config.OrganizationUrl, null, missingTrackedIds, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var detectedAlerts = _assignmentStateStore.Reconcile(
            assignedMetadata,
            verifiedMissingMetadata,
            identity,
            config.OrganizationUrl);

        if (detectedAlerts.Count == 0)
        {
            return [];
        }

        var filteredAlerts = detectedAlerts
            .Where(alert => alert.ChangeKind == WorkItemAssignmentChangeKind.AssignedToMe
                ? config.AlertOnWorkItemAssignedToMe
                : config.AlertOnWorkItemReassignedAway)
            .ToArray();

        if (filteredAlerts.Length > 0)
        {
            RaiseAssignmentAlertsDetected(filteredAlerts, _timeProvider.GetUtcNow());
        }

        return filteredAlerts;
    }

    private async Task<List<int>> CollectAssignedToMeWorkItemIdsAsync(
        string organizationUrl,
        IReadOnlyList<string> configuredProjects,
        CancellationToken cancellationToken)
    {
        var normalizedProjects = NormalizeProjects(configuredProjects);
        var distinctIds = new List<int>();
        var seenIds = new HashSet<int>();

        if (normalizedProjects.Count == 0)
        {
            var ids = await _workItemApiClient
                .QueryAssignedToMeWorkItemIdsAsync(organizationUrl, null, cancellationToken)
                .ConfigureAwait(false);

            foreach (var id in ids)
            {
                if (id > 0 && seenIds.Add(id))
                {
                    distinctIds.Add(id);
                }
            }

            return distinctIds;
        }

        foreach (var project in normalizedProjects)
        {
            var ids = await _workItemApiClient
                .QueryAssignedToMeWorkItemIdsAsync(organizationUrl, project, cancellationToken)
                .ConfigureAwait(false);

            foreach (var id in ids)
            {
                if (id > 0 && seenIds.Add(id))
                {
                    distinctIds.Add(id);
                }
            }
        }

        return distinctIds;
    }

    private async Task<(List<int> DistinctIds, Dictionary<int, string?> FallbackProjectsById)> CollectWorkItemIdsAsync(
        string organizationUrl,
        IReadOnlyList<string> configuredProjects,
        CancellationToken cancellationToken)
    {
        var normalizedProjects = NormalizeProjects(configuredProjects);
        var distinctIds = new List<int>();
        var fallbackProjectsById = new Dictionary<int, string?>();
        var seenIds = new HashSet<int>();

        if (normalizedProjects.Count == 0)
        {
            var ids = await _workItemApiClient
                .QueryRecentMentionWorkItemIdsAsync(organizationUrl, null, cancellationToken)
                .ConfigureAwait(false);

            foreach (var id in ids)
            {
                if (id > 0 && seenIds.Add(id))
                {
                    distinctIds.Add(id);
                    fallbackProjectsById[id] = null;
                }
            }

            return (distinctIds, fallbackProjectsById);
        }

        foreach (var project in normalizedProjects)
        {
            var ids = await _workItemApiClient
                .QueryRecentMentionWorkItemIdsAsync(organizationUrl, project, cancellationToken)
                .ConfigureAwait(false);

            foreach (var id in ids)
            {
                if (id > 0 && seenIds.Add(id))
                {
                    distinctIds.Add(id);
                    fallbackProjectsById[id] = project;
                }
            }
        }

        return (distinctIds, fallbackProjectsById);
    }

    private static List<string> NormalizeProjects(IReadOnlyList<string> configuredProjects)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in configuredProjects)
        {
            if (string.IsNullOrWhiteSpace(project))
            {
                continue;
            }

            var trimmed = project.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private WorkItemPollResult CreateFailedResult(
        DateTimeOffset startedAt,
        int workItemsScanned,
        int commentsScanned,
        Exception error)
    {
        return new WorkItemPollResult
        {
            Outcome = WorkItemPollOutcome.Failed,
            StartedAtUtc = startedAt,
            CompletedAtUtc = _timeProvider.GetUtcNow(),
            WorkItemsScanned = workItemsScanned,
            CommentsScanned = commentsScanned,
            Error = error
        };
    }

    private void OnConfigChanged(object? sender, ConfigChangedEventArgs e)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || !_isRunning)
            {
                return;
            }

            var newInterval = ResolvePollInterval(e.NewConfig);
            _logger.LogInformation(
                "Updated work item poller interval to {PollIntervalSeconds}s.",
                (int)newInterval.TotalSeconds);

            if (_activeWaitTimer is not null && !_isDegradedWait && !_backoffState.IsDegraded)
            {
                try
                {
                    _activeWaitTimer.Change(newInterval, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void RaiseMentionsDetected(IReadOnlyList<WorkItemMention> mentions, DateTimeOffset detectedAtUtc)
    {
        var handler = MentionsDetected;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new WorkItemMentionsDetectedEventArgs(mentions, detectedAtUtc));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from WorkItemMentionPoller.MentionsDetected subscriber.");
        }
    }

    private void RaiseAssignmentAlertsDetected(
        IReadOnlyList<WorkItemAssignmentAlert> alerts,
        DateTimeOffset detectedAtUtc)
    {
        var handler = AssignmentAlertsDetected;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new WorkItemAssignmentAlertsDetectedEventArgs(alerts, detectedAtUtc));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from WorkItemMentionPoller.AssignmentAlertsDetected subscriber.");
        }
    }

    private void RaisePollCompleted(WorkItemPollResult result)
    {
        var handler = PollCompleted;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new WorkItemPollCompletedEventArgs(result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from WorkItemMentionPoller.PollCompleted subscriber.");
        }
    }
}
