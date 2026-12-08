using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.PullRequests;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class PullRequestReviewerAlertTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string OrgUrl = "https://dev.azure.com/contoso";
    private const string DefaultRepoId = "repo-guid-1";
    private const string DefaultRepoName = "web-app";
    private const string DefaultProjectName = "Platform";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-pr-reviewer-tests-{Guid.NewGuid():N}");

    [Fact]
    public void CreateReviewerAlertKey_FormatsExpectedKeyAndTrimsRepositoryId()
    {
        var key = PullRequestReviewerAlert.CreateReviewerAlertKey("  repo-123  ", 42, CurrentUserId);

        Assert.Equal("pr:repo-123:42:reviewer:11111111-2222-3333-4444-555555555555", key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateReviewerAlertKey_WhenRepositoryIdInvalid_ThrowsArgumentException(string? repositoryId)
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            PullRequestReviewerAlert.CreateReviewerAlertKey(repositoryId!, 1, CurrentUserId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void CreateReviewerAlertKey_WhenPullRequestIdNonPositive_ThrowsArgumentOutOfRangeException(int pullRequestId)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PullRequestReviewerAlert.CreateReviewerAlertKey(DefaultRepoId, pullRequestId, CurrentUserId));
    }

    [Fact]
    public void CreateReviewerAlertKey_WhenUserIdEmpty_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            PullRequestReviewerAlert.CreateReviewerAlertKey(DefaultRepoId, 1, Guid.Empty));
    }

    [Fact]
    public void ProcessReviewerAssignments_WhenArgumentsInvalid_Throws()
    {
        var store = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        Assert.Throws<ArgumentNullException>(() =>
            tracker.ProcessReviewerAssignments(null!, CurrentUserId, OrgUrl, false, true));

        Assert.Throws<ArgumentException>(() =>
            tracker.ProcessReviewerAssignments([], Guid.Empty, OrgUrl, false, true));

        Assert.ThrowsAny<ArgumentException>(() =>
            tracker.ProcessReviewerAssignments([], CurrentUserId, "   ", false, true));
    }

    [Fact]
    public async Task ColdStartSeed_SeedsExistingReviewerAssignmentsWithZeroAlertsAcrossPollsAndRestarts()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var initialStore = new JsonSeenMentionStore(seenPath);
        var initialTracker = new PullRequestChangeTracker(initialStore, new PullRequestMentionExtractor());

        var existingPr = CreatePullRequest(
            pullRequestId: 101,
            title: "Existing PR with user as reviewer",
            reviewers: [CreateReviewer(CurrentUserId, isRequired: true)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [existingPr]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnNewReviewerAssignment = true
        });

        var eventBatches = new List<IReadOnlyList<PullRequestReviewerAlert>>();

        using (var service = new PullRequestPollingService(
                   configService,
                   new StubUserIdentityService(CreateIdentity()),
                   prClient,
                   initialTracker))
        {
            service.ReviewerAlertsDetected += (_, args) => eventBatches.Add(args.Alerts);

            var seedResult = await service.PollOnceAsync();
            Assert.Equal(PullRequestPollOutcome.Seeded, seedResult.Outcome);
            Assert.Empty(seedResult.EmittedReviewerAlerts);
            Assert.Empty(eventBatches);

            var expectedKey = PullRequestReviewerAlert.CreateReviewerAlertKey(
                DefaultRepoId,
                101,
                CurrentUserId);
            Assert.True(initialStore.IsSeen(expectedKey));

            var secondResult = await service.PollOnceAsync();
            Assert.Equal(PullRequestPollOutcome.Succeeded, secondResult.Outcome);
            Assert.Empty(secondResult.EmittedReviewerAlerts);
            Assert.Empty(eventBatches);
        }

        // Simulate app restart with a fresh JsonSeenMentionStore, tracker, and polling service.
        var restartedStore = new JsonSeenMentionStore(seenPath);
        var restartedTracker = new PullRequestChangeTracker(restartedStore, new PullRequestMentionExtractor());

        using var restartedService = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            restartedTracker);

        restartedService.ReviewerAlertsDetected += (_, args) => eventBatches.Add(args.Alerts);

        var postRestartResult = await restartedService.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, postRestartResult.Outcome);
        Assert.Empty(postRestartResult.EmittedReviewerAlerts);
        Assert.Empty(eventBatches);
    }

    [Fact]
    public async Task NewlyAddedReviewerOnExistingOrNewPr_FiresSingleAlertWithExpectedMetadataAndDeepLink()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var existingPrWithoutUser = CreatePullRequest(
            pullRequestId: 201,
            title: "Refactor auth pipeline",
            creatorDisplayName: "Ada Lovelace",
            creatorUniqueName: "ada@contoso.com",
            reviewers: [CreateReviewer(OtherUserId, isRequired: false)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [existingPrWithoutUser]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnNewReviewerAssignment = true
        });

        var capturedEvents = new List<PullRequestReviewerAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        service.ReviewerAlertsDetected += (_, args) => capturedEvents.Add(args);

        // Poll 1: baseline seed (PR 201 has only OtherUserId).
        var seedResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Seeded, seedResult.Outcome);
        Assert.Empty(seedResult.EmittedReviewerAlerts);
        Assert.Empty(capturedEvents);

        // Poll 2: CurrentUserId added as required reviewer on existing PR 201, plus new PR 202 as optional reviewer.
        var existingPrWithUserAdded = existingPrWithoutUser with
        {
            Reviewers =
            [
                CreateReviewer(OtherUserId, isRequired: false),
                CreateReviewer(CurrentUserId, isRequired: true, formatUpperBraces: true)
            ]
        };

        var createdAt202 = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var newPrWithUser = CreatePullRequest(
            pullRequestId: 202,
            title: "Add PR reviewer alerts",
            creatorDisplayName: "   ",
            creatorUniqueName: null,
            createdAt: createdAt202,
            reviewers: [CreateReviewer(CurrentUserId, isRequired: false)]);

        prClient.SetActivePullRequests(null, [existingPrWithUserAdded, newPrWithUser]);

        var poll2Result = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, poll2Result.Outcome);
        Assert.Equal(2, poll2Result.EmittedReviewerAlerts.Count);
        var eventArgs = Assert.Single(capturedEvents);
        Assert.Equal(2, eventArgs.Alerts.Count);

        var alert201 = Assert.Single(poll2Result.EmittedReviewerAlerts, a => a.PullRequestId == 201);
        Assert.Equal(PullRequestReviewerAlert.CreateReviewerAlertKey(DefaultRepoId, 201, CurrentUserId), alert201.AlertKey);
        Assert.Equal(DefaultRepoId, alert201.RepositoryId);
        Assert.Equal(DefaultRepoName, alert201.RepositoryName);
        Assert.Equal(DefaultProjectName, alert201.ProjectName);
        Assert.Equal("Refactor auth pipeline", alert201.PullRequestTitle);
        Assert.Equal("Ada Lovelace", alert201.CreatorDisplayName);
        Assert.Equal("ada@contoso.com", alert201.CreatorUniqueName);
        Assert.True(alert201.IsRequiredReviewer);
        Assert.Equal("https://dev.azure.com/contoso/Platform/_git/web-app/pullrequest/201", alert201.DeepLinkUrl);

        var alert202 = Assert.Single(poll2Result.EmittedReviewerAlerts, a => a.PullRequestId == 202);
        Assert.Equal(PullRequestReviewerAlert.CreateReviewerAlertKey(DefaultRepoId, 202, CurrentUserId), alert202.AlertKey);
        Assert.Equal("Add PR reviewer alerts", alert202.PullRequestTitle);
        Assert.Equal("Unknown", alert202.CreatorDisplayName);
        Assert.Null(alert202.CreatorUniqueName);
        Assert.Equal(createdAt202, alert202.PullRequestCreatedAt);
        Assert.False(alert202.IsRequiredReviewer);
        Assert.Equal("https://dev.azure.com/contoso/Platform/_git/web-app/pullrequest/202", alert202.DeepLinkUrl);

        // Poll 3: Same PRs remain active -> no duplicate alerts.
        var poll3Result = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, poll3Result.Outcome);
        Assert.Empty(poll3Result.EmittedReviewerAlerts);
        Assert.Single(capturedEvents);
    }

    [Fact]
    public async Task ToggleOff_SuppressesAlertsUntilReEnabled_ThenFiresOnce()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var preBaselinePr = CreatePullRequest(
            pullRequestId: 300,
            title: "Pre-baseline PR",
            reviewers: [CreateReviewer(CurrentUserId, isRequired: false)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [preBaselinePr]);

        // Start with toggle OFF during cold-start baseline.
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnNewReviewerAssignment = false
        });

        var capturedEvents = new List<PullRequestReviewerAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        service.ReviewerAlertsDetected += (_, args) => capturedEvents.Add(args);

        // Poll 1: cold start seeds pre-baseline PR 300 without emitting.
        var seedResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Seeded, seedResult.Outcome);
        Assert.Empty(seedResult.EmittedReviewerAlerts);

        // Add PR 301 while toggle is OFF.
        var newlyAssignedPr = CreatePullRequest(
            pullRequestId: 301,
            title: "Assigned while disabled",
            creatorDisplayName: "Grace Hopper",
            reviewers: [CreateReviewer(CurrentUserId, isRequired: true)]);
        prClient.SetActivePullRequests(null, [preBaselinePr, newlyAssignedPr]);

        // Poll 2 (toggle OFF): 0 alerts emitted and key for PR 301 is not marked seen.
        var disabledPollResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, disabledPollResult.Outcome);
        Assert.Empty(disabledPollResult.EmittedReviewerAlerts);
        Assert.Empty(capturedEvents);
        Assert.False(store.IsSeen(PullRequestReviewerAlert.CreateReviewerAlertKey(DefaultRepoId, 301, CurrentUserId)));

        // Turn toggle ON.
        configService.Update(configService.Current with { AlertOnNewReviewerAssignment = true });

        // Poll 3 (toggle ON): fires once for PR 301, does NOT fire for seeded PR 300.
        var enabledPollResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, enabledPollResult.Outcome);
        var emitted = Assert.Single(enabledPollResult.EmittedReviewerAlerts);
        Assert.Equal(301, emitted.PullRequestId);
        Assert.Equal("Assigned while disabled", emitted.PullRequestTitle);
        Assert.True(emitted.IsRequiredReviewer);
        Assert.Single(capturedEvents);

        // Poll 4: does not duplicate.
        var repeatPollResult = await service.PollOnceAsync();
        Assert.Equal(PullRequestPollOutcome.Succeeded, repeatPollResult.Outcome);
        Assert.Empty(repeatPollResult.EmittedReviewerAlerts);
        Assert.Single(capturedEvents);
    }

    [Fact]
    public async Task SelfCreatedPrWithoutUserInReviewers_AndPrWithOnlyOtherReviewers_DoNotFire()
    {
        var seenPath = Path.Combine(_tempDir, "seen.json");
        var store = new JsonSeenMentionStore(seenPath);
        store.MarkSeen(PullRequestChangeTracker.BaselineInitializedKey);
        var tracker = new PullRequestChangeTracker(store, new PullRequestMentionExtractor());

        var selfCreatedPrWithoutUserAsReviewer = new PullRequestInfo
        {
            PullRequestId = 401,
            Title = "My own PR",
            RepositoryId = DefaultRepoId,
            RepositoryName = DefaultRepoName,
            ProjectName = DefaultProjectName,
            Status = "active",
            CreatedById = CurrentUserId.ToString("D"),
            CreatedByDisplayName = "Current User",
            CreationDate = new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero),
            Reviewers = [CreateReviewer(OtherUserId, isRequired: true)]
        };

        var otherUsersPr = CreatePullRequest(
            pullRequestId: 402,
            title: "Someone else's PR",
            reviewers: [CreateReviewer(OtherUserId, isRequired: false)]);

        var prClient = new StubPrClient();
        prClient.SetActivePullRequests(null, [selfCreatedPrWithoutUserAsReviewer, otherUsersPr]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnNewReviewerAssignment = true
        });

        var capturedEvents = new List<PullRequestReviewerAlertsDetectedEventArgs>();

        using var service = new PullRequestPollingService(
            configService,
            new StubUserIdentityService(CreateIdentity()),
            prClient,
            tracker);

        service.ReviewerAlertsDetected += (_, args) => capturedEvents.Add(args);

        var result = await service.PollOnceAsync();

        Assert.Equal(PullRequestPollOutcome.Succeeded, result.Outcome);
        Assert.Empty(result.EmittedReviewerAlerts);
        Assert.Empty(capturedEvents);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static AzdoUserIdentity CreateIdentity() =>
        new(CurrentUserId, "Current User", "user@contoso.com", OrgUrl, DateTimeOffset.UtcNow);

    private static PullRequestReviewer CreateReviewer(
        Guid userId,
        bool isRequired,
        bool formatUpperBraces = false) => new()
        {
            Id = formatUpperBraces ? $"{{{userId.ToString("D").ToUpperInvariant()}}}" : userId.ToString("D"),
            DisplayName = "Reviewer",
            IsRequired = isRequired
        };

    private static PullRequestInfo CreatePullRequest(
        int pullRequestId,
        string title,
        string creatorDisplayName = "Ada Lovelace",
        string? creatorUniqueName = "ada@contoso.com",
        DateTimeOffset? createdAt = null,
        IReadOnlyList<PullRequestReviewer>? reviewers = null) => new()
        {
            PullRequestId = pullRequestId,
            Title = title,
            RepositoryId = DefaultRepoId,
            RepositoryName = DefaultRepoName,
            ProjectName = DefaultProjectName,
            Status = "active",
            CreatedById = OtherUserId.ToString("D"),
            CreatedByDisplayName = creatorDisplayName,
            CreatedByUniqueName = creatorUniqueName,
            CreationDate = createdAt ?? new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero),
            Reviewers = reviewers ?? []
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
        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(identity);

        public void Invalidate(string? organizationUrl = null)
        {
        }
    }

    private sealed class StubPrClient : IAzureDevOpsPrClient
    {
        private readonly Dictionary<string, IReadOnlyList<PullRequestInfo>> _prsByProject = new(StringComparer.OrdinalIgnoreCase);

        public void SetActivePullRequests(string? project, IReadOnlyList<PullRequestInfo> pullRequests)
        {
            _prsByProject[project ?? string.Empty] = pullRequests;
        }

        public Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
            string organizationUrl,
            string? project = null,
            string? repositoryId = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            return Task.FromResult<IReadOnlyList<PullRequestThread>>([]);
        }
    }
}
