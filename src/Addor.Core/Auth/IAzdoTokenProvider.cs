namespace Addor.Core.Auth;

/// <summary>
/// Acquires Entra ID OAuth access tokens scoped for Azure DevOps.
/// </summary>
public interface IAzdoTokenProvider
{
    Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}
