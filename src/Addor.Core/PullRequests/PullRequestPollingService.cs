using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Reliability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.PullRequests;

/// <summary>
/// Periodically polls Azure DevOps for active pull request thread mentions with bounded concurrency,
/// per-pull-request error isolation, cold-start baseline seeding, and dynamic poll-interval updates.
/// </summary>
public sealed class PullRequestPollingService : IPullRequestPollingService, IHostedService, IDisposable
{
    /// <summary>
    /// Default maximum number of concurrent pull request thread fetch operations per cycle.
    /// </summary>
    public const int DefaultMaxConcurrency = 4;

    private const string HealthSourceName = "PullRequests";

    private readonly IConfigService _configService;
    private readonly IUserIdentityService _userIdentityService;
    private readonly IAzureDevOpsPrClient _prClient;
    private readonly IPullRequestChangeTracker _changeTracker;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxConcurrency;
    private readonly ILogger<PullRequestPollingService> _logger;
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

    /// <summary>
    /// Initializes a new instance of the <see cref="PullRequestPollingService"/> class.
    /// </summary>
    /// <param name="configService">The configuration service providing organization, project scope, and poll interval.</param>
    /// <param name="userIdentityService">The service used to resolve the signed-in Azure DevOps user identity.</param>
    /// <param name="prClient">The Azure DevOps pull request REST client.</param>
    /// <param name="changeTracker">The pull request thread change tracker and mention deduplication coordinator.</param>
    /// <param name="timeProvider">Optional time provider for scheduling and timestamps.</param>
    /// <param name="maxConcurrency">Maximum number of concurrent pull request thread fetches per poll cycle.</param>
    /// <param name="logger">Optional structured logger.</param>
    /// <param name="backoffState">Optional exponential backoff state for transient failures.</param>
    /// <param name="healthReporter">Optional health reporter for tray degraded-status reflection.</param>
    public PullRequestPollingService(
        IConfigService configService,
        IUserIdentityService userIdentityService,
        IAzureDevOpsPrClient prClient,
        IPullRequestChangeTracker changeTracker,
        TimeProvider? timeProvider = null,
        int maxConcurrency = DefaultMaxConcurrency,
        ILogger<PullRequestPollingService>? logger = null,
        PollingBackoffState? backoffState = null,
        IPollingHealthReporter? healthReporter = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _userIdentityService = userIdentityService ?? throw new ArgumentNullException(nameof(userIdentityService));
        _prClient = prClient ?? throw new ArgumentNullException(nameof(prClient));
        _changeTracker = changeTracker ?? throw new ArgumentNullException(nameof(changeTracker));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);

        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxConcurrency = maxConcurrency;
        _logger = logger ?? NullLogger<PullRequestPollingService>.Instance;
        _backoffState = backoffState ?? new PollingBackoffState();
        _healthReporter = healthReporter;
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
    public bool IsPolling => Volatile.Read(ref _isPolling) == 1;

    /// <summary>
    /// Gets the count of consecutive transient polling failures currently tracked for backoff.
    /// </summary>
    public int ConsecutiveTransientFailures => _backoffState.ConsecutiveFailures;

    /// <summary>
    /// Gets the current backoff delay if the poller is in a transient-failure backoff state.
    /// </summary>
    public TimeSpan? CurrentBackoffDelay => _backoffState.CurrentBackoffDelay;

    /// <inheritdoc />
    public void ResetBackoff()
    {
        _backoffState.Reset();
        _healthReporter?.ResetSource(HealthSourceName);
        ResetWaitTimerIfDegraded();
    }

