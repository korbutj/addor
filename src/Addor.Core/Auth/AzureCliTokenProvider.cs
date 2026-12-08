using System.ComponentModel;
using System.IO;
using Addor.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Acquires Azure DevOps OAuth access tokens by invoking the Azure CLI in a hidden process.
/// </summary>
public sealed class AzureCliTokenProvider : IAzdoTokenProvider
{
    public const string AzureDevOpsResourceId = "499b84ac-1321-427f-aa17-267ca6975798";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] TokenCommandArguments =
    [
        "account",
        "get-access-token",
        "--resource",
        AzureDevOpsResourceId,
        "--output",
        "json"
    ];

    private readonly IProcessRunner _processRunner;
    private readonly IAzCliExecutableResolver _executableResolver;
    private readonly IConfigService? _configService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AzureCliTokenProvider> _logger;
    private readonly TimeSpan _commandTimeout;

    public AzureCliTokenProvider(
        IProcessRunner processRunner,
        IAzCliExecutableResolver executableResolver,
        TimeProvider? timeProvider = null,
        ILogger<AzureCliTokenProvider>? logger = null,
        TimeSpan? commandTimeout = null,
        IConfigService? configService = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _configService = configService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AzureCliTokenProvider>.Instance;

        var timeout = commandTimeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _commandTimeout = timeout;
    }

    public async Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var executablePath = _executableResolver.ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            _logger.LogWarning("Azure CLI executable could not be located on PATH or standard install directories.");
            throw new AzdoAuthException(
                AuthFailureKind.AzCliNotFound,
                "Azure CLI ('az') was not found on PATH or in standard Windows installation directories.");
        }

        var arguments = BuildTokenCommandArguments(_configService?.Current.AzureTenant);
        var request = new ProcessRunRequest(executablePath, arguments, _commandTimeout);

        ProcessRunResult result;
        try
        {
            result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException ex)
        {
            _logger.LogWarning(ex, "Azure CLI executable '{ExecutablePath}' was not found.", executablePath);
            throw new AzdoAuthException(
                AuthFailureKind.AzCliNotFound,
                $"Azure CLI executable '{executablePath}' was not found.",
                innerException: ex);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            _logger.LogWarning(ex, "Azure CLI executable '{ExecutablePath}' could not be found.", executablePath);
            throw new AzdoAuthException(
                AuthFailureKind.AzCliNotFound,
                $"Azure CLI executable '{executablePath}' could not be found.",
                innerException: ex);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "Azure CLI token acquisition timed out after {TimeoutSeconds}s.", _commandTimeout.TotalSeconds);
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                $"Azure CLI token acquisition timed out after {_commandTimeout.TotalSeconds:0.#}s.",
                innerException: ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to invoke Azure CLI executable '{ExecutablePath}'.", executablePath);
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                $"Failed to invoke Azure CLI executable '{executablePath}': {ex.Message}",
                innerException: ex);
        }

        if (result.ExitCode != 0)
        {
            var failureKind = AzureCliErrorClassifier.Classify(result.StandardError, result.StandardOutput);
            var combinedError = CombineErrorOutput(result.StandardError, result.StandardOutput);
            _logger.LogWarning(
                "Azure CLI exited with code {ExitCode} while acquiring token ({FailureKind}).",
                result.ExitCode,
                failureKind);

            throw new AzdoAuthException(
                failureKind,
                BuildFailureMessage(failureKind, result.ExitCode),
                exitCode: result.ExitCode,
                rawError: combinedError);
        }

        var token = AzureCliTokenParser.Parse(result.StandardOutput, _timeProvider.LocalTimeZone);
        _logger.LogDebug("Acquired Azure DevOps access token expiring at {ExpiresAtUtc:O}.", token.ExpiresAtUtc);
        return token;
    }

    internal static IReadOnlyList<string> BuildTokenCommandArguments(string? tenant)
    {
        if (string.IsNullOrWhiteSpace(tenant))
        {
            return TokenCommandArguments;
        }

        return
        [
            .. TokenCommandArguments,
            "--tenant",
            tenant.Trim()
        ];
    }

    private static string? CombineErrorOutput(string standardError, string standardOutput)
    {
        var parts = new[] { standardError, standardOutput }
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim())
            .ToArray();

        return parts.Length == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private static string BuildFailureMessage(AuthFailureKind failureKind, int exitCode)
    {
        return failureKind switch
        {
            AuthFailureKind.AzCliNotFound => "Azure CLI ('az') was not found.",
            AuthFailureKind.MfaOrSessionExpired => "Azure CLI session or MFA expired. Please run 'az login' to re-authenticate.",
            AuthFailureKind.NotLoggedIn => "Azure CLI is not logged in. Please run 'az login'.",
            _ => $"Azure CLI failed to acquire an access token (exit code {exitCode})."
        };
    }
}
