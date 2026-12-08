using System.ComponentModel;
using System.Diagnostics;
using Addor.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Launches an interactive <c>az login</c> process using the resolved Azure CLI executable.
/// </summary>
public sealed class AzureCliLoginLauncher : IAzureCliLoginLauncher
{
    private const int ErrorFileNotFound = 2;

    private readonly IAzCliExecutableResolver _executableResolver;
    private readonly IConfigService? _configService;
    private readonly ILogger<AzureCliLoginLauncher> _logger;

    public AzureCliLoginLauncher(
        IAzCliExecutableResolver executableResolver,
        ILogger<AzureCliLoginLauncher>? logger = null,
        IConfigService? configService = null)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _configService = configService;
        _logger = logger ?? NullLogger<AzureCliLoginLauncher>.Instance;
    }

    public async Task<AzLoginLaunchResult> LaunchInteractiveLoginAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var azPath = _executableResolver.ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(azPath))
        {
            const string missingMessage = "Azure CLI ('az') was not found on PATH or standard install locations.";
            _logger.LogWarning("{Message}", missingMessage);
            return new AzLoginLaunchResult(
                Succeeded: false,
                FailureKind: AuthFailureKind.AzCliNotFound,
                ErrorMessage: missingMessage);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = azPath,
            Arguments = BuildLoginArguments(_configService?.Current.AzureTenant),
            UseShellExecute = true
        };

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorFileNotFound)
        {
            const string notFoundMessage = "Azure CLI ('az') executable could not be started because the file was not found.";
            _logger.LogWarning(ex, "{Message} ({AzPath})", notFoundMessage, azPath);
            return new AzLoginLaunchResult(
                Succeeded: false,
                FailureKind: AuthFailureKind.AzCliNotFound,
                ErrorMessage: notFoundMessage);
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "Failed to launch interactive Azure CLI login using {AzPath}.", azPath);
            return new AzLoginLaunchResult(
                Succeeded: false,
                FailureKind: AuthFailureKind.NotLoggedIn,
                ErrorMessage: ex.Message);
        }

        if (process is null)
        {
            const string startFailedMessage = "Failed to start interactive Azure CLI login process.";
            _logger.LogWarning("{Message}", startFailedMessage);
            return new AzLoginLaunchResult(
                Succeeded: false,
                FailureKind: AuthFailureKind.NotLoggedIn,
                ErrorMessage: startFailedMessage);
        }

        using (process)
        {
            _logger.LogInformation("Launched interactive Azure CLI login process using {AzPath}.", azPath);

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryTerminateProcess(process);
                _logger.LogInformation("Interactive Azure CLI login was cancelled.");
                throw;
            }

            if (process.ExitCode == 0)
            {
                _logger.LogInformation("Interactive Azure CLI login completed successfully.");
                return new AzLoginLaunchResult(Succeeded: true, ExitCode: 0);
            }

            var failureMessage = $"Azure CLI login exited with code {process.ExitCode}.";
            _logger.LogWarning("{Message}", failureMessage);
            return new AzLoginLaunchResult(
                Succeeded: false,
                ExitCode: process.ExitCode,
                FailureKind: AuthFailureKind.NotLoggedIn,
                ErrorMessage: failureMessage);
        }
    }

    internal static string BuildLoginArguments(string? tenant)
    {
        if (string.IsNullOrWhiteSpace(tenant))
        {
            return "login";
        }

        var trimmed = tenant.Trim().Replace("\"", string.Empty, StringComparison.Ordinal);
        return $"login --tenant \"{trimmed}\" --allow-no-subscriptions";
    }

    private static void TryTerminateProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup on cancellation.
        }
    }
}
