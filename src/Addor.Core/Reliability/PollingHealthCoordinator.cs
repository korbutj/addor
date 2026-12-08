using Addor.Core.Tray;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Reliability;

/// <summary>
/// Reports per-poller health transitions so the system tray can reflect offline or rate-limited state.
/// </summary>
public interface IPollingHealthReporter
{
    bool IsDegraded { get; }

    void ReportSuccess(string source);

    void ReportTransientFailure(string source, Exception? error, TimeSpan backoffDelay);

    void ResetSource(string source);
}

/// <summary>
/// Aggregates transient polling failures across pollers and reflects degraded status in the tray tooltip
/// without spamming alerts or overriding <see cref="TrayStatus.Paused"/> or <see cref="TrayStatus.AuthExpired"/>.
/// </summary>
public sealed class PollingHealthCoordinator : IPollingHealthReporter
{
    private readonly ITrayController _trayController;
    private readonly ILogger<PollingHealthCoordinator> _logger;
    private readonly Lock _syncRoot = new();
    private readonly Dictionary<string, string> _degradedSources = new(StringComparer.OrdinalIgnoreCase);

    public PollingHealthCoordinator(
        ITrayController trayController,
        ILogger<PollingHealthCoordinator>? logger = null)
    {
        _trayController = trayController ?? throw new ArgumentNullException(nameof(trayController));
        _logger = logger ?? NullLogger<PollingHealthCoordinator>.Instance;
    }

    public bool IsDegraded
    {
        get
        {
            lock (_syncRoot)
            {
                return _degradedSources.Count > 0;
            }
        }
    }

    public void ReportTransientFailure(string source, Exception? error, TimeSpan backoffDelay)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var detail = TransientFaultClassifier.FormatDegradedDetail(error, backoffDelay);
        lock (_syncRoot)
        {
            _degradedSources[source] = detail;

            var currentStatus = _trayController.CurrentStatus;
            if (currentStatus is TrayStatus.Healthy or TrayStatus.Polling or TrayStatus.Degraded)
            {
                _trayController.SetStatus(TrayStatus.Degraded, detail);
            }
            else
            {
                _logger.LogDebug(
                    "Preserving tray status {TrayStatus} while recording degraded polling health for {Source}.",
                    currentStatus,
                    source);
            }
        }
    }

    public void ReportSuccess(string source)
    {
        ClearSource(source);
    }

    public void ResetSource(string source)
    {
        ClearSource(source);
    }

    private void ClearSource(string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        lock (_syncRoot)
        {
            if (!_degradedSources.Remove(source))
            {
                return;
            }

            if (_trayController.CurrentStatus != TrayStatus.Degraded)
            {
                return;
            }

            if (_degradedSources.Count > 0)
            {
                var remainingDetail = _degradedSources.Values.First();
                _trayController.SetStatus(TrayStatus.Degraded, remainingDetail);
            }
            else
            {
                _trayController.SetStatus(TrayStatus.Healthy);
            }
        }
    }
}
