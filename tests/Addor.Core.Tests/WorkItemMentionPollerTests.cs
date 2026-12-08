using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class WorkItemMentionPollerTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherAuthorId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string OrgUrl = "https://dev.azure.com/contoso";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-poller-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task FirstRunSeeding_WhenStoreUninitializedAndMentionsExist_SeedsAllWithoutEmittingAlerts()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var apiClient = new StubWorkItemApiClient();
        apiClient.SetWiqlResult(null, [101]);
        apiClient.SetMetadata(CreateMetadata(101, "Alpha", "Fix login flow"));
        apiClient.SetComments(101,
        [
            CreateComment(101, 10, "Hey @Current please check this", CurrentUserId),
            CreateComment(101, 11, "Also @Current verify timeout", CurrentUserId)
        ]);

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var emittedBatches = new List<IReadOnlyList<WorkItemMention>>();
        poller.MentionsDetected += (_, args) => emittedBatches.Add(args.Mentions);

        var result = await poller.PollOnceAsync();

        Assert.Equal(WorkItemPollOutcome.Seeded, result.Outcome);
        Assert.True(result.IsFirstRunSeed);
        Assert.Equal(1, result.WorkItemsScanned);
        Assert.Equal(2, result.CommentsScanned);
        Assert.Equal(2, result.MentionsDiscovered);
        Assert.Empty(result.EmittedMentions);
        Assert.Empty(emittedBatches);

        Assert.True(store.IsInitialized);
        Assert.Equal(2, store.Count);
        Assert.True(store.IsSeen(WorkItemMention.CreateMentionKey(101, 10)));
        Assert.True(store.IsSeen(WorkItemMention.CreateMentionKey(101, 11)));
    }

    [Fact]
    public async Task FirstRunSeeding_WhenZeroMentionsFound_StillMarksStoreInitialized()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var apiClient = new StubWorkItemApiClient();
        apiClient.SetWiqlResult(null, []);

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var mentionsDetectedCount = 0;
        poller.MentionsDetected += (_, _) => mentionsDetectedCount++;

        var result = await poller.PollOnceAsync();

        Assert.Equal(WorkItemPollOutcome.Seeded, result.Outcome);
        Assert.True(result.IsFirstRunSeed);
        Assert.Equal(0, result.WorkItemsScanned);
        Assert.Equal(0, result.MentionsDiscovered);
        Assert.Empty(result.EmittedMentions);
        Assert.Equal(0, mentionsDetectedCount);
        Assert.True(store.IsInitialized);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task SubsequentPolls_EmitOnlyNewlyUnseenMentionsAndDeduplicateRepeatPolls()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var apiClient = new StubWorkItemApiClient();
        apiClient.SetWiqlResult(null, [201]);
        apiClient.SetMetadata(CreateMetadata(201, "Alpha", "Improve tray icon"));
        apiClient.SetComments(201,
        [
            CreateComment(201, 1, "Initial mention @Current", CurrentUserId)
        ]);

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var detectedEvents = new List<WorkItemMentionsDetectedEventArgs>();
        poller.MentionsDetected += (_, args) => detectedEvents.Add(args);

        var seedResult = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Seeded, seedResult.Outcome);
        Assert.Empty(detectedEvents);

        // Add a second unseen mention alongside the already-seen comment 1.
        apiClient.SetComments(201,
        [
            CreateComment(201, 1, "Initial mention @Current", CurrentUserId),
            CreateComment(201, 2, "New follow-up @Current", CurrentUserId)
        ]);

        var secondResult = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Succeeded, secondResult.Outcome);
        Assert.False(secondResult.IsFirstRunSeed);
        Assert.Equal(2, secondResult.MentionsDiscovered);
        var emitted = Assert.Single(secondResult.EmittedMentions);
        Assert.Equal(2, emitted.CommentId);
        Assert.Equal(WorkItemMention.CreateMentionKey(201, 2), emitted.MentionKey);

        var evt = Assert.Single(detectedEvents);
        Assert.Single(evt.Mentions);
        Assert.Equal(2, evt.Mentions[0].CommentId);

        // Poll again with identical comments -> zero newly emitted alerts.
        var thirdResult = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Succeeded, thirdResult.Outcome);
        Assert.Equal(2, thirdResult.MentionsDiscovered);
        Assert.Empty(thirdResult.EmittedMentions);
        Assert.Single(detectedEvents);
    }

    [Fact]
    public async Task ConcurrentTriggers_DoNotOverlapAndSkipSecondPoll()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkInitialized();

        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl });
        var identityService = new StubUserIdentityService(CreateIdentity());

        var firstPollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wiqlCalls = 0;

        var apiClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = async (_, _, ct) =>
            {
                var callNum = Interlocked.Increment(ref wiqlCalls);
                if (callNum == 1)
                {
                    firstPollEntered.TrySetResult();
                    await releaseFirstPoll.Task.WaitAsync(ct);
                }

                return [301];
            },
            OnGetWorkItemMetadataAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<WorkItemMetadata>>([CreateMetadata(301, "Alpha", "Concurrent test")]),
            OnGetWorkItemCommentsAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<WorkItemComment>>([])
        };

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var firstPollTask = poller.PollOnceAsync();
        await firstPollEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(poller.IsPolling);

        var overlappingResult = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.SkippedAlreadyRunning, overlappingResult.Outcome);
        Assert.Equal(1, Volatile.Read(ref wiqlCalls));

        releaseFirstPoll.TrySetResult();
        var firstResult = await firstPollTask;
        Assert.Equal(WorkItemPollOutcome.Succeeded, firstResult.Outcome);
        Assert.False(poller.IsPolling);

        var postReleaseResult = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Succeeded, postReleaseResult.Outcome);
        Assert.Equal(2, Volatile.Read(ref wiqlCalls));
    }

    [Fact]
    public async Task PeriodicLoop_RecoversFromHttp429AndTimeoutsOnNextIntervalAndStopsCleanly()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 30
        });
        var identityService = new StubUserIdentityService(CreateIdentity());

        var attempt = 0;
        var apiClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = (_, _, _) =>
            {
                var current = Interlocked.Increment(ref attempt);
                return current switch
                {
                    1 => throw new HttpRequestException("Rate limit exceeded", null, HttpStatusCode.TooManyRequests),
                    2 => throw new TaskCanceledException("Simulated HTTP client timeout"),
                    _ => Task.FromResult<IReadOnlyList<int>>([401])
                };
            },
            OnGetWorkItemMetadataAsync = (_, _, _, _) =>
                Task.FromResult<IReadOnlyList<WorkItemMetadata>>([CreateMetadata(401, "Alpha", "Resilience test")]),
            OnGetWorkItemCommentsAsync = (_, _, _, _) =>
            {
                var comments = Volatile.Read(ref attempt) >= 4
                    ? new[]
                    {
                        CreateComment(401, 1, "Existing @Current", CurrentUserId),
                        CreateComment(401, 2, "Brand new @Current", CurrentUserId)
                    }
                    : new[]
                    {
                        CreateComment(401, 1, "Existing @Current", CurrentUserId)
                    };
                return Task.FromResult<IReadOnlyList<WorkItemComment>>(comments);
            }
        };

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store,
            timeProvider);

        var pollOutcomes = new ConcurrentQueue<WorkItemPollResult>();
        var nextPollSignal = new PollSignalQueue();
        poller.PollCompleted += (_, args) =>
        {
            pollOutcomes.Enqueue(args.Result);
            nextPollSignal.Release();
        };

        var detected = new List<WorkItemMention>();
        poller.MentionsDetected += (_, args) => detected.AddRange(args.Mentions);

        await poller.StartAsync();
        Assert.True(poller.IsRunning);

        // Poll 1: immediate poll hits HTTP 429
        await nextPollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.True(pollOutcomes.TryDequeue(out var first));
        Assert.Equal(WorkItemPollOutcome.Failed, first!.Outcome);
        var httpEx = Assert.IsType<HttpRequestException>(first.Error);
        Assert.Equal(HttpStatusCode.TooManyRequests, httpEx.StatusCode);
        Assert.False(store.IsInitialized);

        // Poll 2: advance 30s -> hits TaskCanceledException timeout (not loop cancellation)
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await nextPollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.True(pollOutcomes.TryDequeue(out var second));
        Assert.Equal(WorkItemPollOutcome.Failed, second!.Outcome);
        Assert.IsType<TaskCanceledException>(second.Error);
        Assert.False(store.IsInitialized);

        // Poll 3: advance 30s -> recovers and performs first-run seed (0 alerts)
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await nextPollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.True(pollOutcomes.TryDequeue(out var third));
        Assert.Equal(WorkItemPollOutcome.Seeded, third!.Outcome);
        Assert.True(store.IsInitialized);
        Assert.Empty(detected);

        // Poll 4: advance 30s -> detects newly added comment 2
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        await nextPollSignal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.True(pollOutcomes.TryDequeue(out var fourth));
        Assert.Equal(WorkItemPollOutcome.Succeeded, fourth!.Outcome);
        var alert = Assert.Single(detected);
        Assert.Equal(2, alert.CommentId);

        await poller.StopAsync();
        Assert.False(poller.IsRunning);

        var attemptsAtStop = Volatile.Read(ref attempt);
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        Assert.Equal(attemptsAtStop, Volatile.Read(ref attempt));
    }

    [Fact]
    public async Task ConfigChanged_UpdatesPeriodicTimerIntervalDynamically()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"), timeProvider);
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 60
        });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var apiClient = new StubWorkItemApiClient();
        apiClient.SetWiqlResult(null, []);

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store,
            timeProvider);

        var signal = new PollSignalQueue();
        poller.PollCompleted += (_, _) => signal.Release();

        await poller.StartAsync();
        await signal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, apiClient.WiqlCallCount);

        configService.Update(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            PollIntervalSeconds = 15
        });

        timeProvider.Advance(TimeSpan.FromSeconds(15));
        await signal.WaitNextAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, apiClient.WiqlCallCount);

        await poller.StopAsync();
    }

    [Fact]
    public async Task UnconfiguredOrganizationUrl_SkipsPollWithoutInitializingStore()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = "   " });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var apiClient = new StubWorkItemApiClient();

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var result = await poller.PollOnceAsync();

        Assert.Equal(WorkItemPollOutcome.SkippedUnconfigured, result.Outcome);
        Assert.Equal(0, apiClient.WiqlCallCount);
        Assert.Equal(0, identityService.CallCount);
        Assert.False(store.IsInitialized);
    }

    [Fact]
    public async Task MultiProjectScope_DeduplicatesWorkItemsAndUsesFallbackProjectWhenTeamProjectBlank()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        store.MarkInitialized();

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            Projects = ["ProjA", "ProjB", "proja", " "]
        });
        var identityService = new StubUserIdentityService(CreateIdentity());
        var apiClient = new StubWorkItemApiClient();
        apiClient.SetWiqlResult("ProjA", [501, 502]);
        apiClient.SetWiqlResult("ProjB", [502, 503]);
        apiClient.SetMetadata(
            CreateMetadata(501, string.Empty, "Fallback project item"),
            CreateMetadata(502, "ProjB", "Shared item"),
            CreateMetadata(503, "ProjB", "Second project item"));
        apiClient.SetComments(501, [CreateComment(501, 1, "Ping @Current", CurrentUserId)]);
        apiClient.SetComments(502, []);
        apiClient.SetComments(503, [CreateComment(503, 9, "Ping @Current", CurrentUserId)]);

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var result = await poller.PollOnceAsync();

        Assert.Equal(WorkItemPollOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, apiClient.WiqlCallCount);
        Assert.Equal(3, result.WorkItemsScanned);
        Assert.Equal(2, result.EmittedMentions.Count);
        Assert.Equal("ProjA", apiClient.LastCommentProjectForWorkItem[501]);
        Assert.Equal(501, result.EmittedMentions[0].WorkItemId);
        Assert.Equal("ProjB", result.EmittedMentions[1].Project);
    }

    [Fact]
    public async Task PollOnceAsync_WhenCancellationRequested_ReturnsCancelledWithoutInitializingStore()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var configService = new StubConfigService(new AppConfig { OrganizationUrl = OrgUrl });
        var identityService = new StubUserIdentityService(CreateIdentity());

        using var cts = new CancellationTokenSource();
        var apiClient = new DelegateWorkItemApiClient
        {
            OnQueryRecentMentionWorkItemIdsAsync = (_, _, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyList<int>>([]);
            }
        };

        using var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            store);

        var result = await poller.PollOnceAsync(cts.Token);

        Assert.Equal(WorkItemPollOutcome.Cancelled, result.Outcome);
        Assert.False(store.IsInitialized);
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

    private static WorkItemMetadata CreateMetadata(int id, string project, string title) =>
        new()
        {
            Id = id,
            Title = title,
            WorkItemType = "Bug",
            TeamProject = project,
            HtmlUrl = string.IsNullOrWhiteSpace(project)
                ? string.Empty
                : $"{OrgUrl}/{project}/_workitems/edit/{id}"
        };

    private static WorkItemComment CreateComment(int workItemId, int commentId, string text, Guid targetUserId) =>
        new()
        {
            Id = commentId,
            WorkItemId = workItemId,
            Text = text,
            AuthorId = OtherAuthorId.ToString("D"),
            AuthorDisplayName = "Ada Lovelace",
            AuthorUniqueName = "ada@contoso.com",
            CreatedAt = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero),
            Mentions =
            [
                new WorkItemCommentMention
                {
                    TargetId = targetUserId.ToString("D"),
                    ArtifactId = workItemId.ToString(),
                    ArtifactType = "WorkItem",
                    CommentId = commentId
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

    private sealed class StubWorkItemApiClient : IWorkItemApiClient
    {
        private readonly Dictionary<string, IReadOnlyList<int>> _wiqlByProject = new(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<WorkItemMetadata> _metadata = [];
        private readonly Dictionary<int, IReadOnlyList<WorkItemComment>> _commentsByWorkItemId = [];

        public int WiqlCallCount { get; private set; }

        public Dictionary<int, string> LastCommentProjectForWorkItem { get; } = [];

        public void SetWiqlResult(string? project, IReadOnlyList<int> workItemIds)
        {
            _wiqlByProject[project ?? string.Empty] = workItemIds;
        }

        public void SetMetadata(params WorkItemMetadata[] metadata)
        {
            _metadata = metadata;
        }

        public void SetComments(int workItemId, IReadOnlyList<WorkItemComment> comments)
        {
            _commentsByWorkItemId[workItemId] = comments;
        }

        public Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
            string organizationUrl,
            string? project,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WiqlCallCount++;
            return Task.FromResult(_wiqlByProject.TryGetValue(project ?? string.Empty, out var ids) ? ids : []);
        }

        public Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
            string organizationUrl,
            string? project,
            IEnumerable<int> workItemIds,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requested = workItemIds.ToHashSet();
            IReadOnlyList<WorkItemMetadata> matched = _metadata.Where(m => requested.Contains(m.Id)).ToArray();
            return Task.FromResult(matched);
        }

        public Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
            string organizationUrl,
            string project,
            int workItemId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastCommentProjectForWorkItem[workItemId] = project;
            return Task.FromResult(_commentsByWorkItemId.TryGetValue(workItemId, out var comments) ? comments : []);
        }
    }

    private sealed class DelegateWorkItemApiClient : IWorkItemApiClient
    {
        public Func<string, string?, CancellationToken, Task<IReadOnlyList<int>>>? OnQueryRecentMentionWorkItemIdsAsync { get; init; }

        public Func<string, string?, IEnumerable<int>, CancellationToken, Task<IReadOnlyList<WorkItemMetadata>>>? OnGetWorkItemMetadataAsync { get; init; }

        public Func<string, string, int, CancellationToken, Task<IReadOnlyList<WorkItemComment>>>? OnGetWorkItemCommentsAsync { get; init; }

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
            OnGetWorkItemMetadataAsync is not null
                ? OnGetWorkItemMetadataAsync(organizationUrl, project, workItemIds, cancellationToken)
                : Task.FromResult<IReadOnlyList<WorkItemMetadata>>([]);

        public Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
            string organizationUrl,
            string project,
            int workItemId,
            CancellationToken cancellationToken = default) =>
            OnGetWorkItemCommentsAsync is not null
                ? OnGetWorkItemCommentsAsync(organizationUrl, project, workItemId, cancellationToken)
                : Task.FromResult<IReadOnlyList<WorkItemComment>>([]);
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
