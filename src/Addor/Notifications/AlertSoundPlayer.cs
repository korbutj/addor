using System.IO;
using Addor.Configuration;
using Microsoft.Extensions.Logging;

namespace Addor.Notifications;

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

/// <summary>
/// Plays either a configured custom <c>.wav</c> sound or the Windows system exclamation sound,
/// respecting <see cref="AppConfig.SoundEnabled"/>, <see cref="NotificationMode.Silent"/>, and burst throttling.
/// </summary>
public sealed class AlertSoundPlayer : IAlertSoundPlayer, IDisposable
{
    public static readonly TimeSpan DefaultThrottleWindow = TimeSpan.FromSeconds(2);

    private readonly IConfigService _configService;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _throttleWindow;
    private readonly Action<string?>? _playAction;
    private readonly ILogger<AlertSoundPlayer>? _logger;

    private readonly object _throttleSyncRoot = new();
    private readonly object _playerSyncRoot = new();
    private DateTimeOffset? _lastPlayedUtc;
    private System.Media.SoundPlayer? _soundPlayer;
    private int _disposed;

    public AlertSoundPlayer(
        IConfigService configService,
        TimeProvider? timeProvider = null,
        TimeSpan? throttleWindow = null,
        Action<string?>? playAction = null,
        ILogger<AlertSoundPlayer>? logger = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _throttleWindow = throttleWindow ?? DefaultThrottleWindow;
        ArgumentOutOfRangeException.ThrowIfLessThan(_throttleWindow, TimeSpan.Zero, nameof(throttleWindow));

        _playAction = playAction;
        _logger = logger;
    }

    public bool TryPlayAlertSound()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return false;
        }

        var config = _configService.Current;
        if (!config.SoundEnabled || config.NotificationMode == NotificationMode.Silent)
        {
            return false;
        }

        lock (_throttleSyncRoot)
        {
            var nowUtc = _timeProvider.GetUtcNow();
            if (_lastPlayedUtc is { } lastPlayed)
            {
                var elapsed = nowUtc - lastPlayed;
                if (elapsed >= TimeSpan.Zero && elapsed < _throttleWindow)
                {
                    return false;
                }
            }

            _lastPlayedUtc = nowUtc;
        }

        var resolvedPath = ResolveExistingSoundPath(config.CustomSoundPath);

        try
        {
            (_playAction ?? PlayDefaultSound)(resolvedPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to play notification alert sound.");
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        lock (_playerSyncRoot)
        {
            _soundPlayer?.Dispose();
            _soundPlayer = null;
        }
    }

    private void PlayDefaultSound(string? soundPath)
    {
        if (!string.IsNullOrWhiteSpace(soundPath))
        {
            try
            {
                lock (_playerSyncRoot)
                {
                    if (_soundPlayer is null || !string.Equals(_soundPlayer.SoundLocation, soundPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _soundPlayer?.Dispose();
                        _soundPlayer = new System.Media.SoundPlayer(soundPath);
                    }

                    _soundPlayer.Play();
                }

                return;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "Failed to play custom alert sound '{SoundPath}'. Falling back to system exclamation sound.",
                    soundPath);

                lock (_playerSyncRoot)
                {
                    _soundPlayer?.Dispose();
                    _soundPlayer = null;
                }
            }
        }

        System.Media.SystemSounds.Exclamation.Play();
    }

    private static string? ResolveExistingSoundPath(string? customSoundPath)
    {
        if (string.IsNullOrWhiteSpace(customSoundPath))
        {
            return null;
        }

        var trimmed = customSoundPath.Trim();
        return File.Exists(trimmed) ? trimmed : null;
    }
}
