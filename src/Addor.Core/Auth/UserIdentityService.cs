using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Resolves and caches the signed-in Azure DevOps user identity per organization
/// via <c>_apis/connectionData</c>, resetting cached entries when authentication state changes.
/// </summary>
public sealed class UserIdentityService : IUserIdentityService, IDisposable
{
    private const string ConnectionDataApiVersion = "7.1-preview.1";

    private readonly HttpClient _httpClient;
    private readonly IAuthStateTracker _authStateTracker;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<UserIdentityService> _logger;

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, AzdoUserIdentity> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _orgGates = new(StringComparer.OrdinalIgnoreCase);

    private long _invalidationGeneration;
    private int _disposed;

    public UserIdentityService(
        HttpClient httpClient,
        IAuthStateTracker authStateTracker,
        TimeProvider? timeProvider = null,
        ILogger<UserIdentityService>? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authStateTracker = authStateTracker ?? throw new ArgumentNullException(nameof(authStateTracker));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<UserIdentityService>.Instance;

        _authStateTracker.AuthStateChanged += OnAuthStateChanged;
    }

    public async Task<AzdoUserIdentity> GetCurrentUserAsync(
        string organizationUrl,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedOrgUrl = NormalizeOrganizationUrl(organizationUrl);

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(normalizedOrgUrl, out var cached))
            {
                return cached;
            }
        }

        var gate = _orgGates.GetOrAdd(normalizedOrgUrl, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generationBefore;
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(normalizedOrgUrl, out var cached))
                {
                    return cached;
                }

                generationBefore = _invalidationGeneration;
            }

            var resolved = await FetchUserIdentityAsync(normalizedOrgUrl, cancellationToken).ConfigureAwait(false);

            lock (_cacheLock)
            {
                if (_invalidationGeneration == generationBefore)
                {
                    _cache[normalizedOrgUrl] = resolved;
                    _logger.LogDebug(
                        "Cached Azure DevOps user identity {UserId} ({DisplayName}) for {OrganizationUrl}.",
                        resolved.Id,
                        resolved.ProviderDisplayName,
                        normalizedOrgUrl);
                }
                else
                {
                    _logger.LogDebug(
                        "Skipped caching Azure DevOps user identity for {OrganizationUrl} due to concurrent invalidation.",
                        normalizedOrgUrl);
                }
            }

            return resolved;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Invalidate(string? organizationUrl = null)
    {
        if (string.IsNullOrWhiteSpace(organizationUrl))
        {
            lock (_cacheLock)
            {
                _cache.Clear();
                _invalidationGeneration++;
            }

            _logger.LogDebug("Invalidated all cached Azure DevOps user identities.");
            return;
        }

        var normalizedOrgUrl = NormalizeOrganizationUrl(organizationUrl);
        lock (_cacheLock)
        {
            _cache.Remove(normalizedOrgUrl);
            _invalidationGeneration++;
        }

        _logger.LogDebug("Invalidated cached Azure DevOps user identity for {OrganizationUrl}.", normalizedOrgUrl);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _authStateTracker.AuthStateChanged -= OnAuthStateChanged;

        foreach (var gate in _orgGates.Values)
        {
            gate.Dispose();
        }

        _orgGates.Clear();
    }

    internal static string NormalizeOrganizationUrl(string organizationUrl)
    {
        if (string.IsNullOrWhiteSpace(organizationUrl))
        {
            throw new ArgumentException("Organization URL must not be null or whitespace.", nameof(organizationUrl));
        }

        var trimmed = organizationUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Organization URL must not be empty.", nameof(organizationUrl));
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal) && !trimmed.Contains('/', StringComparison.Ordinal))
        {
            return $"https://dev.azure.com/{Uri.EscapeDataString(trimmed)}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException(
                $"Invalid Azure DevOps organization URL '{organizationUrl}'. Expected an HTTPS URL or organization name.",
                nameof(organizationUrl));
        }

        return trimmed;
    }

    internal static Uri BuildConnectionDataUri(string organizationUrl)
    {
        var normalizedOrgUrl = NormalizeOrganizationUrl(organizationUrl);
        return new Uri($"{normalizedOrgUrl}/_apis/connectionData?api-version={ConnectionDataApiVersion}", UriKind.Absolute);
    }

    private async Task<AzdoUserIdentity> FetchUserIdentityAsync(
        string normalizedOrgUrl,
        CancellationToken cancellationToken)
    {
        var endpointUri = BuildConnectionDataUri(normalizedOrgUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, endpointUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-TFS-FedAuthRedirect", "Suppress");

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        var statusCode = response.StatusCode;
        var numericStatus = (int)statusCode;

        if (statusCode == HttpStatusCode.Unauthorized)
        {
            const string message = "Azure DevOps connectionData returned 401 Unauthorized. Please re-authenticate via 'az login'.";
            _logger.LogWarning("{Message} ({OrganizationUrl})", message, normalizedOrgUrl);
            _authStateTracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, message);
            throw new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, message);
        }

        if (statusCode == HttpStatusCode.Forbidden)
        {
            const string message = "Azure DevOps connectionData returned 403 Forbidden. Access is denied or session requires re-authentication.";
            _logger.LogWarning("{Message} ({OrganizationUrl})", message, normalizedOrgUrl);
            _authStateTracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, message);
            throw new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, message);
        }

        if (statusCode == HttpStatusCode.NonAuthoritativeInformation || numericStatus is >= 300 and < 400)
        {
            var message = $"Azure DevOps connectionData returned HTTP {numericStatus} ({statusCode}), indicating an authentication redirect or sign-in prompt.";
            _logger.LogWarning("{Message} ({OrganizationUrl})", message, normalizedOrgUrl);
            _authStateTracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, message);
            throw new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, message);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                $"Azure DevOps connectionData request failed with HTTP {numericStatus} ({response.ReasonPhrase ?? statusCode.ToString()}).");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
        {
            var message = $"Azure DevOps connectionData returned HTML content ({mediaType}) instead of JSON, indicating a sign-in redirect.";
            _logger.LogWarning("{Message} ({OrganizationUrl})", message, normalizedOrgUrl);
            _authStateTracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, message);
            throw new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, message);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            const string message = "Azure DevOps connectionData returned an HTML sign-in page instead of JSON.";
            _logger.LogWarning("{Message} ({OrganizationUrl})", message, normalizedOrgUrl);
            _authStateTracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, message);
            throw new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, message);
        }

        return ConnectionDataParser.Parse(body, normalizedOrgUrl, _timeProvider.GetUtcNow());
    }

    private void OnAuthStateChanged(object? sender, AuthStateChangedEventArgs e)
    {
        if (e.CurrentState is AuthState.AuthRequired or AuthState.Unavailable)
        {
            Invalidate();
            return;
        }

        if (e.CurrentState == AuthState.Authenticated &&
            e.PreviousState is AuthState.AuthRequired or AuthState.Unavailable)
        {
            var cleared = false;
            lock (_cacheLock)
            {
                if (_cache.Count > 0)
                {
                    _cache.Clear();
                    _invalidationGeneration++;
                    cleared = true;
                }
            }

            if (cleared)
            {
                _logger.LogDebug(
                    "Cleared cached Azure DevOps user identities after authentication recovery ({PreviousState} -> {CurrentState}).",
                    e.PreviousState,
                    e.CurrentState);
            }
        }
    }
}
