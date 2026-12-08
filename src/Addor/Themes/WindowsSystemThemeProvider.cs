using Addor.Core.Themes;
using System.IO;
using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace Addor.Themes;

/// <summary>
/// Reads the Windows per-user <c>AppsUseLightTheme</c> registry setting and listens for
/// <see cref="SystemEvents.UserPreferenceChanged"/> notifications.
/// </summary>
public sealed class WindowsSystemThemeProvider : ISystemThemeProvider, IDisposable
{
    internal const string PersonalizeSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    internal const string AppsUseLightThemeValueName = "AppsUseLightTheme";

    private readonly ILogger<WindowsSystemThemeProvider> _logger;
    private int _disposed;

    public WindowsSystemThemeProvider(ILogger<WindowsSystemThemeProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsSystemThemeProvider>.Instance;

        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch (PlatformNotSupportedException ex)
        {
            _logger.LogDebug(ex, "SystemEvents.UserPreferenceChanged is not supported on this platform.");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "Unable to subscribe to SystemEvents.UserPreferenceChanged.");
        }
    }

    public event EventHandler? SystemThemeChanged;

    public EffectiveTheme GetSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKeyPath, writable: false);
            var value = key?.GetValue(AppsUseLightThemeValueName);
            return ParseAppsUseLightThemeValue(value);
        }
        catch (Exception ex) when (IsHandledRegistryException(ex))
        {
            _logger.LogDebug(ex, "Failed to read Windows theme preference from registry; defaulting to Light.");
            return EffectiveTheme.Light;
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
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal static EffectiveTheme ParseAppsUseLightThemeValue(object? value) => value switch
    {
        int intValue => intValue == 0 ? EffectiveTheme.Dark : EffectiveTheme.Light,
        _ => EffectiveTheme.Light
    };

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color))
        {
            return;
        }

        try
        {
            SystemThemeChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception from SystemThemeChanged subscriber.");
        }
    }

    private static bool IsHandledRegistryException(Exception ex) =>
        ex is UnauthorizedAccessException
            or SecurityException
            or IOException
            or ObjectDisposedException
            or PlatformNotSupportedException;
}
