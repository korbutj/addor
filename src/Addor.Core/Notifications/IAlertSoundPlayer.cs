namespace Addor.Core.Notifications;

/// <summary>
/// Plays optional alert audio for incoming mention notifications with burst throttling.
/// </summary>
public interface IAlertSoundPlayer
{
    /// <summary>
    /// Attempts to play the configured alert sound if enabled and outside the throttle cooldown window.
    /// </summary>
    /// <returns><see langword="true"/> if an alert sound was played; otherwise <see langword="false"/>.</returns>
    bool TryPlayAlertSound();
}
