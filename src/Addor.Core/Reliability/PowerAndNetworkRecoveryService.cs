using Addor.Core.PullRequests;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Reliability;

/// <summary>
/// Coordinates polling suspension on Windows sleep/network loss and schedules coalesced,
/// single-shot catch-up recovery after a brief settle delay upon resume or network restoration.
/// </summary>
public sealed class PowerAndNetworkRecoveryService : IHostedService, IDisposable
{
    public static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromSeconds(7);

    private const string WorkItemHealthSourceName = "WorkItemMentions";
    private const string PullRequestHealthSourceName = "PullRequests";

    private readonly ISystemPowerAndNetworkEvents _systemEvents;
    private readonly IWorkItemMentionPoller _workItemPoller;
    private readonly IPullRequestPollingService _pullRequestPoller;
    private readonly IPollingHealthReporter? _healthReporter;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _settleDelay;
    private readonly ILogger<PowerAndNetworkRecoveryService> _logger;
    private readonly Lock _syncRoot = new();

    private ITimer? _settleTimer;
    private long _settleGeneration;
    private bool _isStarted;
    private bool _isSuspendedByPower;
    private bool _isNetworkDown;
    private bool _disposed;

    public PowerAndNetworkRecoveryService(
        ISystemPowerAndNetworkEvents systemEvents,
        IWorkItemMentionPoller workItemPoller,
        IPullRequestPollingService pullRequestPoller,
        IPollingHealthReporter? healthReporter = null,
        TimeProvider? timeProvider = null,
        TimeSpan? settleDelay = null,
        ILogger<PowerAndNetworkRecoveryService>? logger = null)
    {
        _systemEvents = systemEvents ?? throw new ArgumentNullException(nameof(systemEvents));
        _workItemPoller = workItemPoller ?? throw new ArgumentNullException(nameof(workItemPoller));
        _pullRequestPoller = pullRequestPoller ?? throw new ArgumentNullException(nameof(pullRequestPoller));
        _healthReporter = healthReporter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<PowerAndNetworkRecoveryService>.Instance;

        var resolvedSettleDelay = settleDelay ?? DefaultSettleDelay;
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedSettleDelay, TimeSpan.Zero);
        _settleDelay = resolvedSettleDelay;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isStarted)
            {
                return Task.CompletedTask;
            }

            _isStarted = true;
            _isSuspendedByPower = false;
            _isNetworkDown = false;
            _systemEvents.PowerModeChanged += OnPowerModeChanged;
            _systemEvents.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_syncRoot)
        {
            if (!_isStarted)
            {
                return Task.CompletedTask;
            }

            _isStarted = false;
            _isSuspendedByPower = false;
            _isNetworkDown = false;
            _systemEvents.PowerModeChanged -= OnPowerModeChanged;
            _systemEvents.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            CancelSettleTimerLocked();
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_isStarted)
            {
                _isStarted = false;
                _systemEvents.PowerModeChanged -= OnPowerModeChanged;
                _systemEvents.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            }

            _isSuspendedByPower = false;
            _isNetworkDown = false;
            CancelSettleTimerLocked();
        }

        _systemEvents.Dispose();
    }

    private void OnPowerModeChanged(object? sender, SystemPowerModeEventArgs e)
    {
        switch (e.Mode)
        {
            case SystemPowerMode.Suspend:
                HandleSuspend();
                break;
            case SystemPowerMode.Resume:
                HandleResume();
                break;
            case SystemPowerMode.StatusChange:
                break;
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
        {
            HandleNetworkUnavailable();
        }
        else
        {
            HandleNetworkRestored();
        }
    }

    private void HandleSuspend()
    {
        lock (_syncRoot)
        {
            if (_disposed || !_isStarted)
            {
                return;
            }

            _isSuspendedByPower = true;
            CancelSettleTimerLocked();
        }

        _workItemPoller.SuspendPolling();
        _pullRequestPoller.SuspendPolling();
        _logger.LogInformation("System suspending; paused polling and cancelled in-flight requests.");
    }

    private void HandleResume()
    {
        lock (_syncRoot)
        {
            if (_disposed || !_isStarted)
            {
                return;
            }

            _isSuspendedByPower = false;
            if (_isNetworkDown)
            {
                _logger.LogDebug("System resumed while network is still unavailable; deferring polling recovery.");
                return;
            }

            ScheduleSettleRecoveryLocked();
        }

        _logger.LogInformation(
            "System resumed; scheduling polling recovery after {SettleDelaySeconds}s settle delay.",
            _settleDelay.TotalSeconds);
    }

    private void HandleNetworkUnavailable()
    {
        lock (_syncRoot)
        {
            if (_disposed || !_isStarted)
            {
                return;
            }

            _isNetworkDown = true;
            CancelSettleTimerLocked();
        }

        _workItemPoller.SuspendPolling();
        _pullRequestPoller.SuspendPolling();
        _logger.LogInformation("Network became unavailable; paused polling and cancelled in-flight requests.");
    }

    private void HandleNetworkRestored()
    {
        lock (_syncRoot)
        {
            if (_disposed || !_isStarted)
            {
                return;
            }

            _isNetworkDown = false;
            if (_isSuspendedByPower)
            {
                _logger.LogDebug("Network availability reported while system is suspended; deferring polling recovery.");
                return;
            }

            ScheduleSettleRecoveryLocked();
        }

        _logger.LogInformation(
            "Network availability restored; scheduling polling recovery after {SettleDelaySeconds}s settle delay.",
            _settleDelay.TotalSeconds);
    }

    private void ScheduleSettleRecoveryLocked()
    {
        CancelSettleTimerLocked();

        var generation = ++_settleGeneration;
        var timer = _timeProvider.CreateTimer(
            state => OnSettleTimerFired((long)state!),
            generation,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _settleTimer = timer;
        timer.Change(_settleDelay, Timeout.InfiniteTimeSpan);
    }

    private void CancelSettleTimerLocked()
    {
        _settleGeneration++;
        var timer = _settleTimer;
        _settleTimer = null;
        timer?.Dispose();
    }

    private void OnSettleTimerFired(long generation)
    {
        ITimer? timerToDispose;
        lock (_syncRoot)
        {
            if (_disposed || !_isStarted || generation != _settleGeneration)
            {
                return;
            }

            timerToDispose = _settleTimer;
            _settleTimer = null;

            if (_isSuspendedByPower || _isNetworkDown)
            {
                timerToDispose?.Dispose();
                return;
            }
        }

        timerToDispose?.Dispose();

        _healthReporter?.ResetSource(WorkItemHealthSourceName);
        _healthReporter?.ResetSource(PullRequestHealthSourceName);
        _workItemPoller.ResumePolling(triggerImmediateCatchUp: true);
        _pullRequestPoller.ResumePolling(triggerImmediateCatchUp: true);

        _logger.LogInformation("Settle delay elapsed; backoff reset and single catch-up poll triggered.");
    }
}
