namespace Addor.Core.Auth;

/// <summary>
/// Represents the signed-in Azure DevOps user identity resolved for a specific organization.
/// </summary>
public sealed record AzdoUserIdentity(
    Guid Id,
    string ProviderDisplayName,
    string? UniqueName,
    string OrganizationUrl,
    DateTimeOffset ResolvedAtUtc,
    string? Descriptor = null);
