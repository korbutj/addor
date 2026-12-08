using System.ComponentModel;
using System.Diagnostics;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Shell;
using Addor.Core.Shell;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Addor.Tests;

public sealed class AzureCliTokenProviderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-auth-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Parse_PrefersUnixExpiresOnOverLocalExpiresOn()
    {
        const string json = """
            {
              "accessToken": "secret-jwt-token",
              "expiresOn": "2026-12-07 19:45:12.000000",
              "expires_on": 1796665512,
              "subscription": "sub-123",
              "tenant": "tenant-456",
              "tokenType": "Bearer"
            }
            """;

        var result = AzureCliTokenParser.Parse(json);

        Assert.Equal("secret-jwt-token", result.AccessToken);
        Assert.Equal("Bearer", result.TokenType);
        Assert.Equal("tenant-456", result.TenantId);
        Assert.Equal("sub-123", result.Subscription);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796665512), result.ExpiresAtUtc);
        Assert.Equal(TimeSpan.Zero, result.ExpiresAtUtc.Offset);
    }

    [Fact]
    public void Parse_AcceptsStringUnixExpiresOn()
    {
        const string json = """
            {
              "accessToken": "token-abc",
              "expires_on": "1796661912"
            }
            """;

        var result = AzureCliTokenParser.Parse(json);

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796661912), result.ExpiresAtUtc);
        Assert.Equal("Bearer", result.TokenType);
    }

    [Fact]
    public void Parse_FallsBackToIsoExpiresOnWithExplicitOffset()
    {
        const string json = """
            {
              "accessToken": "token-offset",
              "expiresOn": "2026-12-07T19:45:12+02:00"
            }
            """;

        var result = AzureCliTokenParser.Parse(json);

        Assert.Equal(new DateTimeOffset(2026, 12, 7, 17, 45, 12, TimeSpan.Zero), result.ExpiresAtUtc);
    }

    [Fact]
    public async Task GetAccessTokenAsync_FallsBackToNaiveExpiresOnUsingTimeProviderLocalTimeZone()
    {
        const string json = """
            {
              "accessToken": "token-naive",
              "expiresOn": "2026-12-07 19:45:12.000000"
            }
            """;

        var customTimeZone = TimeZoneInfo.CreateCustomTimeZone("Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02");
        var timeProvider = new FixedTimeProvider(customTimeZone);
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(0, json, string.Empty)));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"), timeProvider);

        var result = await provider.GetAccessTokenAsync();

        Assert.Equal(new DateTimeOffset(2026, 12, 7, 17, 45, 12, TimeSpan.Zero), result.ExpiresAtUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not valid json")]
    [InlineData("[]")]
    [InlineData("""{"expires_on": 1796661912}""")]
    [InlineData("""{"accessToken": "   ", "expires_on": 1796661912}""")]
    [InlineData("""{"accessToken": "abc"}""")]
    [InlineData("""{"accessToken": "abc", "expiresOn": "not-a-date"}""")]
    public void Parse_InvalidPayload_ThrowsTransientAuthException(string payload)
    {
        var ex = Assert.Throws<AzdoAuthException>(() => AzureCliTokenParser.Parse(payload));
        Assert.Equal(AuthFailureKind.TransientError, ex.FailureKind);
    }

    [Fact]
    public void AccessTokenResult_ToString_RedactsAccessToken()
    {
        var token = new AccessTokenResult(
            AccessToken: "super-secret-bearer-token-value",
            ExpiresAtUtc: new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero),
            TokenType: "Bearer",
            TenantId: "tenant-1",
            Subscription: "sub-1");

        var text = token.ToString();

        Assert.DoesNotContain("super-secret-bearer-token-value", text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetAccessTokenAsync_InvokesResolvedAzCliWithExpectedArgumentsAndTimeout()
    {
        const string expectedPath = @"C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin\az.cmd";
        var configuredTimeout = TimeSpan.FromSeconds(22);
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(
            0,
            """{"accessToken":"tok-1","expires_on":1796665512}""",
            string.Empty)));
        var provider = new AzureCliTokenProvider(
            runner,
            new FixedResolver(expectedPath),
            commandTimeout: configuredTimeout);

        var result = await provider.GetAccessTokenAsync();

        Assert.Equal("tok-1", result.AccessToken);
        var captured = Assert.Single(runner.Requests);
        Assert.Equal(expectedPath, captured.FileName);
        Assert.Equal(
            [
                "account",
                "get-access-token",
                "--resource",
                AzureCliTokenProvider.AzureDevOpsResourceId,
                "--output",
                "json"
            ],
            captured.Arguments);
        Assert.Equal(configuredTimeout, captured.Timeout);
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenRunnerTimesOut_ThrowsTransientAuthException()
    {
        var runner = new FakeProcessRunner(_ => Task.FromException<ProcessRunResult>(new TimeoutException("timed out")));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"));

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());

        Assert.Equal(AuthFailureKind.TransientError, ex.FailureKind);
        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenPreCancelled_ThrowsOperationCanceledExceptionWithoutRunningProcess()
    {
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(0, "{}", string.Empty)));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAccessTokenAsync(cts.Token));
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenCancelledMidFlight_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var runner = new FakeProcessRunner(async ct =>
        {
            cts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new ProcessRunResult(0, string.Empty, string.Empty);
        });
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAccessTokenAsync(cts.Token));
    }

    [Fact]
    public async Task HiddenProcessRunner_ExecutesHiddenCommandAndCapturesStdout()
    {
        var runner = new HiddenProcessRunner();
        var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var result = await runner.RunAsync(
            new ProcessRunRequest(cmdPath, ["/d", "/c", "echo addor-ok"], TimeSpan.FromSeconds(5)));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("addor-ok", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HiddenProcessRunner_KillsProcessAndThrowsTimeoutExceptionPromptly()
    {
        var runner = new HiddenProcessRunner();
        var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            runner.RunAsync(
                new ProcessRunRequest(cmdPath, ["/d", "/c", "ping -n 6 127.0.0.1 >nul"], TimeSpan.FromMilliseconds(150))));

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected prompt timeout, took {sw.Elapsed}.");
    }

    [Fact]
    public void AzCliExecutableResolver_FindsAzCmdOnQuotedPath()
    {
        const string expected = @"C:\Tools\Azure CLI\az.cmd";
        var resolver = new AzCliExecutableResolver(
            name => name == "PATH" ? @"C:\Windows\System32;""C:\Tools\Azure CLI""" : null,
            path => string.Equals(path, expected, StringComparison.OrdinalIgnoreCase));

        var resolved = resolver.ResolveExecutablePath();

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void AzCliExecutableResolver_FallsBackToProgramFilesInstallDirectory()
    {
        const string expected = @"C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin\az.cmd";
        var resolver = new AzCliExecutableResolver(
            name => name switch
            {
                "PATH" => @"C:\Windows\System32",
                "ProgramFiles" => @"C:\Program Files",
                _ => null
            },
            path => string.Equals(path, expected, StringComparison.OrdinalIgnoreCase));

        var resolved = resolver.ResolveExecutablePath();

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void AzCliExecutableResolver_ReturnsNullWhenAbsentEverywhere()
    {
        var resolver = new AzCliExecutableResolver(_ => null, _ => false);

        Assert.Null(resolver.ResolveExecutablePath());
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenExecutableMissing_ThrowsAzCliNotFound()
    {
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(0, string.Empty, string.Empty)));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(null));

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());

        Assert.Equal(AuthFailureKind.AzCliNotFound, ex.FailureKind);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task GetAccessTokenAsync_WhenRunnerThrowsFileNotFoundOrWin32NotFound_ThrowsAzCliNotFound()
    {
        var fileNotFoundProvider = new AzureCliTokenProvider(
            new FakeProcessRunner(_ => Task.FromException<ProcessRunResult>(new FileNotFoundException("missing"))),
            new FixedResolver(@"C:\az\az.cmd"));

        var ex1 = await Assert.ThrowsAsync<AzdoAuthException>(() => fileNotFoundProvider.GetAccessTokenAsync());
        Assert.Equal(AuthFailureKind.AzCliNotFound, ex1.FailureKind);

        var win32NotFoundProvider = new AzureCliTokenProvider(
            new FakeProcessRunner(_ => Task.FromException<ProcessRunResult>(new Win32Exception(2))),
            new FixedResolver(@"C:\az\az.cmd"));

        var ex2 = await Assert.ThrowsAsync<AzdoAuthException>(() => win32NotFoundProvider.GetAccessTokenAsync());
        Assert.Equal(AuthFailureKind.AzCliNotFound, ex2.FailureKind);
    }

    [Theory]
    [InlineData("ERROR: AADSTS50076: Due to a configuration change made by your administrator, you must use multi-factor authentication.")]
    [InlineData("ERROR: AADSTS700082: The refresh token has expired due to inactivity.")]
    [InlineData("ERROR: AADSTS70043: The refresh token has expired or is invalid due to sign-in frequency checks.")]
    [InlineData("ERROR: AADSTS50173: The provided grant has expired due to it being revoked.")]
    [InlineData("ERROR: InteractionRequired: Interactive authentication is needed.")]
    [InlineData("ERROR: The refresh token has expired. Please run 'az login'.")]
    [InlineData("ERROR: AADSTS50076: MFA required. Please run 'az login'.")]
    public async Task GetAccessTokenAsync_ClassifiesMfaAndExpiredSessionErrors(string stderr)
    {
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(1, string.Empty, stderr)));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"));

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());

        Assert.Equal(AuthFailureKind.MfaOrSessionExpired, ex.FailureKind);
        Assert.Equal(1, ex.ExitCode);
        Assert.Equal(stderr, ex.RawError);
    }

    [Theory]
    [InlineData("ERROR: Please run 'az login' to setup account.")]
    [InlineData("ERROR: No subscription found. Run 'az account set' or 'az login'.")]
    [InlineData("ERROR: No active account found.")]
    public async Task GetAccessTokenAsync_ClassifiesNotLoggedInErrors(string stderr)
    {
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(1, string.Empty, stderr)));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"));

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());

        Assert.Equal(AuthFailureKind.NotLoggedIn, ex.FailureKind);
        Assert.Equal(1, ex.ExitCode);
    }

    [Theory]
    [InlineData("ERROR: ConnectionError: Max retries exceeded with url")]
    [InlineData("ERROR: 503 Service Unavailable")]
    [InlineData("")]
    public async Task GetAccessTokenAsync_ClassifiesTransientErrors(string stderr)
    {
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(1, string.Empty, stderr)));
        var provider = new AzureCliTokenProvider(runner, new FixedResolver(@"C:\az\az.cmd"));

        var ex = await Assert.ThrowsAsync<AzdoAuthException>(() => provider.GetAccessTokenAsync());

        Assert.Equal(AuthFailureKind.TransientError, ex.FailureKind);
        Assert.Equal(1, ex.ExitCode);
    }

    [Fact]
    public void AppHostBuilder_RegistersCachingTokenProviderAndAuthServices()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        using var host = AppHostBuilder.BuildHost([], _tempDir, configPath);

        var innerProvider = host.Services.GetRequiredService<AzureCliTokenProvider>();
        var tokenProvider = host.Services.GetRequiredService<IAzdoTokenProvider>();
        var cachingProvider = host.Services.GetRequiredService<ICachingAzdoTokenProvider>();
        var authStateTracker = host.Services.GetRequiredService<IAuthStateTracker>();
        using var authHandler = host.Services.GetRequiredService<AzdoAuthDelegatingHandler>();

        Assert.NotNull(innerProvider);
        Assert.IsType<CachingAzdoTokenProvider>(tokenProvider);
        Assert.Same(tokenProvider, cachingProvider);
        Assert.IsType<AuthStateTracker>(authStateTracker);
        Assert.Equal(AuthState.Unknown, authHandler.CurrentAuthState);
    }

    [Fact]
    public async Task GetAccessTokenAsync_AppendsTenantArgumentWhenConfigured()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var configService = new JsonConfigService(configPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AzureTenant = "my-custom-tenant-id"
        });

        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(
            ExitCode: 0,
            StandardOutput: """{"accessToken":"token-123","expiresOn":"2099-01-01 00:00:00.000000"}""",
            StandardError: string.Empty)));

        var provider = new AzureCliTokenProvider(
            runner,
            new FixedResolver(@"C:\az.cmd"),
            configService: configService);

        var token = await provider.GetAccessTokenAsync();

        Assert.Equal("token-123", token.AccessToken);
        var request = Assert.Single(runner.Requests);
        Assert.Equal(
            [
                "account",
                "get-access-token",
                "--resource",
                AzureCliTokenProvider.AzureDevOpsResourceId,
                "--output",
                "json",
                "--tenant",
                "my-custom-tenant-id"
            ],
            request.Arguments);
    }

    [Fact]
    public void BuildLoginArguments_IncludesTenantAndAllowNoSubscriptionsWhenConfigured()
    {
        Assert.Equal("login", AzureCliLoginLauncher.BuildLoginArguments(null));
        Assert.Equal("login", AzureCliLoginLauncher.BuildLoginArguments("   "));
        Assert.Equal(
            "login --tenant \"contoso.onmicrosoft.com\" --allow-no-subscriptions",
            AzureCliLoginLauncher.BuildLoginArguments(" contoso.onmicrosoft.com "));
    }

    [Fact]
    public async Task CachingProvider_InvalidatesTokenWhenAzureTenantChanges()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var configService = new JsonConfigService(configPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AzureTenant = "tenant-a"
        });

        var callCount = 0;
        var runner = new FakeProcessRunner(_ =>
        {
            callCount++;
            return Task.FromResult(new ProcessRunResult(
                ExitCode: 0,
                StandardOutput: $"{{\"accessToken\":\"token-{callCount}\",\"expiresOn\":\"2099-01-01 00:00:00.000000\"}}",
                StandardError: string.Empty));
        });

        var inner = new AzureCliTokenProvider(
            runner,
            new FixedResolver(@"C:\az.cmd"),
            configService: configService);
        using var caching = new CachingAzdoTokenProvider(inner, configService: configService);

        var first = await caching.GetAccessTokenAsync();
        var cached = await caching.GetAccessTokenAsync();
        Assert.Equal("token-1", first.AccessToken);
        Assert.Equal("token-1", cached.AccessToken);
        Assert.Equal(1, callCount);

        configService.Save(configService.Current with { AzureTenant = "tenant-b" });

        var afterChange = await caching.GetAccessTokenAsync();
        Assert.Equal("token-2", afterChange.AccessToken);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task AzureTenantService_ListsAndSortsTenants()
    {
        var runner = new FakeProcessRunner(_ => Task.FromResult(new ProcessRunResult(
            ExitCode: 0,
            StandardOutput: """
                [
                  {"tenantId":"t-2","displayName":"Zeta Org","defaultDomain":"zeta.onmicrosoft.com"},
                  {"tenantId":"t-1","displayName":"Alpha Org","defaultDomain":"alpha.onmicrosoft.com"}
                ]
                """,
            StandardError: string.Empty)));

        var service = new AzureTenantService(runner, new FixedResolver(@"C:\az.cmd"));

        var result = await service.ListTenantsAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Tenants.Count);
        Assert.Equal("t-1", result.Tenants[0].TenantId);
        Assert.Equal("Alpha Org", result.Tenants[0].DisplayName);
        Assert.Equal("t-2", result.Tenants[1].TenantId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeProcessRunner(Func<CancellationToken, Task<ProcessRunResult>> handler) : IProcessRunner
    {
        public List<ProcessRunRequest> Requests { get; } = [];

        public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return handler(cancellationToken);
        }
    }

    private sealed class FixedResolver(string? path) : IAzCliExecutableResolver
    {
        public string? ResolveExecutablePath() => path;
    }

    private sealed class FixedTimeProvider(TimeZoneInfo localTimeZone) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone { get; } = localTimeZone;
    }
}
