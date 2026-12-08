namespace Addor.Core.Auth;

/// <summary>
/// Provides cached Azure DevOps OAuth access tokens with explicit invalidation and refresh support.
/// </summary>
public interface ICachingAzdoTokenProvider : IAzdoTokenProvider
{
    void Invalidate(string? staleAccessToken = null);

    Task<AccessTokenResult> RefreshAccessTokenAsync(
        string? staleAccessToken = null,
        CancellationToken cancellationToken = default);
}
