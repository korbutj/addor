namespace Addor.Core.Settings;

/// <summary>
/// Represents an active Settings window instance for lifetime tracking and activation.
/// </summary>
public interface ISettingsWindowHandle
{
    void Show();

    void FocusAndActivate();

    void Close();

    event EventHandler? Closed;
}

/// <summary>
/// Coordinates displaying, focusing, and first-run opening of the Settings window.
/// </summary>
public interface ISettingsWindowService
{
    bool IsOpen { get; }

    void ShowOrActivate();

    bool OpenIfFirstRun();
}
