using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.PullRequests;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Addor.Core.Tests;

public sealed class PullRequestPollingServiceTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherAuthorId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string OrgUrl = "https://dev.azure.com/contoso";
    private const string DefaultRepoId = "repo-guid-1";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-pr-poller-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Constructor_WhenMaxConcurrencyLessThanOne_ThrowsArgumentOutOfRangeException()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        Assert.Throws<ArgumentOutOfRangeException>(() => new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            new StubPrClient(),
            tracker,
            maxConcurrency: 0));
    }

    [Fact]
    public async Task BoundedConcurrency_NeverExceedsConfiguredMaxConcurrencyAndReachesLimit()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        const int totalPrs = 10;
        const int maxConcurrency = 2;

        var prs = Enumerable.Range(1, totalPrs)
            .Select(id => CreatePullRequest(id, $"repo-{id}", $"PR {id}"))
            .ToArray();

        var inFlight = 0;
        var maxObserved = 0;
        var callsCompleted = 0;
        var twoInFlightSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<PullRequestInfo>>(prs),
            OnGetPullRequestThreadsAsync = async (_, _, _, _, ct) =>
            {
                var current = Interlocked.Increment(ref inFlight);
                try
                {
                    UpdateMax(ref maxObserved, current);
                    if (current >= maxConcurrency)
                    {
                        twoInFlightSignal.TrySetResult();
                    }
                    else
                    {
                        // Give another worker a chance to enter concurrently so we verify it reaches maxConcurrency.
                        await Task.WhenAny(twoInFlightSignal.Task, Task.Delay(100, ct));
                    }

                    await Task.Delay(15, ct);
                    Interlocked.Increment(ref callsCompleted);
                    return [];
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }
        };

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker,
            maxConcurrency: maxConcurrency);

        var result = await service.PollOnceAsync();

        Assert.Equal(PullRequestPollOutcome.Succeeded, result.Outcome);
        Assert.Equal(totalPrs, result.PullRequestsScanned);
        Assert.Equal(totalPrs, Volatile.Read(ref callsCompleted));
        Assert.Equal(0, Volatile.Read(ref inFlight));
        Assert.Equal(maxConcurrency, Volatile.Read(ref maxObserved));
    }

    [Fact]
    public async Task PartialFailureResilience_WhenOneOfThreePullRequestsThrows_OtherTwoEmitMentionsAndOutcomeIsPartialFailure()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var pr1 = CreatePullRequest(101, "repo-1", "First PR");
        var pr2 = CreatePullRequest(102, "repo-2", "Failing PR");
        var pr3 = CreatePullRequest(103, "repo-3", "Third PR");

        var t0 = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);

        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<PullRequestInfo>>([pr1, pr2, pr3]),
            OnGetPullRequestThreadsAsync = (_, _, _, prId, _) =>
            {
                if (prId == 102)
                {
                    throw new HttpRequestException("Rate limit exceeded", null, HttpStatusCode.TooManyRequests);
                }

                return Task.FromResult<IReadOnlyList<PullRequestThread>>([
                    CreateMentionThread(
                        prId == 101 ? "repo-1" : "repo-3",
                        prId,
                        threadId: 10,
                        commentId: 20,
                        content: $"Ping @<{CurrentUserId:D}> from PR {prId}",
                        timestamp: t0)
                ]);
            }
        };

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        var detectedEvents = new List<PullRequestMentionsDetectedEventArgs>();
        service.MentionsDetected += (_, args) => detectedEvents.Add(args);

        var result = await service.PollOnceAsync();

        Assert.Equal(PullRequestPollOutcome.PartialFailure, result.Outcome);
        Assert.Equal(2, result.PullRequestsScanned);
        Assert.Equal(1, result.FailedPullRequests);
        Assert.Equal(2, result.MentionsDiscovered);
        Assert.Equal(2, result.EmittedMentions.Count);
        Assert.Equal([101, 103], result.EmittedMentions.Select(m => m.PullRequestId).ToArray());
        Assert.IsType<HttpRequestException>(result.Error);

        var evt = Assert.Single(detectedEvents);
        Assert.Equal(2, evt.Mentions.Count);
    }

    [Fact]
    public async Task ColdStartPartialFailure_DoesNotCompleteBaselineSeedUntilCleanSeedPoll()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var pr1 = CreatePullRequest(201, "repo-1", "Healthy PR");
        var pr2 = CreatePullRequest(202, "repo-2", "Transiently Failing PR");
        var t0 = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);

        var failPr2 = true;
        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<PullRequestInfo>>([pr1, pr2]),
            OnGetPullRequestThreadsAsync = (_, _, _, prId, _) =>
            {
                if (prId == 202 && failPr2)
                {
                    throw new HttpRequestException("Upstream error", null, HttpStatusCode.InternalServerError);
                }

                return Task.FromResult<IReadOnlyList<PullRequestThread>>([
                    CreateMentionThread(
                        prId == 201 ? "repo-1" : "repo-2",
                        prId,
                        threadId: 5,
                        commentId: 6,
                        content: $"Existing mention @<{CurrentUserId:D}>",
                        timestamp: t0)
                ]);
            }
        };

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        var emittedEvents = new List<PullRequestMentionsDetectedEventArgs>();
        service.MentionsDetected += (_, args) => emittedEvents.Add(args);

        // Poll 1 (cold start, PR 202 fails) -> PartialFailure, baseline not finalized, 0 alerts emitted.
        var first = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.PartialFailure, first.Outcome);
        Assert.False(first.IsFirstRunSeed);
        Assert.Equal(1, first.FailedPullRequests);
        Assert.Empty(first.EmittedMentions);
        Assert.False(tracker.IsBaselineInitialized);
        Assert.Empty(emittedEvents);

        // Poll 2 (PR 202 recovers) -> completes cold-start seed cleanly without alerting on PR 201 or PR 202.
        failPr2 = false;
        var second = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Seeded, second.Outcome);
        Assert.True(second.IsFirstRunSeed);
        Assert.Equal(0, second.FailedPullRequests);
        Assert.Empty(second.EmittedMentions);
        Assert.True(tracker.IsBaselineInitialized);
        Assert.Empty(emittedEvents);
    }

    [Fact]
    public async Task GracefulCancellation_ReturnsCancelledMidPollAndStopAsyncStopsPeriodicLoop()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var pr = CreatePullRequest(301, DefaultRepoId, "Cancellable PR");
        using var cts = new CancellationTokenSource();
        var enteredThreadFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<PullRequestInfo>>([pr]),
            OnGetPullRequestThreadsAsync = async (_, _, _, _, ct) =>
            {
                enteredThreadFetch.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return [];
            }
        };

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        var pollTask = service.PollOnceAsync(cts.Token);
        await enteredThreadFetch.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        var cancelledResult = await pollTask;
        Assert.Equal(PullRequestPollOutcome.Cancelled, cancelledResult.Outcome);
        Assert.False(tracker.IsBaselineInitialized);
        Assert.False(service.IsPolling);

        // Now verify StopAsync cleanly terminates a running periodic loop.
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var listCalls = 0;
        var loopPrClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, _, _, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<PullRequestInfo>>([]);
            }
        };

        using var loopService = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl, PollIntervalSeconds = 30 }),
            new StubUserIdentityService(CreateIdentity()),
            loopPrClient,
            tracker,
            timeProvider);

        var completedSignal = new PollSignalQueue();
        loopService.PollCompleted += (_, _) => completedSignal.Release();

        await loopService.StartAsync();
        Assert.True(loopService.IsRunning);
        await completedSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref listCalls));

        await loopService.StopAsync();
        Assert.False(loopService.IsRunning);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref listCalls));
    }

    [Fact]
    public async Task EndToEndAlertEmission_SeedsThenSkipsUnchangedThenEmitsNewMentionOnce()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var extractor = new PullRequestMentionExtractor();
        var tracker = new PullRequestChangeTracker(store, extractor);

        var pr = CreatePullRequest(401, DefaultRepoId, "Fix retry logic", repoName: "addor-repo", projectName: "Alpha");
        var t1 = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        var thread10 = new PullRequestThread
        {
            Id = 10,
            PullRequestId = 401,
            RepositoryId = DefaultRepoId,
            PublishedDate = t1,
            LastUpdatedDate = t1,
            Status = "active",
            Comments =
            [
                new PullRequestComment
                {
                    Id = 1,
                    ThreadId = 10,
                    Content = $"Initial ping @<{CurrentUserId:D}>",
                    CommentType = "text",
                    AuthorId = OtherAuthorId.ToString("D"),
                    AuthorDisplayName = "Ada Lovelace",
                    AuthorUniqueName = "ada@contoso.com",
                    PublishedDate = t1
                }
            ]
        };

        var currentThreads = new List<PullRequestThread> { thread10 };
        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [pr]);
        prClient.SetThreads(DefaultRepoId, 401, () => [.. currentThreads]);

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        var detectedEvents = new List<PullRequestMentionsDetectedEventArgs>();
        service.MentionsDetected += (_, args) => detectedEvents.Add(args);

        // Poll 1: Cold start -> seeds existing mention with 0 events raised.
        var poll1 = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Seeded, poll1.Outcome);
        Assert.True(poll1.IsFirstRunSeed);
        Assert.Equal(1, poll1.PullRequestsScanned);
        Assert.Equal(1, poll1.ThreadsEvaluated);
        Assert.Equal(0, poll1.ThreadsSkipped);
        Assert.Equal(1, poll1.MentionsDiscovered);
        Assert.Empty(poll1.EmittedMentions);
        Assert.Empty(detectedEvents);
        Assert.True(tracker.IsBaselineInitialized);

        // Poll 2: Unchanged thread -> skipped via high-water timestamp, 0 events raised.
        var poll2 = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, poll2.Outcome);
        Assert.False(poll2.IsFirstRunSeed);
        Assert.Equal(0, poll2.ThreadsEvaluated);
        Assert.Equal(1, poll2.ThreadsSkipped);
        Assert.Equal(0, poll2.MentionsDiscovered);
        Assert.Empty(poll2.EmittedMentions);
        Assert.Empty(detectedEvents);

        // Poll 3: New mention comment added -> raises MentionsDetected with normalized PullRequestMention payload.
        currentThreads.Add(new PullRequestThread
        {
            Id = 11,
            PullRequestId = 401,
            RepositoryId = DefaultRepoId,
            PublishedDate = t2,
            LastUpdatedDate = t2,
            Status = "active",
            Comments =
            [
                new PullRequestComment
                {
                    Id = 2,
                    ThreadId = 11,
                    Content = $"<div>Please check @<{CurrentUserId:D}> before merge</div>",
                    CommentType = "text",
                    AuthorId = OtherAuthorId.ToString("D"),
                    AuthorDisplayName = "Grace Hopper",
                    AuthorUniqueName = "grace@contoso.com",
                    PublishedDate = t2
                }
            ]
        });

        var poll3 = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, poll3.Outcome);
        Assert.Equal(1, poll3.ThreadsEvaluated);
        Assert.Equal(1, poll3.ThreadsSkipped);
        Assert.Equal(1, poll3.MentionsDiscovered);

        var emitted = Assert.Single(poll3.EmittedMentions);
        Assert.Equal(PullRequestMention.CreateMentionKey(DefaultRepoId, 401, 11, 2), emitted.MentionKey);
        Assert.Equal(401, emitted.PullRequestId);
        Assert.Equal(DefaultRepoId, emitted.RepositoryId);
        Assert.Equal("addor-repo", emitted.RepositoryName);
        Assert.Equal("Alpha", emitted.ProjectName);
        Assert.Equal("Fix retry logic", emitted.PullRequestTitle);
        Assert.Equal(11, emitted.ThreadId);
        Assert.Equal(2, emitted.CommentId);
        Assert.Equal("Grace Hopper", emitted.AuthorDisplayName);
        Assert.Equal("grace@contoso.com", emitted.AuthorUniqueName);
        Assert.Equal("Please check @mention before merge", emitted.Snippet);
        Assert.Equal(t2, emitted.CommentTimestamp);
        Assert.Equal($"{OrgUrl}/Alpha/_git/addor-repo/pullrequest/401?discussionId=11", emitted.DeepLinkUrl);

        var evt = Assert.Single(detectedEvents);
        var evtMention = Assert.Single(evt.Mentions);
        Assert.Equal(emitted, evtMention);

        // Poll 4: Same state -> skips both unchanged threads, emits 0 duplicates.
        var poll4 = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, poll4.Outcome);
        Assert.Equal(0, poll4.ThreadsEvaluated);
        Assert.Equal(2, poll4.ThreadsSkipped);
        Assert.Empty(poll4.EmittedMentions);
        Assert.Single(detectedEvents);
    }

    [Fact]
    public async Task UnconfiguredOrganizationUrl_SkipsPollWithoutInitializingBaseline()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());
        var identityService = new StubUserIdentityService(CreateIdentity());
        var prClient = new StubPrClient();

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = "   " }),
            identityService,
            prClient,
            tracker);

        var completedEvents = new List<PullRequestPollCompletedEventArgs>();
        service.PollCompleted += (_, args) => completedEvents.Add(args);

        var result = await service.PollOnceAsync();

        Assert.Equal(PullRequestPollOutcome.SkippedUnconfigured, result.Outcome);
        Assert.Equal(0, identityService.CallCount);
        Assert.Equal(0, prClient.ListCallCount);
        Assert.False(tracker.IsBaselineInitialized);
        var evt = Assert.Single(completedEvents);
        Assert.Equal(PullRequestPollOutcome.SkippedUnconfigured, evt.Result.Outcome);
    }

    [Fact]
    public async Task OverlappingPollTrigger_SkipsSecondPollWithSkippedAlreadyRunning()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var firstPollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listCalls = 0;

        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = async (_, _, _, ct) =>
            {
                var callNum = Interlocked.Increment(ref listCalls);
                if (callNum == 1)
                {
                    firstPollEntered.TrySetResult();
                    await releaseFirstPoll.Task.WaitAsync(ct);
                }

                return [];
            }
        };

        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        var firstPollTask = service.PollOnceAsync();
        await firstPollEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.IsPolling);

        var overlappingResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.SkippedAlreadyRunning, overlappingResult.Outcome);
        Assert.Equal(1, Volatile.Read(ref listCalls));

        releaseFirstPoll.TrySetResult();
        var firstResult = await firstPollTask;
        Assert.Equal(PullRequestPollOutcome.Succeeded, firstResult.Outcome);
        Assert.False(service.IsPolling);

        var nextResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, nextResult.Outcome);
        Assert.Equal(2, Volatile.Read(ref listCalls));
    }

    [Fact]
    public async Task ConfigChanged_UpdatesPeriodicTimerIntervalAndSupportsOnDemandPollOnce()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 60
        });
        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, []);

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker,
            timeProvider);

        var signal = new PollSignalQueue();
        service.PollCompleted += (_, _) => signal.Release();

        await service.StartAsync();
        await signal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, prClient.ListCallCount);

        // Reduce interval dynamically from 60s to 15s.
        configService.Update(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 15
        });

        timeProvider.Advance(TimeSpan.FromSeconds(15));
        await signal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, prClient.ListCallCount);

        // Manual on-demand trigger works alongside the running periodic loop.
        var manualResult = await service.PollOnceAsync();
        await signal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PullRequestPollOutcome.Succeeded, manualResult.Outcome);
        Assert.Equal(3, prClient.ListCallCount);

        await service.StopAsync();
    }

    [Fact]
    public async Task MultiProjectScope_DeduplicatesPullRequestsIsolatesProjectErrorsAndFailsWhenAllProjectsFail()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            Projects = ["ProjA", "ProjB", "proja", " "]
        });

        var t0 = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var prSharedUpper = CreatePullRequest(501, "REPO-SHARED", "Shared PR", projectName: "ProjA");
        var prSharedLower = CreatePullRequest(501, "repo-shared", "Shared PR", projectName: "ProjB");
        var prB = CreatePullRequest(502, "repo-b", "Project B PR", projectName: "ProjB");

        var failProjB = false;
        var failAll = false;

        var prClient = new DelegatePrClient
        {
            OnGetActivePullRequestsAsync = (_, project, _, _) =>
            {
                if (failAll)
                {
                    throw new HttpRequestException("Service unavailable", null, HttpStatusCode.ServiceUnavailable);
                }

                if (string.Equals(project, "ProjB", StringComparison.OrdinalIgnoreCase) && failProjB)
                {
                    throw new HttpRequestException("ProjB error", null, HttpStatusCode.BadGateway);
                }

                return project switch
                {
                    "ProjA" => Task.FromResult<IReadOnlyList<PullRequestInfo>>([prSharedUpper]),
                    "ProjB" => Task.FromResult<IReadOnlyList<PullRequestInfo>>([prSharedLower, prB]),
                    _ => Task.FromResult<IReadOnlyList<PullRequestInfo>>([])
                };
            },
            OnGetPullRequestThreadsAsync = (_, _, repoId, prId, _) =>
                Task.FromResult<IReadOnlyList<PullRequestThread>>([
                    CreateMentionThread(repoId, prId, 1, 1, $"Ping @<{CurrentUserId:D}>", t0)
                ])
        };

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        // Both projects succeed -> deduplicates shared PR (501, repo-shared) across ProjA and ProjB.
        var fullSuccess = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, fullSuccess.Outcome);
        Assert.Equal(2, fullSuccess.PullRequestsScanned);
        Assert.Equal(2, fullSuccess.EmittedMentions.Count);

        // One project fails -> isolates error and still scans surviving project.
        failProjB = true;
        var partial = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.PartialFailure, partial.Outcome);
        Assert.Equal(1, partial.PullRequestsScanned);
        Assert.IsType<HttpRequestException>(partial.Error);

        // All projects fail -> returns Failed.
        failAll = true;
        var totalFailure = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Failed, totalFailure.Outcome);
        Assert.IsType<HttpRequestException>(totalFailure.Error);
    }

    [Fact]
    public async Task CycleMetricsAndSubscriberExceptions_LogsStructuredMetricsAndIsolatesEventErrors()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var pr = CreatePullRequest(601, DefaultRepoId, "Metrics PR");
        var t0 = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [pr]);
        prClient.SetThreads(DefaultRepoId, 601, () =>
        [
            CreateMentionThread(DefaultRepoId, 601, 1, 1, $"Ping @<{CurrentUserId:D}>", t0)
        ]);

        var logger = new CapturingLogger<PullRequestPollingService>();
        using var service = new PullRequestPollingService(
            new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl }),
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker,
            logger: logger);

        service.MentionsDetected += (_, _) => throw new InvalidOperationException("Subscriber boom");
        service.PollCompleted += (_, _) => throw new InvalidOperationException("Completed subscriber boom");

        var result = await service.PollOnceAsync();

        Assert.Equal(PullRequestPollOutcome.Succeeded, result.Outcome);
        Assert.Single(result.EmittedMentions);

        var metricsLog = Assert.Single(logger.Entries, e => e.Message.Contains("Pull request poll cycle completed", StringComparison.Ordinal));
        Assert.Equal(PullRequestPollOutcome.Succeeded, metricsLog.Properties["Outcome"]);
        Assert.True(metricsLog.Properties.ContainsKey("DurationMs"));
        Assert.Equal(1, metricsLog.Properties["PullRequestsScanned"]);
        Assert.Equal(1, metricsLog.Properties["ThreadsEvaluated"]);
        Assert.Equal(0, metricsLog.Properties["ThreadsSkipped"]);
        Assert.Equal(1, metricsLog.Properties["MentionsDiscovered"]);
        Assert.Equal(1, metricsLog.Properties["EmittedCount"]);
        Assert.Equal(0, metricsLog.Properties["FailedPullRequests"]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }

    private static AzdoUserIdentity CreateIdentity() =>
        new(CurrentUserId, "Current User", "current@contoso.com", OrgUrl, DateTimeOffset.UtcNow);

    private static PullRequestInfo CreatePullRequest(
        int pullRequestId,
        string repositoryId,
        string title,
        string repoName = "repo",
        string projectName = "Alpha") =>
        new()
        {
            PullRequestId = pullRequestId,
            RepositoryId = repositoryId,
            RepositoryName = repoName,
            ProjectName = projectName,
            Title = title,
            Status = "active"
        };

    private static PullRequestThread CreateMentionThread(
        string repositoryId,
        int pullRequestId,
        int threadId,
        int commentId,
        string content,
        DateTimeOffset timestamp) =>
        new()
        {
            Id = threadId,
            PullRequestId = pullRequestId,
            RepositoryId = repositoryId,
            PublishedDate = timestamp,
            LastUpdatedDate = timestamp,
            Status = "active",
            Comments =
            [
                new PullRequestComment
                {
                    Id = commentId,
                    ThreadId = threadId,
                    Content = content,
                    CommentType = "text",
                    AuthorId = OtherAuthorId.ToString("D"),
                    AuthorDisplayName = "Ada Lovelace",
                    AuthorUniqueName = "ada@contoso.com",
                    PublishedDate = timestamp
                }
            ]
        };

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
        public int CallCount { get; private set; }

        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(identity);
        }

        public void Invalidate(string? organizationUrl = null)
        {
        }
    }

    private sealed class StubPrClient : IAzureDevOpsPrClient
    {
        private readonly Dictionary<string, IReadOnlyList<PullRequestInfo>> _prsByProject = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string RepoId, int PrId), Func<IReadOnlyList<PullRequestThread>>> _threadFactories = new();

        public int ListCallCount { get; private set; }

        public void SetActivePullRequests(string? project, IReadOnlyList<PullRequestInfo> pullRequests)
        {
            _prsByProject[project ?? string.Empty] = pullRequests;
        }

        public void SetThreads(string repositoryId, int pullRequestId, Func<IReadOnlyList<PullRequestThread>> factory)
        {
            _threadFactories[(repositoryId, pullRequestId)] = factory;
        }

        public Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
            string organizationUrl,
            string? project = null,
            string? repositoryId = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ListCallCount++;
            return Task.FromResult(_prsByProject.TryGetValue(project ?? string.Empty, out var prs) ? prs : []);
        }

        public Task<IReadOnlyList<PullRequestThread>> GetPullRequestThreadsAsync(
            string organizationUrl,
            string? project,
            string repositoryId,
            int pullRequestId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_threadFactories.TryGetValue((repositoryId, pullRequestId), out var factory)
                ? factory()
                : []);
        }
    }

    private sealed class DelegatePrClient : IAzureDevOpsPrClient
    {
        public Func<string, string?, string?, CancellationToken, Task<IReadOnlyList<PullRequestInfo>>>? OnGetActivePullRequestsAsync { get; init; }

        public Func<string, string?, string, int, CancellationToken, Task<IReadOnlyList<PullRequestThread>>>? OnGetPullRequestThreadsAsync { get; init; }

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
            OnGetPullRequestThreadsAsync is not null
                ? OnGetPullRequestThreadsAsync(organizationUrl, project, repositoryId, pullRequestId, cancellationToken)
                : Task.FromResult<IReadOnlyList<PullRequestThread>>([]);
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var props = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    props[pair.Key] = pair.Value;
                }
            }

            Entries.Enqueue(new CapturedLogEntry(logLevel, formatter(state, exception), props));
        }

        public sealed record CapturedLogEntry(
            LogLevel Level,
            string Message,
            IReadOnlyDictionary<string, object?> Properties);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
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
                    }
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
