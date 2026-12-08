using Addor.Core.Configuration;

namespace Addor.Core.Themes;

/// <summary>
/// Event arguments raised when the resolved <see cref="EffectiveTheme"/> changes.
/// </summary>
public sealed class ThemeChangedEventArgs : EventArgs
{
    public ThemeChangedEventArgs(
        EffectiveTheme previousTheme,
        EffectiveTheme currentTheme,
        ThemeMode configuredMode)
    {
        PreviousTheme = previousTheme;
        CurrentTheme = currentTheme;
        ConfiguredMode = configuredMode;
    }

    public EffectiveTheme PreviousTheme { get; }

    public EffectiveTheme CurrentTheme { get; }

    public ThemeMode ConfiguredMode { get; }
}
