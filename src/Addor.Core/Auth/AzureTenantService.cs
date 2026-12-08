using System.ComponentModel;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Queries available directories/tenants from the Azure CLI via <c>az account tenant list --output json</c>.
/// </summary>
public sealed class AzureTenantService : IAzureTenantService
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] ListCommandArguments =
    [
        "account",
        "tenant",
        "list",
        "--output",
        "json"
    ];

    private readonly IProcessRunner _processRunner;
    private readonly IAzCliExecutableResolver _executableResolver;
    private readonly ILogger<AzureTenantService> _logger;
    private readonly TimeSpan _commandTimeout;

    public AzureTenantService(
        IProcessRunner processRunner,
        IAzCliExecutableResolver executableResolver,
        ILogger<AzureTenantService>? logger = null,
        TimeSpan? commandTimeout = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _logger = logger ?? NullLogger<AzureTenantService>.Instance;

        var timeout = commandTimeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _commandTimeout = timeout;
    }

    public async Task<AzureTenantLookupResult> ListTenantsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var executablePath = _executableResolver.ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: "Azure CLI ('az') was not found on PATH or standard install directories.");
        }

        var request = new ProcessRunRequest(executablePath, ListCommandArguments, _commandTimeout);

        ProcessRunResult result;
        try
        {
            result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: $"Azure CLI executable '{executablePath}' was not found.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: $"Azure CLI executable '{executablePath}' could not be found.");
        }
        catch (TimeoutException)
        {
            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: $"Loading Azure CLI directories timed out after {_commandTimeout.TotalSeconds:0.#}s.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: $"Failed to invoke Azure CLI: {ex.Message}");
        }

        if (result.ExitCode != 0)
        {
            var failureKind = AzureCliErrorClassifier.Classify(result.StandardError, result.StandardOutput);
            var message = failureKind switch
            {
                AuthFailureKind.NotLoggedIn => "Azure CLI is not logged in. Run 'az login' first.",
                AuthFailureKind.MfaOrSessionExpired => "Azure CLI session or MFA expired. Run 'az login' first.",
                _ => $"Azure CLI failed to list directories (exit code {result.ExitCode})."
            };

            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: message);
        }

        try
        {
            var tenants = ParseTenants(result.StandardOutput);
            return new AzureTenantLookupResult(
                Succeeded: true,
                Tenants: tenants);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse 'az account tenant list' JSON output.");
            return new AzureTenantLookupResult(
                Succeeded: false,
                Tenants: [],
                ErrorMessage: "Could not parse Azure CLI directory list.");
        }
    }

    internal static IReadOnlyList<AzureTenantOption> ParseTenants(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var options = new List<AzureTenantOption>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in doc.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var tenantId = GetStringProperty(element, "tenantId") ?? GetStringProperty(element, "id");
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                continue;
            }

            var trimmedId = tenantId.Trim();
            if (!seenIds.Add(trimmedId))
            {
                continue;
            }

            var defaultDomain = GetStringProperty(element, "defaultDomain")?.Trim();
            var displayName = GetStringProperty(element, "displayName")?.Trim();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = !string.IsNullOrWhiteSpace(defaultDomain) ? defaultDomain : trimmedId;
            }

            options.Add(new AzureTenantOption(trimmedId, displayName, defaultDomain));
        }

        options.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return options;
    }

    private static string? GetStringProperty(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }
}
