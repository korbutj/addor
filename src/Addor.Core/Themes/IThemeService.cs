using Addor.Core.Configuration;

namespace Addor.Core.Themes;

/// <summary>
/// Resolves the effective application theme from configuration and system preferences
/// and emits change notifications when the effective theme changes.
/// </summary>
public interface IThemeService : IDisposable
{
    ThemeMode ConfiguredMode { get; }

    EffectiveTheme CurrentTheme { get; }

    event EventHandler<ThemeChangedEventArgs>? ThemeChanged;
}
