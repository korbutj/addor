using System.Net;
using System.Net.Http;
using Addor.Core.Auth;
using Xunit;

namespace Addor.Core.Tests;

public sealed class CachingAzdoTokenProviderAndAuthHandlerTests
{
    [Fact]
    public async Task GetAccessTokenAsync_ReusesCachedTokenBeforeRefreshWindow()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var expiresAt = start.AddMinutes(30);
        var inner = new StubTokenProvider(_ => Task.FromResult(new AccessTokenResult("tok-1", expiresAt)));
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var first = await provider.GetAccessTokenAsync();
        timeProvider.Advance(TimeSpan.FromMinutes(10));
        var second = await provider.GetAccessTokenAsync();
        timeProvider.Advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
        var third = await provider.GetAccessTokenAsync();

        Assert.Equal(1, inner.CallCount);
        Assert.Same(first, second);
        Assert.Same(first, third);
    }

    [Fact]
    public async Task GetAccessTokenAsync_ProactivelyRefreshesAtExactRefreshMargin()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var firstExpiry = start.AddMinutes(30);
        var secondExpiry = start.AddMinutes(90);
        var call = 0;

        var inner = new StubTokenProvider(_ =>
        {
            call++;
            return Task.FromResult(call == 1
                ? new AccessTokenResult("tok-1", firstExpiry)
                : new AccessTokenResult("tok-2", secondExpiry));
        });
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var first = await provider.GetAccessTokenAsync();
        Assert.Equal("tok-1", first.AccessToken);

        // Advance to exact T - 5m boundary
        timeProvider.Advance(TimeSpan.FromMinutes(25));
        var refreshed = await provider.GetAccessTokenAsync();

        Assert.Equal(2, inner.CallCount);
        Assert.Equal("tok-2", refreshed.AccessToken);
    }

    [Fact]
    public async Task GetAccessTokenAsync_ConcurrentCallersShareSingleFlightAcquisition()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new StubTokenProvider(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return new AccessTokenResult("single-flight-tok", start.AddHours(1));
        });
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => provider.GetAccessTokenAsync()))
            .ToArray();

        await entered.Task;
        Assert.Equal(1, inner.CallCount);
        release.SetResult();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, inner.CallCount);
        Assert.All(results, r => Assert.Equal("single-flight-tok", r.AccessToken));
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task Invalidate_SupportsUnconditionalAndStaleMatchingModes()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var call = 0;
        var inner = new StubTokenProvider(_ =>
        {
            call++;
            return Task.FromResult(new AccessTokenResult($"tok-{call}", start.AddHours(1)));
        });
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var first = await provider.GetAccessTokenAsync();
        Assert.Equal("tok-1", first.AccessToken);

        // Non-matching stale token should leave cache intact
        provider.Invalidate("different-token");
        var stillCached = await provider.GetAccessTokenAsync();
        Assert.Equal(1, inner.CallCount);
        Assert.Same(first, stillCached);

        // Matching stale token should evict cache
        provider.Invalidate("tok-1");
        var second = await provider.GetAccessTokenAsync();
        Assert.Equal(2, inner.CallCount);
        Assert.Equal("tok-2", second.AccessToken);

        // Unconditional invalidation should evict cache
        provider.Invalidate();
        var third = await provider.GetAccessTokenAsync();
        Assert.Equal(3, inner.CallCount);
        Assert.Equal("tok-3", third.AccessToken);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_DeduplicatesConcurrentRefreshForSameStaleToken()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var call = 0;
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new StubTokenProvider(async _ =>
        {
            var current = Interlocked.Increment(ref call);
            if (current == 1)
            {
                return new AccessTokenResult("stale-tok", start.AddHours(1));
            }

            refreshEntered.TrySetResult();
            await refreshRelease.Task;
            return new AccessTokenResult($"fresh-tok-{current}", start.AddHours(2));
        });
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var initial = await provider.GetAccessTokenAsync();
        Assert.Equal("stale-tok", initial.AccessToken);

        var refreshTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => provider.RefreshAccessTokenAsync("stale-tok")))
            .ToArray();

        await refreshEntered.Task;
        refreshRelease.SetResult();
        var results = await Task.WhenAll(refreshTasks);

        Assert.Equal(2, inner.CallCount);
        Assert.All(results, r => Assert.Equal("fresh-tok-2", r.AccessToken));
    }

    [Fact]
    public async Task Invalidate_DuringInFlightAcquisition_PreventsStaleTokenFromBeingCached()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var call = 0;
        var inFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = new StubTokenProvider(async _ =>
        {
            var current = Interlocked.Increment(ref call);
            if (current == 1)
            {
                inFlightStarted.TrySetResult();
                await releaseFirstCall.Task;
                return new AccessTokenResult("in-flight-stale", start.AddHours(1));
            }

            return new AccessTokenResult("post-invalidation-fresh", start.AddHours(1));
        });
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var firstTask = provider.GetAccessTokenAsync();
        await inFlightStarted.Task;
        provider.Invalidate();
        releaseFirstCall.SetResult();

        var firstResult = await firstTask;
        Assert.Equal("in-flight-stale", firstResult.AccessToken);

        var secondResult = await provider.GetAccessTokenAsync();
        Assert.Equal(2, inner.CallCount);
        Assert.Equal("post-invalidation-fresh", secondResult.AccessToken);
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenInnerFailsOrCancels_DoesNotPoisonCacheOrDeadlockGate()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var attempt = 0;

        var inner = new StubTokenProvider(ct =>
        {
            var current = Interlocked.Increment(ref attempt);
            return current switch
            {
                1 => Task.FromException<AccessTokenResult>(
                    new AzdoAuthException(AuthFailureKind.TransientError, "temporary failure")),
                2 => WaitForCancelAsync(ct),
                _ => Task.FromResult(new AccessTokenResult("recovered-tok", start.AddHours(1)))
            };
        });
        using var provider = new CachingAzdoTokenProvider(inner, timeProvider);

        var authEx = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());
        Assert.Equal(AuthFailureKind.TransientError, authEx.FailureKind);

        using var cts = new CancellationTokenSource();
        var cancelledTask = provider.GetAccessTokenAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);

        var recovered = await provider.GetAccessTokenAsync();
        Assert.Equal(3, inner.CallCount);
        Assert.Equal("recovered-tok", recovered.AccessToken);
    }

    [Fact]
    public async Task Handler_AttachesBearerTokenAndSuppressesDuplicateAuthenticatedEvents()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var innerTokenProvider = new StubTokenProvider(_ =>
            Task.FromResult(new AccessTokenResult("bearer-xyz", start.AddHours(1))));
        using var cachingProvider = new CachingAzdoTokenProvider(innerTokenProvider, timeProvider);
        var tracker = new AuthStateTracker(timeProvider);
        var transitions = new List<AuthStateChangedEventArgs>();
        tracker.AuthStateChanged += (_, args) => transitions.Add(args);

        var innerHttp = new RecordingHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var authHandler = new AzdoAuthDelegatingHandler(cachingProvider, tracker, timeProvider)
        {
            InnerHandler = innerHttp
        };
        using var client = new HttpClient(authHandler);

        var resp1 = await client.GetAsync("https://dev.azure.com/org/_apis/connectionData");
        var resp2 = await client.GetAsync("https://dev.azure.com/org/_apis/connectionData");

        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Equal(["Bearer bearer-xyz", "Bearer bearer-xyz"], innerHttp.SeenAuthorizationHeaders);

        var singleTransition = Assert.Single(transitions);
        Assert.Equal(AuthState.Unknown, singleTransition.PreviousState);
        Assert.Equal(AuthState.Authenticated, singleTransition.CurrentState);
        Assert.Equal(AuthState.Authenticated, authHandler.CurrentAuthState);
    }

    [Fact]
    public async Task Handler_On401_RefreshesTokenAndRetriesOnceToSucceed()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var tokenCall = 0;
        var innerTokenProvider = new StubTokenProvider(_ =>
        {
            tokenCall++;
            return Task.FromResult(tokenCall == 1
                ? new AccessTokenResult("old-tok", start.AddHours(1))
                : new AccessTokenResult("new-tok", start.AddHours(1)));
        });
        using var cachingProvider = new CachingAzdoTokenProvider(innerTokenProvider, timeProvider);
        var tracker = new AuthStateTracker(timeProvider);

        var innerHttp = new RecordingHttpHandler((req, _) =>
        {
            var token = req.Headers.Authorization?.Parameter;
            return Task.FromResult(token == "old-tok"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var authHandler = new AzdoAuthDelegatingHandler(cachingProvider, tracker, timeProvider)
        {
            InnerHandler = innerHttp
        };
        using var client = new HttpClient(authHandler);

        var response = await client.GetAsync("https://dev.azure.com/org/_apis/projects");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, innerTokenProvider.CallCount);
        Assert.Equal(["Bearer old-tok", "Bearer new-tok"], innerHttp.SeenAuthorizationHeaders);
        Assert.Equal(AuthState.Authenticated, authHandler.CurrentAuthState);
    }

    [Fact]
    public async Task Handler_OnPersistent401_RetriesOnlyOnceInvalidatesTokenAndTransitionsToAuthRequired()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var tokenCall = 0;
        var innerTokenProvider = new StubTokenProvider(_ =>
        {
            tokenCall++;
            return Task.FromResult(new AccessTokenResult($"tok-{tokenCall}", start.AddHours(1)));
        });
        using var cachingProvider = new CachingAzdoTokenProvider(innerTokenProvider, timeProvider);
        var tracker = new AuthStateTracker(timeProvider);
        var transitions = new List<AuthStateChangedEventArgs>();
        tracker.AuthStateChanged += (_, args) => transitions.Add(args);

        var innerHttp = new RecordingHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        using var authHandler = new AzdoAuthDelegatingHandler(cachingProvider, tracker, timeProvider)
        {
            InnerHandler = innerHttp
        };
        using var client = new HttpClient(authHandler);

        var response = await client.GetAsync("https://dev.azure.com/org/_apis/projects");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(["Bearer tok-1", "Bearer tok-2"], innerHttp.SeenAuthorizationHeaders);
        Assert.Equal(AuthState.AuthRequired, authHandler.CurrentAuthState);

        var transition = Assert.Single(transitions);
        Assert.Equal(AuthState.Unknown, transition.PreviousState);
        Assert.Equal(AuthState.AuthRequired, transition.CurrentState);
        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, transition.FailureKind);

        // Verify the rejected refreshed token was invalidated from cache
        var nextAcquisition = await cachingProvider.GetAccessTokenAsync();
        Assert.Equal("tok-3", nextAcquisition.AccessToken);
    }

    [Theory]
    [InlineData(AuthFailureKind.NotLoggedIn, AuthState.AuthRequired)]
    [InlineData(AuthFailureKind.MfaOrSessionExpired, AuthState.AuthRequired)]
    [InlineData(AuthFailureKind.AzCliNotFound, AuthState.Unavailable)]
    [InlineData(AuthFailureKind.TransientError, AuthState.Unavailable)]
    public async Task Handler_MapsTokenAcquisitionFailuresAndRecoversToAuthenticated(
        AuthFailureKind failureKind,
        AuthState expectedFailureState)
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var shouldFail = true;

        var innerTokenProvider = new StubTokenProvider(_ =>
        {
            if (shouldFail)
            {
                return Task.FromException<AccessTokenResult>(
                    new AzdoAuthException(failureKind, $"simulated {failureKind}"));
            }

            return Task.FromResult(new AccessTokenResult("recovered-tok", start.AddHours(1)));
        });
        using var cachingProvider = new CachingAzdoTokenProvider(innerTokenProvider, timeProvider);
        var tracker = new AuthStateTracker(timeProvider);
        var transitions = new List<AuthStateChangedEventArgs>();
        tracker.AuthStateChanged += (_, args) => transitions.Add(args);

        var innerHttp = new RecordingHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var authHandler = new AzdoAuthDelegatingHandler(cachingProvider, tracker, timeProvider)
        {
            InnerHandler = innerHttp
        };
        using var client = new HttpClient(authHandler);

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() =>
            client.GetAsync("https://dev.azure.com/org/_apis/connectionData"));

        Assert.Equal(failureKind, ex.FailureKind);
        Assert.Equal(expectedFailureState, authHandler.CurrentAuthState);
        Assert.Empty(innerHttp.SeenAuthorizationHeaders);

        // Recover on subsequent call
        shouldFail = false;
        var okResponse = await client.GetAsync("https://dev.azure.com/org/_apis/connectionData");

        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
        Assert.Equal(AuthState.Authenticated, authHandler.CurrentAuthState);
        Assert.Equal(2, transitions.Count);
        Assert.Equal(expectedFailureState, transitions[0].CurrentState);
        Assert.Equal(failureKind, transitions[0].FailureKind);
        Assert.Equal(AuthState.Authenticated, transitions[1].CurrentState);
        Assert.Null(transitions[1].FailureKind);
    }

    [Fact]
    public async Task Handler_When401RefreshThrowsAuthException_TransitionsStateAndSkipsSecondHttpRequest()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var call = 0;

        var innerTokenProvider = new StubTokenProvider(_ =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(new AccessTokenResult("initial-tok", start.AddHours(1)));
            }

            return Task.FromException<AccessTokenResult>(
                new AzdoAuthException(AuthFailureKind.MfaOrSessionExpired, "MFA needed"));
        });
        using var cachingProvider = new CachingAzdoTokenProvider(innerTokenProvider, timeProvider);
        var tracker = new AuthStateTracker(timeProvider);

        var innerHttp = new RecordingHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        using var authHandler = new AzdoAuthDelegatingHandler(cachingProvider, tracker, timeProvider)
        {
            InnerHandler = innerHttp
        };
        using var client = new HttpClient(authHandler);

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() =>
            client.GetAsync("https://dev.azure.com/org/_apis/projects"));

        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, ex.FailureKind);
        Assert.Equal(["Bearer initial-tok"], innerHttp.SeenAuthorizationHeaders);
        Assert.Equal(AuthState.AuthRequired, authHandler.CurrentAuthState);
    }

    private static async Task<AccessTokenResult> WaitForCancelAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("Unreachable");
    }

    private sealed class StubTokenProvider(Func<CancellationToken, Task<AccessTokenResult>> handler) : IAzdoTokenProvider
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            return handler(cancellationToken);
        }
    }

    private sealed class RecordingHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public List<string> SeenAuthorizationHeaders { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            SeenAuthorizationHeaders.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            return handler(request, cancellationToken);
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
