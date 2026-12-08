using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Attaches Azure DevOps bearer tokens to outgoing HTTP requests, handles single-retry 401 recovery,
/// and publishes authentication state transitions.
/// </summary>
public sealed class AzdoAuthDelegatingHandler : DelegatingHandler
{
    private readonly ICachingAzdoTokenProvider _tokenProvider;
    private readonly IAuthStateTracker _authStateTracker;
    private readonly ILogger<AzdoAuthDelegatingHandler> _logger;

    public AzdoAuthDelegatingHandler(
        ICachingAzdoTokenProvider tokenProvider,
        IAuthStateTracker? authStateTracker = null,
        TimeProvider? timeProvider = null,
        ILogger<AzdoAuthDelegatingHandler>? logger = null)
    {
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _authStateTracker = authStateTracker ?? new AuthStateTracker(timeProvider);
        _logger = logger ?? NullLogger<AzdoAuthDelegatingHandler>.Instance;
    }

    public AuthState CurrentAuthState => _authStateTracker.CurrentState;

    public event EventHandler<AuthStateChangedEventArgs>? AuthStateChanged
    {
        add => _authStateTracker.AuthStateChanged += value;
        remove => _authStateTracker.AuthStateChanged -= value;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        AccessTokenResult token;
        try
        {
            token = await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (AzdoAuthException ex)
        {
            ReportAuthException(ex);
            throw;
        }

        SetAuthorizationHeader(request, token);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            _authStateTracker.TransitionTo(AuthState.Authenticated);
            return response;
        }

        _logger.LogWarning(
            "Azure DevOps request to {RequestUri} returned 401 Unauthorized; refreshing token and retrying once.",
            request.RequestUri);

        AccessTokenResult refreshedToken;
        try
        {
            refreshedToken = await _tokenProvider
                .RefreshAccessTokenAsync(staleAccessToken: token.AccessToken, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AzdoAuthException ex)
        {
            response.Dispose();
            ReportAuthException(ex);
            throw;
        }
        catch
        {
            response.Dispose();
            throw;
        }

        response.Dispose();
        SetAuthorizationHeader(request, refreshedToken);

        var retryResponse = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (retryResponse.StatusCode == HttpStatusCode.Unauthorized)
        {
            _tokenProvider.Invalidate(refreshedToken.AccessToken);
            const string message = "Azure DevOps rejected the refreshed access token (401 Unauthorized). Please re-authenticate via 'az login'.";
            _logger.LogWarning("{Message}", message);
            _authStateTracker.TransitionTo(
                AuthState.AuthRequired,
                AuthFailureKind.MfaOrSessionExpired,
                message);
            return retryResponse;
        }

        _authStateTracker.TransitionTo(AuthState.Authenticated);
        return retryResponse;
    }

    private void ReportAuthException(AzdoAuthException ex)
    {
        var targetState = MapFailureKindToAuthState(ex.FailureKind);
        _authStateTracker.TransitionTo(targetState, ex.FailureKind, ex.Message);
    }

    private static AuthState MapFailureKindToAuthState(AuthFailureKind failureKind)
    {
        return failureKind switch
        {
            AuthFailureKind.NotLoggedIn => AuthState.AuthRequired,
            AuthFailureKind.MfaOrSessionExpired => AuthState.AuthRequired,
            AuthFailureKind.AzCliNotFound => AuthState.Unavailable,
            AuthFailureKind.TransientError => AuthState.Unavailable,
            _ => AuthState.Unavailable
        };
    }

    private static void SetAuthorizationHeader(HttpRequestMessage request, AccessTokenResult token)
    {
        var scheme = string.IsNullOrWhiteSpace(token.TokenType) ? "Bearer" : token.TokenType;
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, token.AccessToken);
    }
}
