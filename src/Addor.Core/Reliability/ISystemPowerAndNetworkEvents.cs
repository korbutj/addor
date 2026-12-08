namespace Addor.Core.Reliability;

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
