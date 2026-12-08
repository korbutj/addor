using Microsoft.Win32;

namespace Addor.Infrastructure;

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

/// <summary>
/// Windows Registry implementation of <see cref="IRegistryRunKeyStore"/> targeting
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
/// </summary>
public sealed class WindowsRegistryRunKeyStore : IRegistryRunKeyStore
{
    public const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <inheritdoc />
    public string? GetValue(string valueName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);

        using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    /// <inheritdoc />
    public void SetValue(string valueName, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);
        ArgumentNullException.ThrowIfNull(value);

        using var key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true);
        key.SetValue(valueName, value, RegistryValueKind.String);
    }

    /// <inheritdoc />
    public void DeleteValue(string valueName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);

        using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}
