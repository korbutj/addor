using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace Addor.Reliability;

/// <summary>
/// Represents power mode transitions relevant to background polling lifecycle.
/// </summary>
public enum SystemPowerMode
{
    Suspend,
    Resume,
    StatusChange
}

/// <summary>
/// Event arguments for <see cref="ISystemPowerAndNetworkEvents.PowerModeChanged"/>.
/// </summary>
public sealed class SystemPowerModeEventArgs(SystemPowerMode mode) : EventArgs
{
    public SystemPowerMode Mode { get; } = mode;
}

/// <summary>
/// Event arguments for <see cref="ISystemPowerAndNetworkEvents.NetworkAvailabilityChanged"/>.
/// </summary>
public sealed class NetworkAvailabilityEventArgs(bool isAvailable) : EventArgs
{
    public bool IsAvailable { get; } = isAvailable;
}

/// <summary>
/// Abstracts Windows power suspend/resume and network availability change notifications.
/// </summary>
public interface ISystemPowerAndNetworkEvents : IDisposable
{
    event EventHandler<SystemPowerModeEventArgs>? PowerModeChanged;

    event EventHandler<NetworkAvailabilityEventArgs>? NetworkAvailabilityChanged;

    bool IsNetworkAvailable { get; }
}

/// <summary>
/// Bridges <see cref="SystemEvents.PowerModeChanged"/> and <see cref="NetworkChange.NetworkAvailabilityChanged"/>
/// into <see cref="ISystemPowerAndNetworkEvents"/> with thread-safe, idempotent disposal.
/// </summary>
public sealed class WindowsSystemPowerAndNetworkEvents : ISystemPowerAndNetworkEvents
{
    private readonly ILogger<WindowsSystemPowerAndNetworkEvents> _logger;
    private int _disposed;

    public WindowsSystemPowerAndNetworkEvents(ILogger<WindowsSystemPowerAndNetworkEvents>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsSystemPowerAndNetworkEvents>.Instance;

        try
        {
            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
        }
        catch (PlatformNotSupportedException ex)
        {
            _logger.LogDebug(ex, "SystemEvents.PowerModeChanged is not supported on this platform.");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "Unable to subscribe to SystemEvents.PowerModeChanged.");
        }

        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnSystemNetworkAvailabilityChanged;
        }
        catch (PlatformNotSupportedException ex)
        {
            _logger.LogDebug(ex, "NetworkChange.NetworkAvailabilityChanged is not supported on this platform.");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "Unable to subscribe to NetworkChange.NetworkAvailabilityChanged.");
        }
    }

    public event EventHandler<SystemPowerModeEventArgs>? PowerModeChanged;

    public event EventHandler<NetworkAvailabilityEventArgs>? NetworkAvailabilityChanged;

    public bool IsNetworkAvailable
    {
        get
        {
            try
            {
                return NetworkInterface.GetIsNetworkAvailable();
            }
            catch (PlatformNotSupportedException)
            {
                return true;
            }
            catch (NetworkInformationException)
            {
                return false;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnSystemNetworkAvailabilityChanged;
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var mappedMode = e.Mode switch
        {
            PowerModes.Suspend => SystemPowerMode.Suspend,
            PowerModes.Resume => SystemPowerMode.Resume,
            PowerModes.StatusChange => SystemPowerMode.StatusChange,
            _ => SystemPowerMode.StatusChange
        };

        try
        {
            PowerModeChanged?.Invoke(this, new SystemPowerModeEventArgs(mappedMode));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from PowerModeChanged subscriber.");
        }
    }

    private void OnSystemNetworkAvailabilityChanged(
        object? sender,
        System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            NetworkAvailabilityChanged?.Invoke(this, new NetworkAvailabilityEventArgs(e.IsAvailable));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from NetworkAvailabilityChanged subscriber.");
        }
    }
}
