namespace Addor.Core.Infrastructure;

/// <summary>
/// Abstraction over the Windows per-user Run registry key for testable startup registration.
/// </summary>
public interface IRegistryRunKeyStore
{
    /// <summary>
    /// Reads the string value for <paramref name="valueName"/> from the HKCU Run key, or <c>null</c> if absent.
    /// </summary>
    string? GetValue(string valueName);

    /// <summary>
    /// Writes or updates the string value for <paramref name="valueName"/> in the HKCU Run key.
    /// </summary>
    void SetValue(string valueName, string value);

    /// <summary>
    /// Removes the value for <paramref name="valueName"/> from the HKCU Run key if it exists.
    /// </summary>
    void DeleteValue(string valueName);
}
