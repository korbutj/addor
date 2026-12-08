namespace Addor.Core.Themes;

/// <summary>
/// Applies resolved light/dark WPF resource dictionaries to the application and updates them live when the theme changes.
/// </summary>
public interface IWpfThemeApplicator : IDisposable
{
    void Initialize();

    void ApplyTheme(EffectiveTheme theme);
}
