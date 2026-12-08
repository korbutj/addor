using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Addor.Core.Auth;
using Xunit;

namespace Addor.Core.Tests;

public sealed class UserIdentityServiceTests
{
    [Fact]
    public async Task GetCurrentUserAsync_ValidConnectionDataPayload_ParsesIdentityAndSendsExpectedHeaders()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);
        var userId = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");

        HttpRequestMessage? capturedRequest = null;
        string? capturedAccept = null;
        string? capturedFedAuthRedirect = null;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedRequest = req;
            capturedAccept = req.Headers.Accept.ToString();
            capturedFedAuthRedirect = req.Headers.TryGetValues("X-TFS-FedAuthRedirect", out var values)
                ? string.Join(",", values)
                : null;

            return Task.FromResult(CreateJsonResponse($$"""
            {
              "authenticatedUser": {
                "id": "{{userId}}",
                "descriptor": "aad.legacy-desc",
                "subjectDescriptor": "aad.SubjectDescriptor123",
                "providerDisplayName": "Ada Lovelace",
                "customDisplayName": "Ada Custom",
                "properties": {
                  "Account": {
                    "$type": "System.String",
                    "$value": "ada@contoso.com"
                  }
                }
              }
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var identity = await service.GetCurrentUserAsync("https://dev.azure.com/contoso");

        Assert.NotNull(capturedRequest);
        Assert.Equal(HttpMethod.Get, capturedRequest!.Method);
        Assert.Equal(
            "https://dev.azure.com/contoso/_apis/connectionData?api-version=7.1-preview.1",
            capturedRequest.RequestUri?.ToString());
        Assert.Contains("application/json", capturedAccept);
        Assert.Equal("Suppress", capturedFedAuthRedirect);

        Assert.Equal(userId, identity.Id);
        Assert.Equal("Ada Lovelace", identity.ProviderDisplayName);
        Assert.Equal("ada@contoso.com", identity.UniqueName);
        Assert.Equal("https://dev.azure.com/contoso", identity.OrganizationUrl);
        Assert.Equal(now, identity.ResolvedAtUtc);
        Assert.Equal("aad.SubjectDescriptor123", identity.Descriptor);
    }

    [Fact]
    public async Task GetCurrentUserAsync_FallbackUniqueNameAndCustomDisplayName_ExtractsGracefully()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);

        var payloads = new Queue<string>(
        [
            """
            {
              "authenticatedUser": {
                "id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                "customDisplayName": "Grace Hopper",
                "uniqueName": "grace@navy.mil",
                "descriptor": "msa.LegacyDesc"
              }
            }
            """,
            """
            {
              "authenticatedUser": {
                "id": "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                "providerDisplayName": "Alan Turing",
                "properties": {
                  "Mail": {
                    "$value": "alan@bletchley.org"
                  }
                }
              }
            }
            """,
            """
            {
              "authenticatedUser": {
                "id": "cccccccc-cccc-cccc-cccc-cccccccccccc",
                "providerDisplayName": "Margaret Hamilton"
              }
            }
            """
        ]);

        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateJsonResponse(payloads.Dequeue())));

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var first = await service.GetCurrentUserAsync("https://dev.azure.com/org-a");
        Assert.Equal("Grace Hopper", first.ProviderDisplayName);
        Assert.Equal("grace@navy.mil", first.UniqueName);
        Assert.Equal("msa.LegacyDesc", first.Descriptor);

        var second = await service.GetCurrentUserAsync("https://dev.azure.com/org-b");
        Assert.Equal("Alan Turing", second.ProviderDisplayName);
        Assert.Equal("alan@bletchley.org", second.UniqueName);
        Assert.Null(second.Descriptor);

        var third = await service.GetCurrentUserAsync("https://dev.azure.com/org-c");
        Assert.Equal("Margaret Hamilton", third.ProviderDisplayName);
        Assert.Null(third.UniqueName);
    }

    [Fact]
    public async Task GetCurrentUserAsync_NormalizesOrgUrlsAndRejectsInvalidUrls()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);
        var seenUrls = new List<string>();

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            seenUrls.Add(req.RequestUri!.ToString());
            return Task.FromResult(CreateJsonResponse("""
            {
              "authenticatedUser": {
                "id": "dddddddd-dddd-dddd-dddd-dddddddddddd",
                "providerDisplayName": "Katherine Johnson",
                "properties": { "Account": { "$value": "kj@nasa.gov" } }
              }
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var byName = await service.GetCurrentUserAsync("contoso");
        var byTrailingSlash = await service.GetCurrentUserAsync("  https://dev.azure.com/contoso/  ");
        var byUpperCase = await service.GetCurrentUserAsync("https://DEV.AZURE.COM/CONTOSO");

        Assert.Single(seenUrls);
        Assert.Equal("https://dev.azure.com/contoso/_apis/connectionData?api-version=7.1-preview.1", seenUrls[0]);
        Assert.Same(byName, byTrailingSlash);
        Assert.Same(byName, byUpperCase);

        await Assert.ThrowsAsync<ArgumentException>(() => service.GetCurrentUserAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => service.GetCurrentUserAsync("   "));
        await Assert.ThrowsAsync<ArgumentException>(() => service.GetCurrentUserAsync("http://dev.azure.com/contoso"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.GetCurrentUserAsync("not a valid/url/path"));
    }

    [Fact]
    public async Task GetCurrentUserAsync_CachesPerOrganizationAndDeduplicatesConcurrentCalls()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);

        var enteredOrgA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOrgA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCountOrgA = 0;
        var callCountOrgB = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var hostPath = req.RequestUri!.AbsolutePath;
            if (hostPath.Contains("/org-a/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref callCountOrgA);
                enteredOrgA.TrySetResult();
                await releaseOrgA.Task;
                return CreateJsonResponse("""
                {
                  "authenticatedUser": {
                    "id": "11111111-1111-1111-1111-111111111111",
                    "providerDisplayName": "User Org A",
                    "properties": { "Account": { "$value": "a@contoso.com" } }
                  }
                }
                """);
            }

            Interlocked.Increment(ref callCountOrgB);
            return CreateJsonResponse("""
            {
              "authenticatedUser": {
                "id": "22222222-2222-2222-2222-222222222222",
                "providerDisplayName": "User Org B",
                "properties": { "Account": { "$value": "b@fabrikam.com" } }
              }
            }
            """);
        });

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var concurrentTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.GetCurrentUserAsync("https://dev.azure.com/org-a")))
            .ToArray();

        await enteredOrgA.Task;
        Assert.Equal(1, Volatile.Read(ref callCountOrgA));
        releaseOrgA.SetResult();

        var orgAResults = await Task.WhenAll(concurrentTasks);
        Assert.Equal(1, Volatile.Read(ref callCountOrgA));
        Assert.All(orgAResults, r => Assert.Same(orgAResults[0], r));

        // Second sequential call hits cache
        var orgACached = await service.GetCurrentUserAsync("https://dev.azure.com/org-a");
        Assert.Equal(1, Volatile.Read(ref callCountOrgA));
        Assert.Same(orgAResults[0], orgACached);

        // Second org resolves independently
        var orgBResult = await service.GetCurrentUserAsync("https://dev.azure.com/org-b");
        Assert.Equal(1, Volatile.Read(ref callCountOrgB));
        Assert.Equal("User Org B", orgBResult.ProviderDisplayName);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GetCurrentUserAsync_On401Or403_TransitionsAuthRequiredAndDoesNotCache(HttpStatusCode statusCode)
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);
        var callCount = 0;

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(new HttpResponseMessage(statusCode));
        });

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() =>
            service.GetCurrentUserAsync("https://dev.azure.com/contoso"));

        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, ex.FailureKind);
        Assert.Equal(AuthState.AuthRequired, tracker.CurrentState);
        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, tracker.CurrentSnapshot.FailureKind);

        // Not cached: second call still hits HTTP
        await Assert.ThrowsAsync<AzdoAuthException>(() =>
            service.GetCurrentUserAsync("https://dev.azure.com/contoso"));
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetCurrentUserAsync_OnHtmlSignInRedirectResponses_ThrowsAuthRequiredWithoutJsonException()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);

        var scenarios = new Func<HttpResponseMessage>[]
        {
            () => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
            {
                Content = new StringContent("<html><body>Sign in</body></html>", Encoding.UTF8, "text/html")
            },
            () =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://spsprodeus27.vssps.visualstudio.com/_signin");
                return resp;
            },
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<!DOCTYPE html><html>Sign in</html>", Encoding.UTF8, "text/html")
            },
            () =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("   <!DOCTYPE html><html>Sign in</html>", Encoding.UTF8)
                };
                resp.Content.Headers.ContentType = null;
                return resp;
            }
        };

        foreach (var createResponse in scenarios)
        {
            var tracker = new AuthStateTracker(timeProvider);
            var callCount = 0;
            var handler = new StubHttpMessageHandler((_, _) =>
            {
                callCount++;
                return Task.FromResult(createResponse());
            });

            using var httpClient = new HttpClient(handler);
            using var service = new UserIdentityService(httpClient, tracker, timeProvider);

            var ex = await Assert.ThrowsAsync<AzdoAuthException>(() =>
                service.GetCurrentUserAsync("https://dev.azure.com/contoso"));

            Assert.Equal(AuthFailureKind.MfaOrSessionExpired, ex.FailureKind);
            Assert.Equal(AuthState.AuthRequired, tracker.CurrentState);

            // Second attempt must not be served from cache
            await Assert.ThrowsAsync<AzdoAuthException>(() =>
                service.GetCurrentUserAsync("https://dev.azure.com/contoso"));
            Assert.Equal(2, callCount);
        }
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("{}")]
    [InlineData("""{"authenticatedUser":{"id":"not-a-guid","providerDisplayName":"Test"}}""")]
    [InlineData("""{"authenticatedUser":{"id":"00000000-0000-0000-0000-000000000000","providerDisplayName":"Test"}}""")]
    [InlineData("""{"authenticatedUser":{"id":"11111111-1111-1111-1111-111111111111"}}""")]
    public async Task GetCurrentUserAsync_OnMalformedOrIncompletePayload_ThrowsTransientErrorAndDoesNotCache(string payload)
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);
        var callCount = 0;

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(CreateJsonResponse(payload));
        });

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() =>
            service.GetCurrentUserAsync("https://dev.azure.com/contoso"));

        Assert.Equal(AuthFailureKind.TransientError, ex.FailureKind);

        await Assert.ThrowsAsync<AzdoAuthException>(() =>
            service.GetCurrentUserAsync("https://dev.azure.com/contoso"));
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetCurrentUserAsync_ResetsCacheOnAuthStateTransitionAndManualInvalidation()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);
        var orgACall = 0;
        var orgBCall = 0;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/org-a/", StringComparison.OrdinalIgnoreCase))
            {
                orgACall++;
                return Task.FromResult(CreateJsonResponse($$"""
                {
                  "authenticatedUser": {
                    "id": "{{(orgACall == 1 ? "11111111-1111-1111-1111-111111111111" : "33333333-3333-3333-3333-333333333333")}}",
                    "providerDisplayName": "Org A User v{{orgACall}}",
                    "properties": { "Account": { "$value": "user{{orgACall}}@contoso.com" } }
                  }
                }
                """));
            }

            orgBCall++;
            return Task.FromResult(CreateJsonResponse($$"""
            {
              "authenticatedUser": {
                "id": "22222222-2222-2222-2222-222222222222",
                "providerDisplayName": "Org B User v{{orgBCall}}",
                "properties": { "Account": { "$value": "userB{{orgBCall}}@fabrikam.com" } }
              }
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        var a1 = await service.GetCurrentUserAsync("https://dev.azure.com/org-a");
        var b1 = await service.GetCurrentUserAsync("https://dev.azure.com/org-b");
        Assert.Equal("Org A User v1", a1.ProviderDisplayName);
        Assert.Equal("Org B User v1", b1.ProviderDisplayName);

        // Manual per-org invalidation evicts only org-a
        service.Invalidate("https://dev.azure.com/org-a/");
        var bStillCached = await service.GetCurrentUserAsync("https://dev.azure.com/org-b");
        Assert.Same(b1, bStillCached);
        Assert.Equal(1, orgBCall);

        var a2 = await service.GetCurrentUserAsync("https://dev.azure.com/org-a");
        Assert.Equal("Org A User v2", a2.ProviderDisplayName);
        Assert.Equal(2, orgACall);

        // Auth state transition Authenticated -> AuthRequired -> Authenticated clears all org caches
        tracker.TransitionTo(AuthState.Authenticated);
        tracker.TransitionTo(AuthState.AuthRequired, AuthFailureKind.MfaOrSessionExpired, "Expired");
        tracker.TransitionTo(AuthState.Authenticated);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        var a3 = await service.GetCurrentUserAsync("https://dev.azure.com/org-a");
        var b2 = await service.GetCurrentUserAsync("https://dev.azure.com/org-b");

        Assert.Equal(3, orgACall);
        Assert.Equal(2, orgBCall);
        Assert.Equal("Org A User v3", a3.ProviderDisplayName);
        Assert.Equal("Org B User v2", b2.ProviderDisplayName);
        Assert.Equal(now.AddMinutes(5), a3.ResolvedAtUtc);
    }

    [Fact]
    public async Task GetCurrentUserAsync_IntegratedWithAzdoAuthDelegatingHandler_CachesInitiallyAndResetsOn401Recovery()
    {
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var tracker = new AuthStateTracker(timeProvider);

        var activeToken = "tok-initial";
        var tokenCall = 0;
        var tokenProvider = new StubTokenProvider(_ =>
        {
            tokenCall++;
            return Task.FromResult(new AccessTokenResult(activeToken, timeProvider.GetUtcNow().AddHours(1)));
        });
        using var cachingTokenProvider = new CachingAzdoTokenProvider(tokenProvider, timeProvider);

        var rejectToken = false;
        var currentUserDisplayName = "Initial User";
        var httpCalls = 0;

        var innerHttp = new StubHttpMessageHandler((req, _) =>
        {
            httpCalls++;
            var bearer = req.Headers.Authorization?.Parameter;
            if (rejectToken && bearer == "tok-initial")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (rejectToken && bearer == "tok-broken")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(CreateJsonResponse($$"""
            {
              "authenticatedUser": {
                "id": "{{(currentUserDisplayName == "Initial User" ? "11111111-1111-1111-1111-111111111111" : "99999999-9999-9999-9999-999999999999")}}",
                "providerDisplayName": "{{currentUserDisplayName}}",
                "properties": { "Account": { "$value": "{{(currentUserDisplayName == "Initial User" ? "initial@contoso.com" : "reauthed@contoso.com")}}" } }
              }
            }
            """));
        });

        using var authHandler = new AzdoAuthDelegatingHandler(cachingTokenProvider, tracker, timeProvider)
        {
            InnerHandler = innerHttp
        };
        using var httpClient = new HttpClient(authHandler);
        using var service = new UserIdentityService(httpClient, tracker, timeProvider);

        // First call transitions Unknown -> Authenticated inside AzdoAuthDelegatingHandler;
        // UserIdentityService must still cache this first resolved identity.
        var initial = await service.GetCurrentUserAsync("https://dev.azure.com/contoso");
        var cached = await service.GetCurrentUserAsync("https://dev.azure.com/contoso");

        Assert.Equal(AuthState.Authenticated, tracker.CurrentState);
        Assert.Equal(1, httpCalls);
        Assert.Same(initial, cached);
        Assert.Equal("Initial User", initial.ProviderDisplayName);

        // Simulate expired session causing 401 on an unrelated API call through the same handler
        rejectToken = true;
        activeToken = "tok-broken";
        using var expiredProbe = await httpClient.GetAsync("https://dev.azure.com/contoso/_apis/projects");
        Assert.Equal(HttpStatusCode.Unauthorized, expiredProbe.StatusCode);
        Assert.Equal(AuthState.AuthRequired, tracker.CurrentState);

        // User re-authenticates via az login and service resolves & caches the new identity
        rejectToken = false;
        activeToken = "tok-reauthed";
        currentUserDisplayName = "Reauthed User";

        var recovered = await service.GetCurrentUserAsync("https://dev.azure.com/contoso");
        var recoveredCached = await service.GetCurrentUserAsync("https://dev.azure.com/contoso");

        Assert.Equal(AuthState.Authenticated, tracker.CurrentState);
        Assert.Equal("Reauthed User", recovered.ProviderDisplayName);
        Assert.Equal("reauthed@contoso.com", recovered.UniqueName);
        Assert.Same(recovered, recoveredCached);
    }

    private static HttpResponseMessage CreateJsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubTokenProvider(Func<CancellationToken, Task<AccessTokenResult>> handler) : IAzdoTokenProvider
    {
        public Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
            handler(cancellationToken);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
