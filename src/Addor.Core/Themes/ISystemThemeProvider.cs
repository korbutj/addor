namespace Addor.Core.Themes;

/// <summary>
/// Provides the current operating system application theme preference and change notifications.
/// </summary>
public interface ISystemThemeProvider
{
    EffectiveTheme GetSystemTheme();

    event EventHandler? SystemThemeChanged;
}
