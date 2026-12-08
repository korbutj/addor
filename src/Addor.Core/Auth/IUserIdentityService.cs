namespace Addor.Core.Auth;

/// <summary>
/// Resolves and caches the signed-in Azure DevOps user identity per organization.
/// </summary>
public interface IUserIdentityService
{
    Task<AzdoUserIdentity> GetCurrentUserAsync(
        string organizationUrl,
        CancellationToken cancellationToken = default);

    void Invalidate(string? organizationUrl = null);
}
