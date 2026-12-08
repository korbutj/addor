using Addor.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Thread-safe single-flight caching wrapper around <see cref="IAzdoTokenProvider"/>
/// with proactive refresh before token expiration.
/// </summary>
public sealed class CachingAzdoTokenProvider : ICachingAzdoTokenProvider, IDisposable
{
    public static readonly TimeSpan DefaultRefreshMargin = TimeSpan.FromMinutes(5);

    private readonly IAzdoTokenProvider _innerProvider;
    private readonly IConfigService? _configService;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _refreshMargin;
    private readonly ILogger<CachingAzdoTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _cacheLock = new();

    private AccessTokenResult? _cachedToken;
    private long _invalidationGeneration;
    private int _disposed;

    public CachingAzdoTokenProvider(
        IAzdoTokenProvider innerProvider,
        TimeProvider? timeProvider = null,
        TimeSpan? refreshMargin = null,
        ILogger<CachingAzdoTokenProvider>? logger = null,
        IConfigService? configService = null)
    {
        _innerProvider = innerProvider ?? throw new ArgumentNullException(nameof(innerProvider));
        _configService = configService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<CachingAzdoTokenProvider>.Instance;

        var resolvedMargin = refreshMargin ?? DefaultRefreshMargin;
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedMargin, TimeSpan.Zero);
        _refreshMargin = resolvedMargin;

        if (_configService is not null)
        {
            _configService.ConfigChanged += OnConfigChanged;
        }
    }

    public async Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var fastPathToken = Volatile.Read(ref _cachedToken);
        if (IsTokenValid(fastPathToken))
        {
            return fastPathToken!;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generationBefore;
            lock (_cacheLock)
            {
                var current = _cachedToken;
                if (IsTokenValid(current))
                {
                    return current!;
                }

                generationBefore = _invalidationGeneration;
            }

            return await AcquireAndCacheAsync(generationBefore, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string? staleAccessToken = null)
    {
        lock (_cacheLock)
        {
            if (staleAccessToken is null)
            {
                _cachedToken = null;
                _invalidationGeneration++;
                _logger.LogDebug("Invalidated cached Azure DevOps access token.");
                return;
            }

            if (_cachedToken is not null &&
                string.Equals(_cachedToken.AccessToken, staleAccessToken, StringComparison.Ordinal))
            {
                _cachedToken = null;
                _invalidationGeneration++;
                _logger.LogDebug("Invalidated stale Azure DevOps access token.");
            }
        }
    }

    public async Task<AccessTokenResult> RefreshAccessTokenAsync(
        string? staleAccessToken = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long generationBefore;
            lock (_cacheLock)
            {
                var current = _cachedToken;
                if (staleAccessToken is not null &&
                    current is not null &&
                    !string.Equals(current.AccessToken, staleAccessToken, StringComparison.Ordinal) &&
                    IsTokenValid(current))
                {
                    return current;
                }

                if (staleAccessToken is null ||
                    (current is not null &&
                     string.Equals(current.AccessToken, staleAccessToken, StringComparison.Ordinal)))
                {
                    _cachedToken = null;
                    _invalidationGeneration++;
                }

                generationBefore = _invalidationGeneration;
            }

            return await AcquireAndCacheAsync(generationBefore, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (_configService is not null)
            {
                _configService.ConfigChanged -= OnConfigChanged;
            }

            _gate.Dispose();
        }
    }

    private void OnConfigChanged(object? sender, ConfigChangedEventArgs e)
    {
        if (!string.Equals(e.OldConfig.AzureTenant, e.NewConfig.AzureTenant, StringComparison.Ordinal))
        {
            _logger.LogInformation("Azure CLI tenant changed; invalidating cached access token.");
            Invalidate();
        }
    }

    private async Task<AccessTokenResult> AcquireAndCacheAsync(
        long generationBefore,
        CancellationToken cancellationToken)
    {
        var acquired = await _innerProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        lock (_cacheLock)
        {
            if (_invalidationGeneration == generationBefore)
            {
                Volatile.Write(ref _cachedToken, acquired);
                _logger.LogDebug(
                    "Cached Azure DevOps access token expiring at {ExpiresAtUtc:O}.",
                    acquired.ExpiresAtUtc);
            }
            else
            {
                _logger.LogDebug(
                    "Skipped caching Azure DevOps access token expiring at {ExpiresAtUtc:O} due to concurrent invalidation.",
                    acquired.ExpiresAtUtc);
            }
        }

        return acquired;
    }

    private bool IsTokenValid(AccessTokenResult? token)
    {
        if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            return false;
        }

        return _timeProvider.GetUtcNow() < token.ExpiresAtUtc - _refreshMargin;
    }
}
