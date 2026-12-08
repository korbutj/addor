using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.PullRequests;
using Addor.Reliability;
using Addor.Core.Reliability;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class ResilientPollingTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const string OrgUrl = "https://dev.azure.com/contoso";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-resilient-tests-{Guid.NewGuid():N}");

    [Fact]
    public void RetryAfterParser_ParsesDeltaSecondsHttpDateInvalidAndCapsAtMaxDelay()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        // Integer and double delta-seconds
        Assert.True(RetryAfterParser.TryParse("45", now, out var intDelay));
        Assert.Equal(TimeSpan.FromSeconds(45), intDelay);

        Assert.True(RetryAfterParser.TryParse(" 2.5 ", now, out var doubleDelay));
        Assert.Equal(TimeSpan.FromSeconds(2.5), doubleDelay);

        Assert.True(RetryAfterParser.TryParse("0", now, out var zeroDelay));
        Assert.Equal(TimeSpan.Zero, zeroDelay);

        // Future and past HTTP-date
        var futureDate = now.AddSeconds(90).ToString("r");
        Assert.True(RetryAfterParser.TryParse(futureDate, now, out var futureDelay));
        Assert.Equal(TimeSpan.FromSeconds(90), futureDelay);

        var pastDate = now.AddMinutes(-5).ToString("r");
        Assert.True(RetryAfterParser.TryParse(pastDate, now, out var pastDelay));
        Assert.Equal(TimeSpan.Zero, pastDelay);

        // Max delay cap
        Assert.True(RetryAfterParser.TryParse("600", now, out var cappedDelta, TimeSpan.FromMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(2), cappedDelta);

        Assert.True(RetryAfterParser.TryParse(now.AddMinutes(10).ToString("r"), now, out var cappedDate, TimeSpan.FromMinutes(3)));
        Assert.Equal(TimeSpan.FromMinutes(3), cappedDate);

        // Invalid values
        Assert.False(RetryAfterParser.TryParse((string?)null, now, out _));
        Assert.False(RetryAfterParser.TryParse("", now, out _));
        Assert.False(RetryAfterParser.TryParse("   ", now, out _));
        Assert.False(RetryAfterParser.TryParse("not-a-delay", now, out _));
        Assert.False(RetryAfterParser.TryParse("-10", now, out _));
        Assert.False(RetryAfterParser.TryParse("NaN", now, out _));

        // HttpResponseHeaders (Delta, Date, and raw fallback)
        using var deltaResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        deltaResponse.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        Assert.True(RetryAfterParser.TryParse(deltaResponse.Headers, now, out var headerDelta));
        Assert.Equal(TimeSpan.FromSeconds(30), headerDelta);

        using var dateResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        dateResponse.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(75));
        Assert.True(RetryAfterParser.TryParse(dateResponse.Headers, now, out var headerDate));
        Assert.Equal(TimeSpan.FromSeconds(75), headerDate);

        using var rawResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        rawResponse.Headers.TryAddWithoutValidation("Retry-After", "12.5");
        Assert.True(RetryAfterParser.TryParse(rawResponse.Headers, now, out var rawHeaderDelay));
        Assert.Equal(TimeSpan.FromSeconds(12.5), rawHeaderDelay);

        Assert.False(RetryAfterParser.TryParse((HttpResponseHeaders?)null, now, out _));
    }

    [Fact]
    public void TransientFaultClassifier_ClassifiesExceptionsAndFormatsDegradedDetails()
    {
        using var callerCts = new CancellationTokenSource();

        Assert.False(TransientFaultClassifier.IsTransient(null));
        Assert.False(TransientFaultClassifier.IsTransient(new AzdoAuthException(AuthFailureKind.NotLoggedIn, "Not logged in")));
        Assert.False(TransientFaultClassifier.IsTransient(new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized)));
        Assert.False(TransientFaultClassifier.IsTransient(new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)));
        Assert.False(TransientFaultClassifier.IsTransient(new HttpRequestException("Not Found", null, HttpStatusCode.NotFound)));
        Assert.False(TransientFaultClassifier.IsTransient(new InvalidOperationException("Boom")));

        Assert.True(TransientFaultClassifier.IsTransient(new TransientHttpException("429", null, HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(20))));
        Assert.True(TransientFaultClassifier.IsTransient(new HttpRequestException("Network drop")));
        Assert.True(TransientFaultClassifier.IsTransient(new HttpRequestException("429", null, HttpStatusCode.TooManyRequests)));
        Assert.True(TransientFaultClassifier.IsTransient(new HttpRequestException("408", null, HttpStatusCode.RequestTimeout)));
        Assert.True(TransientFaultClassifier.IsTransient(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable)));
        Assert.True(TransientFaultClassifier.IsTransient(new TimeoutException("Timed out")));
        Assert.True(TransientFaultClassifier.IsTransient(new TaskCanceledException("HTTP timeout"), callerCts.Token));
        Assert.True(TransientFaultClassifier.IsTransient(new Exception("Wrapper", new HttpRequestException("Inner drop"))));

        callerCts.Cancel();
        Assert.False(TransientFaultClassifier.IsTransient(new TaskCanceledException("Caller cancelled"), callerCts.Token));

        var wrapped = new Exception("Outer", new TransientHttpException("429", null, HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(45)));
        Assert.True(TransientFaultClassifier.TryExtractRetryAfter(wrapped, out var extracted));
        Assert.Equal(TimeSpan.FromSeconds(45), extracted);

        Assert.Equal(
            "Rate limited (429), retry in 45s",
            TransientFaultClassifier.FormatDegradedDetail(wrapped, TimeSpan.FromSeconds(45)));
        Assert.Equal(
            "AzDO 503 error, retry in 10s",
            TransientFaultClassifier.FormatDegradedDetail(
                new TransientHttpException("503", null, HttpStatusCode.ServiceUnavailable),
                TimeSpan.FromSeconds(10)));
        Assert.Equal(
            "Request timed out, retry in 2m",
            TransientFaultClassifier.FormatDegradedDetail(
                new TransientHttpException("Timeout", null, null, isTimeout: true),
                TimeSpan.FromMinutes(2)));
        Assert.Equal(
            "Offline / network error, retry in 5s",
            TransientFaultClassifier.FormatDegradedDetail(
                new HttpRequestException("DNS failure"),
                TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void PollingBackoffState_ExponentialBackoffJitterRetryAfterAndResetBehaveCorrectly()
    {
        // Exponential progression without jitter: 5s -> 10s -> 20s -> 40s -> 80s -> 160s -> 300s (cap)
        var noJitter = new PollingBackoffState(jitterFactor: 0.0);
        Assert.False(noJitter.IsDegraded);
        Assert.Equal(0, noJitter.ConsecutiveFailures);
        Assert.Null(noJitter.CurrentBackoffDelay);

        var expectedSeconds = new[] { 5, 10, 20, 40, 80, 160, 300, 300 };
        foreach (var sec in expectedSeconds)
        {
            var delay = noJitter.RecordFailure();
            Assert.Equal(TimeSpan.FromSeconds(sec), delay);
            Assert.Equal(delay, noJitter.CurrentBackoffDelay);
            Assert.True(noJitter.IsDegraded);
        }

        Assert.Equal(expectedSeconds.Length, noJitter.ConsecutiveFailures);
        Assert.True(noJitter.RecordSuccess());
        Assert.False(noJitter.IsDegraded);
        Assert.Equal(0, noJitter.ConsecutiveFailures);
        Assert.Null(noJitter.CurrentBackoffDelay);
        Assert.False(noJitter.RecordSuccess());

        // Jitter bounds with deterministic random provider
        var minJitter = new PollingBackoffState(
            baseDelay: TimeSpan.FromSeconds(10),
            maxDelay: TimeSpan.FromMinutes(5),
            jitterFactor: 0.2,
            randomDoubleProvider: () => 0.0);
        Assert.Equal(TimeSpan.FromSeconds(8), minJitter.RecordFailure());

        var midJitter = new PollingBackoffState(
            baseDelay: TimeSpan.FromSeconds(10),
            maxDelay: TimeSpan.FromMinutes(5),
            jitterFactor: 0.2,
            randomDoubleProvider: () => 0.5);
        Assert.Equal(TimeSpan.FromSeconds(10), midJitter.RecordFailure());

        var maxJitter = new PollingBackoffState(
            baseDelay: TimeSpan.FromSeconds(10),
            maxDelay: TimeSpan.FromMinutes(5),
            jitterFactor: 0.2,
            randomDoubleProvider: () => 0.999999);
        var maxDelaySample = maxJitter.RecordFailure();
        Assert.InRange(maxDelaySample.TotalSeconds, 11.99, 12.0);

        // Retry-After override and cap at DefaultMaxRetryAfterDelay (15m)
        var retryState = new PollingBackoffState();
        Assert.Equal(TimeSpan.Zero, retryState.RecordFailure(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(45), retryState.RecordFailure(TimeSpan.FromSeconds(45)));
        Assert.Equal(PollingBackoffState.DefaultMaxRetryAfterDelay, retryState.RecordFailure(TimeSpan.FromHours(1)));
        retryState.Reset();
        Assert.False(retryState.IsDegraded);
        Assert.Equal(0, retryState.ConsecutiveFailures);
        Assert.Null(retryState.CurrentBackoffDelay);
    }

    [Fact]
    public async Task ResilientHttpDelegatingHandler_Retries503AndNetworkDropsAndClonesPostBody()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var attempts = 0;
        var capturedBodies = new List<string>();
        var capturedContentTypes = new List<string?>();

        var inner = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
            capturedBodies.Add(body);
            capturedContentTypes.Add(req.Content?.Headers.ContentType?.ToString());

            var current = Interlocked.Increment(ref attempts);
            return current switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                2 => throw new HttpRequestException("Simulated VPN drop"),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                }
            };
        });

        using var handler = new ResilientHttpDelegatingHandler(
            timeProvider: timeProvider,
            maxRetries: 2,
            baseRetryDelay: TimeSpan.FromMilliseconds(500),
            maxInRequestRetryDelay: TimeSpan.FromSeconds(10),
            jitterFactor: 0.0,
            logger: NullLogger<ResilientHttpDelegatingHandler>.Instance)
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://dev.azure.com/contoso/_apis/wit/wiql")
        {
            Content = new StringContent("{\"query\":\"SELECT [System.Id]\"}", Encoding.UTF8, "application/json")
        };

        var sendTask = client.SendAsync(request);

        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromMilliseconds(500));

        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        using var response = await sendTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, attempts);
        Assert.Equal(3, capturedBodies.Count);
        Assert.All(capturedBodies, b => Assert.Equal("{\"query\":\"SELECT [System.Id]\"}", b));
        Assert.All(capturedContentTypes, ct => Assert.Contains("application/json", ct, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ResilientHttpDelegatingHandler_HandlesTimeoutsCancellationRetryAfterAndNonTransientStatuses()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));

        // 1. Exhausted timeout throws TransientHttpException(IsTimeout = true)
        var timeoutAttempts = 0;
        var timeoutInner = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref timeoutAttempts);
            throw new TaskCanceledException("HttpClient internal timeout");
        });

        using (var timeoutHandler = new ResilientHttpDelegatingHandler(
            timeProvider: timeProvider,
            maxRetries: 1,
            baseRetryDelay: TimeSpan.FromMilliseconds(200),
            jitterFactor: 0.0)
        {
            InnerHandler = timeoutInner
        })
        using (var client = new HttpClient(timeoutHandler))
        {
            var task = client.GetAsync("https://dev.azure.com/contoso/_apis/connectionData");
            await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
            timeProvider.Advance(TimeSpan.FromMilliseconds(200));

            var ex = await Assert.ThrowsAsync<TransientHttpException>(() => task);
            Assert.True(ex.IsTimeout);
            Assert.Equal(2, timeoutAttempts);
        }

        // 2. Caller cancellation does NOT retry
        using var callerCts = new CancellationTokenSource();
        var cancelAttempts = 0;
        var cancelInner = new StubHttpMessageHandler((_, ct) =>
        {
            Interlocked.Increment(ref cancelAttempts);
            callerCts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using (var cancelHandler = new ResilientHttpDelegatingHandler(timeProvider: timeProvider, maxRetries: 2)
        {
            InnerHandler = cancelInner
        })
        using (var client = new HttpClient(cancelHandler))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.GetAsync("https://dev.azure.com/contoso/_apis/connectionData", callerCts.Token));
            Assert.Equal(1, cancelAttempts);
        }

        // 3. Short Retry-After (2s <= 10s) retries in-request; long Retry-After (45s > 10s) throws immediately with RetryAfter preserved
        var short429Attempts = 0;
        var short429Inner = new StubHttpMessageHandler((_, _) =>
        {
            var attempt = Interlocked.Increment(ref short429Attempts);
            if (attempt == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return Task.FromResult(r);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using (var short429Handler = new ResilientHttpDelegatingHandler(
            timeProvider: timeProvider,
            maxRetries: 2,
            maxInRequestRetryDelay: TimeSpan.FromSeconds(10),
            jitterFactor: 0.0)
        {
            InnerHandler = short429Inner
        })
        using (var client = new HttpClient(short429Handler))
        {
            var task = client.GetAsync("https://dev.azure.com/contoso/_apis/projects");
            await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            Assert.False(task.IsCompleted);
            timeProvider.Advance(TimeSpan.FromSeconds(1));

            using var resp = await task;
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(2, short429Attempts);
        }

        var long429Attempts = 0;
        var long429Inner = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref long429Attempts);
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return Task.FromResult(r);
        });

        using (var long429Handler = new ResilientHttpDelegatingHandler(
            timeProvider: timeProvider,
            maxRetries: 2,
            maxInRequestRetryDelay: TimeSpan.FromSeconds(10))
        {
            InnerHandler = long429Inner
        })
        using (var client = new HttpClient(long429Handler))
        {
            var ex = await Assert.ThrowsAsync<TransientHttpException>(() =>
                client.GetAsync("https://dev.azure.com/contoso/_apis/projects"));
            Assert.True(ex.IsRateLimited);
            Assert.Equal(TimeSpan.FromSeconds(45), ex.RetryAfter);
            Assert.Equal(1, long429Attempts);
        }

        // 4. Non-transient statuses (401, 403, 404) are never retried
        foreach (var code in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound })
        {
            var count = 0;
            var nonTransientInner = new StubHttpMessageHandler((_, _) =>
            {
                Interlocked.Increment(ref count);
                return Task.FromResult(new HttpResponseMessage(code));
            });

            using var nonTransientHandler = new ResilientHttpDelegatingHandler(timeProvider: timeProvider, maxRetries: 2)
            {
                InnerHandler = nonTransientInner
            };
            using var client = new HttpClient(nonTransientHandler);
            using var resp = await client.GetAsync("https://dev.azure.com/contoso/_apis/projects");
            Assert.Equal(code, resp.StatusCode);
            Assert.Equal(1, count);
        }
    }

    [Fact]
    public void PollingHealthCoordinator_UpdatesTrayWithoutAlertsAndRespectsPausedAndAuthExpired()
    {
        var tray = new FakeTrayController();
        var coordinator = new PollingHealthCoordinator(tray, NullLogger<PollingHealthCoordinator>.Instance);

        coordinator.ReportTransientFailure(
            "WorkItemMentions",
            new TransientHttpException("429", null, HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(45)),
            TimeSpan.FromSeconds(45));

        Assert.True(coordinator.IsDegraded);
        Assert.Equal(TrayStatus.Degraded, tray.CurrentStatus);
        Assert.Equal("Rate limited (429), retry in 45s", tray.LastDetail);
        Assert.Equal(0, tray.WarningAlertCount);

        var formatted = TrayTooltipFormatter.Format(
            TrayStatus.Degraded,
            snoozeUntil: null,
            TimeZoneInfo.Utc,
            DateTimeOffset.UtcNow,
            tray.LastDetail,
            unreadCount: 2);
        Assert.Equal("Addor - Rate limited (429), retry in 45s (2 unread)", formatted);

        // Second source fails; first recovers -> stays Degraded with second source's detail
        coordinator.ReportTransientFailure(
            "PullRequests",
            new HttpRequestException("VPN dropped"),
            TimeSpan.FromSeconds(10));
        coordinator.ReportSuccess("WorkItemMentions");

        Assert.True(coordinator.IsDegraded);
        Assert.Equal(TrayStatus.Degraded, tray.CurrentStatus);
        Assert.Equal("Offline / network error, retry in 10s", tray.LastDetail);

        // Second source recovers -> restores Healthy
        coordinator.ReportSuccess("PullRequests");
        Assert.False(coordinator.IsDegraded);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);
        Assert.Equal(0, tray.WarningAlertCount);

        // Never overrides Paused or AuthExpired
        tray.SetStatus(TrayStatus.Paused);
        coordinator.ReportTransientFailure("WorkItemMentions", new TimeoutException(), TimeSpan.FromSeconds(5));
        Assert.Equal(TrayStatus.Paused, tray.CurrentStatus);
        coordinator.ReportSuccess("WorkItemMentions");
        Assert.Equal(TrayStatus.Paused, tray.CurrentStatus);

        tray.SetStatus(TrayStatus.AuthExpired, "Sign-in required");
        coordinator.ReportTransientFailure("PullRequests", new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable), TimeSpan.FromSeconds(5));
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
        coordinator.ReportSuccess("PullRequests");
        Assert.Equal(TrayStatus.AuthExpired, tray.CurrentStatus);
    }

    [Fact]
    public async Task WorkItemMentionPoller_RespectsRetryAfterAndExponentialBackoffThenResetsOnSuccess()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "wi-seen.json"), timeProvider);
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 30
        });
        var tray = new FakeTrayController();
        var healthReporter = new PollingHealthCoordinator(tray);
        var backoffState = new PollingBackoffState(jitterFactor: 0.0);

        var attempt = 0;
        var apiClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = (_, _, _) =>
            {
                var current = Interlocked.Increment(ref attempt);
                return current switch
                {
                    1 => throw new TransientHttpException("429", null, HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(45)),
                    2 => throw new HttpRequestException("Network drop"),
                    3 => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
                    _ => Task.FromResult<IReadOnlyList<int>>([])
                };
            }
        };

        using var poller = new WorkItemMentionPoller(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            apiClient,
            new WorkItemMentionExtractor(),
            store,
            timeProvider,
            NullLogger<WorkItemMentionPoller>.Instance,
            backoffState,
            healthReporter);

        var pollSignal = new PollSignalQueue();
        var outcomes = new ConcurrentQueue<WorkItemPollResult>();
        poller.PollCompleted += (_, args) =>
        {
            outcomes.Enqueue(args.Result);
            pollSignal.Release();
        };

        await poller.StartAsync();

        // Poll 1: immediate -> 429 with Retry-After: 45s
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r1));
        Assert.Equal(WorkItemPollOutcome.Failed, r1!.Outcome);
        Assert.Equal(1, poller.ConsecutiveTransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(45), poller.CurrentBackoffDelay);
        Assert.Equal(TrayStatus.Degraded, tray.CurrentStatus);
        Assert.Equal("Rate limited (429), retry in 45s", tray.LastDetail);

        // Advancing normal 30s interval must NOT trigger poll while Retry-After (45s) is pending
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(30);
        Assert.Equal(1, Volatile.Read(ref attempt));

        // Remaining 15s triggers Poll 2 -> network drop -> exponential backoff 2^1 * 5s = 10s
        timeProvider.Advance(TimeSpan.FromSeconds(15));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r2));
        Assert.Equal(WorkItemPollOutcome.Failed, r2!.Outcome);
        Assert.Equal(2, poller.ConsecutiveTransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(10), poller.CurrentBackoffDelay);

        // Advancing 10s triggers Poll 3 -> 503 -> exponential backoff 2^2 * 5s = 20s
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r3));
        Assert.Equal(WorkItemPollOutcome.Failed, r3!.Outcome);
        Assert.Equal(3, poller.ConsecutiveTransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(20), poller.CurrentBackoffDelay);
        Assert.Equal("AzDO 503 error, retry in 20s", tray.LastDetail);

        // Advancing 20s triggers Poll 4 -> succeeds -> resets backoff & restores Healthy
        timeProvider.Advance(TimeSpan.FromSeconds(20));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r4));
        Assert.Equal(WorkItemPollOutcome.Seeded, r4!.Outcome);
        Assert.Equal(0, poller.ConsecutiveTransientFailures);
        Assert.Null(poller.CurrentBackoffDelay);
        Assert.False(healthReporter.IsDegraded);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);

        // Normal 30s interval resumes
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r5));
        Assert.Equal(WorkItemPollOutcome.Succeeded, r5!.Outcome);
        Assert.Equal(0, tray.WarningAlertCount);

        await poller.StopAsync();
    }

    [Fact]
    public async Task PullRequestPollingService_RespectsRetryAfterAndExponentialBackoffThenResetsOnSuccess()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "pr-seen.json"), timeProvider);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 30
        });
        var tray = new FakeTrayController();
        var healthReporter = new PollingHealthCoordinator(tray);
        var backoffState = new PollingBackoffState(jitterFactor: 0.0);

        var attempt = 0;
        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
            {
                var current = Interlocked.Increment(ref attempt);
                return current switch
                {
                    1 => throw new TransientHttpException("429", null, HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(45)),
                    2 => throw new HttpRequestException("Network drop"),
                    3 => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable),
                    _ => Task.FromResult<IReadOnlyList<PullRequestInfo>>([])
                };
            }
        };

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker,
            timeProvider,
            logger: NullLogger<PullRequestPollingService>.Instance,
            backoffState: backoffState,
            healthReporter: healthReporter);

        var pollSignal = new PollSignalQueue();
        var outcomes = new ConcurrentQueue<PullRequestPollResult>();
        service.PollCompleted += (_, args) =>
        {
            outcomes.Enqueue(args.Result);
            pollSignal.Release();
        };

        await service.StartAsync();

        // Poll 1: 429 with Retry-After 45s
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r1));
        Assert.Equal(PullRequestPollOutcome.Failed, r1!.Outcome);
        Assert.Equal(1, service.ConsecutiveTransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(45), service.CurrentBackoffDelay);
        Assert.Equal(TrayStatus.Degraded, tray.CurrentStatus);

        // 30s does not poll early
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(30);
        Assert.Equal(1, Volatile.Read(ref attempt));

        // +15s -> Poll 2 fails with network drop -> 10s backoff
        timeProvider.Advance(TimeSpan.FromSeconds(15));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r2));
        Assert.Equal(PullRequestPollOutcome.Failed, r2!.Outcome);
        Assert.Equal(2, service.ConsecutiveTransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(10), service.CurrentBackoffDelay);

        // +10s -> Poll 3 fails with 503 -> 20s backoff
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r3));
        Assert.Equal(PullRequestPollOutcome.Failed, r3!.Outcome);
        Assert.Equal(3, service.ConsecutiveTransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(20), service.CurrentBackoffDelay);

        // +20s -> Poll 4 succeeds -> resets backoff & restores Healthy
        timeProvider.Advance(TimeSpan.FromSeconds(20));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        await timeProvider.WaitForTimerArmedAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r4));
        Assert.Equal(PullRequestPollOutcome.Seeded, r4!.Outcome);
        Assert.Equal(0, service.ConsecutiveTransientFailures);
        Assert.Null(service.CurrentBackoffDelay);
        Assert.False(healthReporter.IsDegraded);
        Assert.Equal(TrayStatus.Healthy, tray.CurrentStatus);

        // +30s -> normal interval resumed
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await pollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcomes.TryDequeue(out var r5));
        Assert.Equal(PullRequestPollOutcome.Succeeded, r5!.Outcome);
        Assert.Equal(0, tray.WarningAlertCount);

        await service.StopAsync();
    }

    [Fact]
    public void AppHostBuilder_RegistersPollingHealthReporterAndResilientHttpHandler()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var notifPath = Path.Combine(_tempDir, "notif.json");

        using var host = AppHostBuilder.BuildHost([], _tempDir, configPath, seenPath, notifPath);

        var reporter = host.Services.GetRequiredService<IPollingHealthReporter>();
        var handler1 = host.Services.GetRequiredService<ResilientHttpDelegatingHandler>();
        var handler2 = host.Services.GetRequiredService<ResilientHttpDelegatingHandler>();
        var httpClient = host.Services.GetRequiredService<HttpClient>();

        Assert.IsType<PollingHealthCoordinator>(reporter);
        Assert.False(reporter.IsDegraded);
        Assert.NotSame(handler1, handler2);
        Assert.NotNull(httpClient);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static AzdoUserIdentity CreateIdentity() =>
        new(CurrentUserId, "Current User", "current@contoso.com", OrgUrl, DateTimeOffset.UtcNow);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeTrayController : ITrayController
    {
        public TrayStatus CurrentStatus { get; private set; } = TrayStatus.Healthy;

        public string? LastDetail { get; private set; }

        public int WarningAlertCount { get; private set; }

        public DateTimeOffset? SnoozeUntil => null;

        public string TooltipText => TrayTooltipFormatter.Format(CurrentStatus, null, TimeZoneInfo.Utc, DateTimeOffset.UtcNow, LastDetail);

        public bool IsInitialized => true;

        public event EventHandler<TrayActionEventArgs>? ActionRequested { add { } remove { } }

        public event EventHandler? CheckNowRequested { add { } remove { } }

        public event EventHandler? RecentMentionsRequested { add { } remove { } }

        public event EventHandler? SettingsRequested { add { } remove { } }

        public event EventHandler? RunAzLoginRequested { add { } remove { } }

        public event EventHandler? OpenLogsRequested { add { } remove { } }

        public event EventHandler? ExitRequested { add { } remove { } }

        public event EventHandler<TrayStatusChangedEventArgs>? StatusChanged;

        public event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged { add { } remove { } }

        public void Initialize() { }

        public void SetStatus(TrayStatus status, string? detail = null)
        {
            var prev = CurrentStatus;
            CurrentStatus = status;
            LastDetail = detail;
            StatusChanged?.Invoke(this, new TrayStatusChangedEventArgs(prev, status, null));
        }

        public void Snooze(SnoozePreset preset) { }

        public void SnoozeUntilTime(DateTimeOffset until) { }

        public void ResumeFromSnooze() { }

        public void ShowWarningAlert(string title, string message, TrayAction? clickAction = null) => WarningAlertCount++;

        public void SetAzLoginActionState(bool enabled, string? label = null) { }

        public void Dispose() { }
    }

    private sealed class StubConfigService(AppConfig initialConfig) : IConfigService
    {
        private AppConfig _current = initialConfig;

        public string ConfigFilePath => "in-memory-config.json";

        public AppConfig Current => _current;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public AppConfig Load() => _current;

        public AppConfig Save(AppConfig config)
        {
            Update(config);
            return _current;
        }

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;

        public void Update(AppConfig newConfig)
        {
            var old = _current;
            _current = newConfig;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(old, newConfig));
        }
    }

    private sealed class StubUserIdentityService(AzdoUserIdentity identity) : IUserIdentityService
    {
        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(identity);

        public void Invalidate(string? organizationUrl = null) { }
    }

    private sealed class DelegateWorkItemApiClient : IWorkItemApiClient
    {
        public Func<string, string?, CancellationToken, Task<IReadOnlyList<int>>>? OnQueryRecentMentionWorkItemIdsAsync { get; init; }

        public Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
            string organizationUrl,
            string? project,
            CancellationToken cancellationToken = default) =>
            OnQueryRecentMentionWorkItemIdsAsync is not null
                ? OnQueryRecentMentionWorkItemIdsAsync(organizationUrl, project, cancellationToken)
                : Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
            string organizationUrl,
            string? project,
            IEnumerable<int> workItemIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemMetadata>>([]);

        public Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
            string organizationUrl,
            string project,
            int workItemId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemComment>>([]);
    }

    private sealed class DelegatePrClient : IAzureDevOpsPrClient
    {
        public Func<string, string?, string?, CancellationToken, Task<IReadOnlyList<PullRequestInfo>>>? OnGetActivePullRequestsAsync { get; init; }

        public Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
            string organizationUrl,
            string? project = null,
            string? repositoryId = null,
            CancellationToken cancellationToken = default) =>
            OnGetActivePullRequestsAsync is not null
                ? OnGetActivePullRequestsAsync(organizationUrl, project, repositoryId, cancellationToken)
                : Task.FromResult<IReadOnlyList<PullRequestInfo>>([]);

        public Task<IReadOnlyList<PullRequestThread>> GetPullRequestThreadsAsync(
            string organizationUrl,
            string? project,
            string repositoryId,
            int pullRequestId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PullRequestThread>>([]);
    }

    private sealed class PollSignalQueue
    {
        private readonly SemaphoreSlim _semaphore = new(0);

        public void Release() => _semaphore.Release();

        public async Task WaitNextAsync(TimeSpan timeout)
        {
            var acquired = await _semaphore.WaitAsync(timeout);
            Assert.True(acquired, $"Timed out waiting {timeout} for poll completion signal.");
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly SemaphoreSlim _timerArmedSignal = new(0);
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public async Task WaitForTimerArmedAsync(TimeSpan timeout)
        {
            var acquired = await _timerArmedSignal.WaitAsync(timeout);
            Assert.True(acquired, $"Timed out waiting {timeout} for timer to be armed.");
        }

        public void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

            List<(TimerCallback Callback, object? State)> dueCallbacks = [];
            lock (_lock)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    if (timer.TryFireLocked(_utcNow, out var cb, out var st))
                    {
                        dueCallbacks.Add((cb!, st));
                    }
                }
            }

            foreach (var (callback, state) in dueCallbacks)
            {
                ThreadPool.QueueUserWorkItem(static tuple =>
                {
                    var (cb, st) = ((TimerCallback, object?))tuple!;
                    cb(st);
                }, (callback, state));
            }
        }

        private void SignalTimerArmed() => _timerArmedSignal.Release();

        private void RemoveTimer(ManualTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _nextFireUtc;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool fireImmediately = false;
                bool signalArmed = false;
                lock (owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        _nextFireUtc = null;
                    }
                    else if (dueTime <= TimeSpan.Zero)
                    {
                        _nextFireUtc = period != Timeout.InfiniteTimeSpan && period > TimeSpan.Zero
                            ? owner._utcNow + period
                            : null;
                        fireImmediately = true;
                    }
                    else
                    {
                        _nextFireUtc = owner._utcNow + dueTime;
                        signalArmed = true;
                    }
                }

                if (signalArmed)
                {
                    owner.SignalTimerArmed();
                }

                if (fireImmediately)
                {
                    ThreadPool.QueueUserWorkItem(static tuple =>
                    {
                        var (cb, st) = ((TimerCallback, object?))tuple!;
                        cb(st);
                    }, (callback, state));
                }

                return true;
            }

            public bool TryFireLocked(DateTimeOffset now, out TimerCallback? cb, out object? st)
            {
                if (_disposed || _nextFireUtc is null || now < _nextFireUtc.Value)
                {
                    cb = null;
                    st = null;
                    return false;
                }

                _nextFireUtc = _period != Timeout.InfiniteTimeSpan && _period > TimeSpan.Zero
                    ? _nextFireUtc.Value + _period
                    : null;

                cb = callback;
                st = state;
                return true;
            }

            public void Dispose()
            {
                lock (owner._lock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    _nextFireUtc = null;
                }

                owner.RemoveTimer(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