    /// <inheritdoc />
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
            _logger.LogInformation("Suspended pull request polling.");
        }
    }

    /// <inheritdoc />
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
            "Resumed pull request polling (triggerImmediateCatchUp={TriggerImmediateCatchUp}).",
            triggerImmediateCatchUp);
    }

    /// <inheritdoc />
    public event EventHandler<PullRequestMentionsDetectedEventArgs>? MentionsDetected;

    /// <inheritdoc />
    public event EventHandler<PullRequestReviewerAlertsDetectedEventArgs>? ReviewerAlertsDetected;

    /// <inheritdoc />
    public event EventHandler<PullRequestOwnedCommentAlertsDetectedEventArgs>? OwnedPrCommentAlertsDetected;

    /// <inheritdoc />
    public event EventHandler<PullRequestPollCompletedEventArgs>? PollCompleted;

    /// <inheritdoc />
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
                "Started pull request polling service with interval {PollIntervalSeconds}s and max concurrency {MaxConcurrency}.",
                (int)interval.TotalSeconds,
                _maxConcurrency);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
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
        _logger.LogInformation("Stopped pull request polling service.");
    }

    /// <inheritdoc />
    public async Task<PullRequestPollResult> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var startedAt = _timeProvider.GetUtcNow();
        if (!_pollGate.Wait(0))
        {
            _logger.LogDebug("Skipping pull request poll because a previous poll is still in progress.");
            var skippedResult = new PullRequestPollResult
            {
                Outcome = PullRequestPollOutcome.SkippedAlreadyRunning,
                StartedAtUtc = startedAt,
                CompletedAtUtc = _timeProvider.GetUtcNow()
            };
            LogCycleMetrics(skippedResult);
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
                throw new ObjectDisposedException(nameof(PullRequestPollingService));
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
        PullRequestPollResult result;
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

        if (result.Outcome is PullRequestPollOutcome.Succeeded or PullRequestPollOutcome.Seeded)
        {
            if (_backoffState.RecordSuccess())
            {
                _logger.LogInformation(
                    "Pull request polling recovered from transient failures; resuming normal {PollIntervalSeconds}s interval.",
                    (int)ResolvePollInterval(_configService.Current).TotalSeconds);
                ResetWaitTimerIfDegraded();
            }

            _healthReporter?.ReportSuccess(HealthSourceName);
        }

        LogCycleMetrics(result);
        RaisePollCompleted(result);
        return result;
    }

    /// <summary>
    /// Stops the polling loop and releases managed synchronization primitives.
    /// </summary>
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
                var isWholeCycleTransientFailure = result.Outcome == PullRequestPollOutcome.Failed
                    || (result.Outcome == PullRequestPollOutcome.PartialFailure && result.PullRequestsScanned == 0);

                if (isWholeCycleTransientFailure
                    && TransientFaultClassifier.IsTransient(result.Error, loopToken))
                {
                    var hasRetryAfter = TransientFaultClassifier.TryExtractRetryAfter(result.Error, out var retryAfter);
                    nextDelay = _backoffState.RecordFailure(hasRetryAfter ? retryAfter : null);
                    isDegradedWait = true;

                    _healthReporter?.ReportTransientFailure(HealthSourceName, result.Error, nextDelay);
                    _logger.LogWarning(
                        result.Error,
                        "Pull request poll failed transiently (consecutive failures: {ConsecutiveFailures}); backing off for {BackoffSeconds:F1}s.",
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

    private async Task<PullRequestPollResult> ExecutePollCoreAsync(
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        var pullRequestsScanned = 0;
        var threadsEvaluated = 0;
        var threadsSkipped = 0;
        var mentionsDiscovered = 0;
        var failedPullRequests = 0;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var config = _configService.Current;
            if (string.IsNullOrWhiteSpace(config.OrganizationUrl))
            {
                _logger.LogDebug("Skipping pull request poll because OrganizationUrl is not configured.");
                return new PullRequestPollResult
                {
                    Outcome = PullRequestPollOutcome.SkippedUnconfigured,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = _timeProvider.GetUtcNow()
                };
            }

            var identity = await _userIdentityService
                .GetCurrentUserAsync(config.OrganizationUrl, cancellationToken)
                .ConfigureAwait(false);

            var isColdStart = !_changeTracker.IsBaselineInitialized;
            var isOwnedCommentsColdStart = !_changeTracker.IsOwnedCommentsBaselineInitialized;
            var alertOnOwnedPrComments = config.AlertOnOwnedPrComments;

            var listing = await ListActivePullRequestsAsync(
                config.OrganizationUrl,
                config.Projects,
                cancellationToken).ConfigureAwait(false);

            var activePullRequests = listing.PullRequests;
            var outcomes = new PullRequestTaskOutcome[activePullRequests.Count];

            if (activePullRequests.Count > 0)
            {
                using var concurrencyGate = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
                var tasks = new Task[activePullRequests.Count];

                for (var i = 0; i < activePullRequests.Count; i++)
                {
                    var index = i;
                    var pr = activePullRequests[i];
                    tasks[i] = ProcessSinglePullRequestAsync(
                        index,
                        pr,
                        config.OrganizationUrl,
                        identity.Id,
                        isColdStart,
                        alertOnOwnedPrComments,
                        isOwnedCommentsColdStart,
                        concurrencyGate,
                        outcomes,
                        cancellationToken);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            var emittedMentionsList = new List<PullRequestMention>();
            var seenEmittedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var emittedOwnedPrCommentAlertsList = new List<OwnedPullRequestCommentAlert>();
            var seenOwnedCommentAlertKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Exception? firstError = listing.FirstProjectError;

            for (var i = 0; i < outcomes.Length; i++)
            {
                var outcome = outcomes[i];
                if (outcome.Error is not null)
                {
                    failedPullRequests++;
                    firstError ??= outcome.Error;
                    continue;
                }

                if (outcome.Result is null)
                {
                    continue;
                }

                pullRequestsScanned++;
                threadsEvaluated += outcome.Result.ThreadsEvaluated;
                threadsSkipped += outcome.Result.ThreadsSkipped;
                mentionsDiscovered += outcome.Result.MentionsDiscovered;

                if (!isColdStart && outcome.Result.NewMentions.Count > 0)
                {
                    foreach (var mention in outcome.Result.NewMentions)
                    {
                        if (seenEmittedKeys.Add(mention.MentionKey))
                        {
                            emittedMentionsList.Add(mention);
                        }
                    }
                }

                if (!isColdStart && !isOwnedCommentsColdStart && outcome.Result.NewOwnedPrCommentAlerts.Count > 0)
                {
                    foreach (var alert in outcome.Result.NewOwnedPrCommentAlerts)
                    {
                        if (seenOwnedCommentAlertKeys.Add(alert.AlertKey))
                        {
                            emittedOwnedPrCommentAlertsList.Add(alert);
                        }
                    }
                }
            }

            if (!listing.HadProjectFailures)
            {
                var activePrKeys = activePullRequests.Select(pr => (pr.RepositoryId, pr.PullRequestId));
                _changeTracker.PruneInactivePullRequests(activePrKeys);
            }

            var hasFailures = failedPullRequests > 0 || listing.HadProjectFailures;

            var reviewerAlerts = _changeTracker.ProcessReviewerAssignments(
                activePullRequests,
                identity.Id,
                config.OrganizationUrl,
                isColdStart,
                config.AlertOnNewReviewerAssignment,
                config.AlertOnReviewerRemovalOrStatusChange);

            if (isColdStart)
            {
                if (!hasFailures)
                {
                    _changeTracker.CompleteBaselineSeed();
                    if (isOwnedCommentsColdStart)
                    {
                        _changeTracker.CompleteOwnedCommentsBaselineSeed();
                    }
                }

                return new PullRequestPollResult
                {
                    Outcome = hasFailures ? PullRequestPollOutcome.PartialFailure : PullRequestPollOutcome.Seeded,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = _timeProvider.GetUtcNow(),
                    PullRequestsScanned = pullRequestsScanned,
                    ThreadsEvaluated = threadsEvaluated,
                    ThreadsSkipped = threadsSkipped,
                    MentionsDiscovered = mentionsDiscovered,
                    FailedPullRequests = failedPullRequests,
                    EmittedMentions = [],
                    EmittedReviewerAlerts = [],
                    EmittedOwnedPrCommentAlerts = [],
                    Error = firstError
                };
            }

            if (isOwnedCommentsColdStart && !hasFailures)
            {
                _changeTracker.CompleteOwnedCommentsBaselineSeed();
            }

            PullRequestMention[] emittedMentions = emittedMentionsList.Count > 0
                ? [.. emittedMentionsList]
                : [];

            PullRequestReviewerAlert[] emittedReviewerAlerts = reviewerAlerts.Count > 0
                ? [.. reviewerAlerts]
                : [];

            OwnedPullRequestCommentAlert[] emittedOwnedPrCommentAlerts = emittedOwnedPrCommentAlertsList.Count > 0
                ? [.. emittedOwnedPrCommentAlertsList]
                : [];

            if (emittedMentions.Length > 0)
            {
                RaiseMentionsDetected(emittedMentions, _timeProvider.GetUtcNow());
            }

            if (emittedReviewerAlerts.Length > 0)
            {
                RaiseReviewerAlertsDetected(emittedReviewerAlerts, _timeProvider.GetUtcNow());
            }

            if (emittedOwnedPrCommentAlerts.Length > 0)
            {
                RaiseOwnedPrCommentAlertsDetected(emittedOwnedPrCommentAlerts, _timeProvider.GetUtcNow());
            }

            return new PullRequestPollResult
            {
                Outcome = hasFailures ? PullRequestPollOutcome.PartialFailure : PullRequestPollOutcome.Succeeded,
                StartedAtUtc = startedAt,
                CompletedAtUtc = _timeProvider.GetUtcNow(),
                PullRequestsScanned = pullRequestsScanned,
                ThreadsEvaluated = threadsEvaluated,
                ThreadsSkipped = threadsSkipped,
                MentionsDiscovered = mentionsDiscovered,
                FailedPullRequests = failedPullRequests,
                EmittedMentions = emittedMentions,
                EmittedReviewerAlerts = emittedReviewerAlerts,
                EmittedOwnedPrCommentAlerts = emittedOwnedPrCommentAlerts,
                Error = firstError
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Pull request poll was cancelled.");
            return new PullRequestPollResult
            {
                Outcome = PullRequestPollOutcome.Cancelled,
                StartedAtUtc = startedAt,
                CompletedAtUtc = _timeProvider.GetUtcNow(),
                PullRequestsScanned = pullRequestsScanned,
                ThreadsEvaluated = threadsEvaluated,
                ThreadsSkipped = threadsSkipped,
                MentionsDiscovered = mentionsDiscovered,
                FailedPullRequests = failedPullRequests
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _logger.LogWarning(
                ex,
                "Pull request poll hit HTTP 429 rate limiting; will retry on the next polling interval.");
            return CreateFailedResult(startedAt, pullRequestsScanned, threadsEvaluated, threadsSkipped, mentionsDiscovered, failedPullRequests, ex);
        }
        catch (AzdoAuthException ex)
        {
            _logger.LogWarning(
                ex,
                "Pull request poll failed due to authentication error ({FailureKind}); will retry on the next polling interval.",
                ex.FailureKind);
            return CreateFailedResult(startedAt, pullRequestsScanned, threadsEvaluated, threadsSkipped, mentionsDiscovered, failedPullRequests, ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Pull request poll failed transiently; will retry on the next polling interval.");
            return CreateFailedResult(startedAt, pullRequestsScanned, threadsEvaluated, threadsSkipped, mentionsDiscovered, failedPullRequests, ex);
        }
    }

    private async Task<ActivePullRequestListingResult> ListActivePullRequestsAsync(
        string organizationUrl,
        IReadOnlyList<string> configuredProjects,
        CancellationToken cancellationToken)
    {
        var normalizedProjects = NormalizeProjects(configuredProjects);
        var deduplicated = new List<PullRequestInfo>();
        var seenKeys = new HashSet<PullRequestKey>();

        if (normalizedProjects.Count == 0)
        {
            var prs = await _prClient
                .GetActivePullRequestsAsync(organizationUrl, null, null, cancellationToken)
                .ConfigureAwait(false);

            AddDeduplicatedPullRequests(prs, deduplicated, seenKeys);
            return new ActivePullRequestListingResult(deduplicated, HadProjectFailures: false, FirstProjectError: null);
        }

        var failedProjectsCount = 0;
        Exception? firstProjectError = null;

        foreach (var project in normalizedProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var prs = await _prClient
                    .GetActivePullRequestsAsync(organizationUrl, project, null, cancellationToken)
                    .ConfigureAwait(false);

                AddDeduplicatedPullRequests(prs, deduplicated, seenKeys);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedProjectsCount++;
                firstProjectError ??= ex;
                _logger.LogWarning(
                    ex,
                    "Failed to list active pull requests for project {Project}; continuing remaining projects.",
                    project);
            }
        }

        if (failedProjectsCount == normalizedProjects.Count && firstProjectError is not null)
        {
            ExceptionDispatchInfo.Capture(firstProjectError).Throw();
        }

        return new ActivePullRequestListingResult(
            deduplicated,
            HadProjectFailures: failedProjectsCount > 0,
            FirstProjectError: firstProjectError);
    }

    private async Task ProcessSinglePullRequestAsync(
        int index,
        PullRequestInfo pullRequest,
        string organizationUrl,
        Guid currentUserId,
        bool isColdStart,
        bool alertOnOwnedPrComments,
        bool isOwnedCommentsColdStart,
        SemaphoreSlim concurrencyGate,
        PullRequestTaskOutcome[] outcomes,
        CancellationToken cancellationToken)
    {
        await concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var threads = await _prClient
                .GetPullRequestThreadsAsync(
                    organizationUrl,
                    pullRequest.ProjectName,
                    pullRequest.RepositoryId,
                    pullRequest.PullRequestId,
                    cancellationToken)
                .ConfigureAwait(false);

            var evaluation = _changeTracker.ProcessPullRequestThreads(
                pullRequest,
                threads,
                currentUserId,
                organizationUrl,
                isColdStart,
                alertOnOwnedPrComments,
                isOwnedCommentsColdStart);

            outcomes[index] = new PullRequestTaskOutcome(evaluation, Error: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to evaluate pull request {PullRequestId} in repository {RepositoryId}; continuing remaining pull requests.",
                pullRequest.PullRequestId,
                pullRequest.RepositoryId);
            outcomes[index] = new PullRequestTaskOutcome(Result: null, Error: ex);
        }
        finally
        {
            concurrencyGate.Release();
        }
    }

    private static void AddDeduplicatedPullRequests(
        IReadOnlyList<PullRequestInfo> source,
        List<PullRequestInfo> target,
        HashSet<PullRequestKey> seenKeys)
    {
        foreach (var pr in source)
        {
            if (pr is null || pr.PullRequestId <= 0 || string.IsNullOrWhiteSpace(pr.RepositoryId))
            {
                continue;
            }

            var key = new PullRequestKey(pr.RepositoryId.Trim(), pr.PullRequestId);
            if (seenKeys.Add(key))
            {
                target.Add(pr);
            }
        }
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

    private PullRequestPollResult CreateFailedResult(
        DateTimeOffset startedAt,
        int pullRequestsScanned,
        int threadsEvaluated,
        int threadsSkipped,
        int mentionsDiscovered,
        int failedPullRequests,
        Exception error)
    {
        return new PullRequestPollResult
        {
            Outcome = PullRequestPollOutcome.Failed,
            StartedAtUtc = startedAt,
            CompletedAtUtc = _timeProvider.GetUtcNow(),
            PullRequestsScanned = pullRequestsScanned,
            ThreadsEvaluated = threadsEvaluated,
            ThreadsSkipped = threadsSkipped,
            MentionsDiscovered = mentionsDiscovered,
            FailedPullRequests = failedPullRequests,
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
                "Updated pull request polling interval to {PollIntervalSeconds}s.",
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

    private void RaiseMentionsDetected(IReadOnlyList<PullRequestMention> mentions, DateTimeOffset detectedAtUtc)
    {
        var handler = MentionsDetected;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new PullRequestMentionsDetectedEventArgs(mentions, detectedAtUtc));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from PullRequestPollingService.MentionsDetected subscriber.");
        }
    }

    private void RaiseReviewerAlertsDetected(
        IReadOnlyList<PullRequestReviewerAlert> alerts,
        DateTimeOffset detectedAtUtc)
    {
        var handler = ReviewerAlertsDetected;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new PullRequestReviewerAlertsDetectedEventArgs(alerts, detectedAtUtc));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from PullRequestPollingService.ReviewerAlertsDetected subscriber.");
        }
    }

    private void RaiseOwnedPrCommentAlertsDetected(
        IReadOnlyList<OwnedPullRequestCommentAlert> alerts,
        DateTimeOffset detectedAtUtc)
    {
        var handler = OwnedPrCommentAlertsDetected;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new PullRequestOwnedCommentAlertsDetectedEventArgs(alerts, detectedAtUtc));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from PullRequestPollingService.OwnedPrCommentAlertsDetected subscriber.");
        }
    }

    private void RaisePollCompleted(PullRequestPollResult result)
    {
        var handler = PollCompleted;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, new PullRequestPollCompletedEventArgs(result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from PullRequestPollingService.PollCompleted subscriber.");
        }
    }

    private void LogCycleMetrics(PullRequestPollResult result)
    {
        var level = result.Outcome switch
        {
            PullRequestPollOutcome.SkippedUnconfigured => LogLevel.Debug,
            PullRequestPollOutcome.SkippedAlreadyRunning => LogLevel.Debug,
            PullRequestPollOutcome.Cancelled => LogLevel.Debug,
            PullRequestPollOutcome.PartialFailure => LogLevel.Warning,
            PullRequestPollOutcome.Failed => LogLevel.Warning,
            _ => LogLevel.Information
        };

        _logger.Log(
            level,
            "Pull request poll cycle completed: Outcome={Outcome}, DurationMs={DurationMs}, PullRequestsScanned={PullRequestsScanned}, ThreadsEvaluated={ThreadsEvaluated}, ThreadsSkipped={ThreadsSkipped}, MentionsDiscovered={MentionsDiscovered}, EmittedCount={EmittedCount}, EmittedReviewerAlertsCount={EmittedReviewerAlertsCount}, EmittedOwnedPrCommentAlertsCount={EmittedOwnedPrCommentAlertsCount}, FailedPullRequests={FailedPullRequests}.",
            result.Outcome,
            Math.Round(result.Duration.TotalMilliseconds, 2),
            result.PullRequestsScanned,
            result.ThreadsEvaluated,
            result.ThreadsSkipped,
            result.MentionsDiscovered,
            result.EmittedMentions.Count,
            result.EmittedReviewerAlerts.Count,
            result.EmittedOwnedPrCommentAlerts.Count,
            result.FailedPullRequests);
    }

    private readonly record struct PullRequestKey(string RepositoryId, int PullRequestId)
    {
        public bool Equals(PullRequestKey other) =>
            PullRequestId == other.PullRequestId &&
            string.Equals(RepositoryId, other.RepositoryId, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(RepositoryId),
                PullRequestId);
    }

    private readonly record struct ActivePullRequestListingResult(
        List<PullRequestInfo> PullRequests,
        bool HadProjectFailures,
        Exception? FirstProjectError);

    private readonly record struct PullRequestTaskOutcome(
        PullRequestThreadEvaluationResult? Result,
        Exception? Error);
}
