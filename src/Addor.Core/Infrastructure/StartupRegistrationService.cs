using System.IO;
using System.Security;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Infrastructure;

/// <summary>
/// Manages the HKCU Run registry entry for starting Addor automatically with Windows.
/// </summary>
public sealed class StartupRegistrationService : IStartupRegistrationService
{
    public const string DefaultValueName = "Addor";

    private readonly IRegistryRunKeyStore _registryStore;
    private readonly ILogger<StartupRegistrationService> _logger;
    private readonly Func<string?> _processPathProvider;
    private readonly string _valueName;

    public StartupRegistrationService(
        IRegistryRunKeyStore registryStore,
        ILogger<StartupRegistrationService> logger,
        Func<string?>? processPathProvider = null,
        string valueName = DefaultValueName)
    {
        _registryStore = registryStore ?? throw new ArgumentNullException(nameof(registryStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);

        _processPathProvider = processPathProvider ?? (() => Environment.ProcessPath);
        _valueName = valueName;
    }

    /// <inheritdoc />
    public string? LastError { get; private set; }

    /// <inheritdoc />
    public bool IsEnabled()
    {
        try
        {
            var value = _registryStore.GetValue(_valueName);
            LastError = null;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (IsHandledRegistryException(ex))
        {
            LastError = ex.Message;
            _logger.LogWarning(ex, "Failed to read Windows startup registration for value '{ValueName}'.", _valueName);
            return false;
        }
    }

    /// <inheritdoc />
    public bool SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var processPath = _processPathProvider();
                if (string.IsNullOrWhiteSpace(processPath))
                {
                    const string message = "Current process path is unavailable for Windows startup registration.";
                    LastError = message;
                    _logger.LogWarning(message);
                    return false;
                }

                var expected = FormatCommandLine(processPath);
                var current = _registryStore.GetValue(_valueName);
                if (string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
                {
                    LastError = null;
                    return true;
                }

                _registryStore.SetValue(_valueName, expected);
                LastError = null;
                _logger.LogInformation(
                    "Enabled Windows startup registration for value '{ValueName}' with command '{Command}'.",
                    _valueName,
                    expected);
                return true;
            }

            var existing = _registryStore.GetValue(_valueName);
            if (existing is null)
            {
                LastError = null;
                return true;
            }

            _registryStore.DeleteValue(_valueName);
            LastError = null;
            _logger.LogInformation("Disabled Windows startup registration for value '{ValueName}'.", _valueName);
            return true;
        }
        catch (Exception ex) when (IsHandledRegistryException(ex))
        {
            LastError = ex.Message;
            _logger.LogWarning(
                ex,
                "Failed to {Action} Windows startup registration for value '{ValueName}'.",
                enabled ? "enable" : "disable",
                _valueName);
            return false;
        }
    }

    /// <inheritdoc />
    public bool Reconcile(bool startWithWindows) => SetEnabled(startWithWindows);

    internal static string FormatCommandLine(string processPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processPath);

        var trimmed = processPath.Trim();
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            trimmed = trimmed[1..^1].Trim();
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(trimmed);
        return $"\"{trimmed}\"";
    }

    private static bool IsHandledRegistryException(Exception ex) =>
        ex is UnauthorizedAccessException
            or SecurityException
            or IOException
            or ObjectDisposedException;
}
