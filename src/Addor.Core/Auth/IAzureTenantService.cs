namespace Addor.Core.Auth;

/// <summary>
/// Represents an Azure Entra ID directory/tenant entry returned by <c>az account tenant list</c>.
/// </summary>
public sealed record AzureTenantOption(
    string TenantId,
    string DisplayName,
    string? DefaultDomain = null)
{
    public string DisplayLabel => !string.IsNullOrWhiteSpace(DefaultDomain)
        ? $"{DisplayName} ({DefaultDomain} - {TenantId})"
        : $"{DisplayName} ({TenantId})";
}

/// <summary>
/// Result of querying available directories/tenants from the Azure CLI.
/// </summary>
public sealed record AzureTenantLookupResult(
    bool Succeeded,
    IReadOnlyList<AzureTenantOption> Tenants,
    string? ErrorMessage = null);

/// <summary>
/// Queries available Azure CLI directories/tenants for selection in Settings.
/// </summary>
public interface IAzureTenantService
{
    Task<AzureTenantLookupResult> ListTenantsAsync(CancellationToken cancellationToken = default);
}
