namespace Addor.Core.Infrastructure;

/// <summary>
/// Manages registering Addor to start automatically with Windows via the current user's Run registry key.
/// </summary>
public interface IStartupRegistrationService
{
    /// <summary>
    /// Gets the error message from the most recent failed operation, or <c>null</c> if the last operation succeeded.
    /// </summary>
    string? LastError { get; }

    /// <summary>
    /// Determines whether Addor is currently registered in the HKCU Run key.
    /// </summary>
    bool IsEnabled();

    /// <summary>
    /// Enables or disables automatic startup with Windows in the HKCU Run key.
    /// </summary>
    bool SetEnabled(bool enabled);

    /// <summary>
    /// Reconciles the HKCU Run key registration state with <paramref name="startWithWindows"/>.
    /// </summary>
    bool Reconcile(bool startWithWindows);
}
