using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Settings;
using Addor.Core.Tray;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class AssignmentAndReassignmentAlertTests : IDisposable
{
    private static readonly Guid CurrentUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string OrgUrl = "https://dev.azure.com/contoso";

    private readonly string _tempDir;

    public AssignmentAndReassignmentAlertTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"addor-assign-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task QueryAssignedToMeWorkItemIdsAsync_SendsWiqlWithTop200AndParsesDistinctIds()
    {
        string? capturedUri = null;
        string? capturedBody = null;

        var handler = new RecordingHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri?.AbsoluteUri;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            return CreateJsonResponse("""
            {
              "workItems": [
                { "id": 501 },
                { "id": 502 },
                { "id": 501 },
                { "id": 0 }
              ]
            }
            """);
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var ids = await client.QueryAssignedToMeWorkItemIdsAsync(OrgUrl, "Core Platform");

        Assert.Equal("https://dev.azure.com/contoso/Core%20Platform/_apis/wit/wiql?api-version=7.1&$top=200", capturedUri);
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(
            "SELECT [System.Id] FROM WorkItems WHERE [System.AssignedTo] = @Me ORDER BY [System.ChangedDate] DESC",
            doc.RootElement.GetProperty("query").GetString());
        Assert.Equal([501, 502], ids);
    }

    [Fact]
    public async Task GetWorkItemMetadataAsync_ParsesAssignmentMetadataFieldsIncludingIdentityRefAndLegacyString()
    {
        var handler = new RecordingHttpMessageHandler((_, _) => Task.FromResult(CreateJsonResponse("""
        {
          "count": 2,
          "value": [
            {
              "id": 9001,
              "rev": 7,
              "fields": {
                "System.Id": 9001,
                "System.Rev": 7,
                "System.Title": "Investigate cache miss",
                "System.WorkItemType": "Bug",
                "System.TeamProject": "Core",
                "System.AssignedTo": {
                  "id": "11111111-2222-3333-4444-555555555555",
                  "displayName": "Jane Doe",
                  "uniqueName": "jane@contoso.com"
                },
                "System.ChangedBy": {
                  "id": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                  "displayName": "Bob Smith",
                  "uniqueName": "bob@contoso.com"
                },
                "System.ChangedDate": "2026-12-08T10:15:30Z",
                "System.State": "Active"
              }
            },
            {
              "id": 9002,
              "rev": 3,
              "fields": {
                "System.Id": 9002,
                "System.Title": "Legacy identity string format",
                "System.WorkItemType": "Task",
                "System.TeamProject": "Core",
                "System.AssignedTo": "Alice Lee <alice@contoso.com>",
                "System.ChangedBy": "System Bot",
                "System.State": "New"
              }
            }
          ]
        }
        """)));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var items = await client.GetWorkItemMetadataAsync(OrgUrl, "Core", [9001, 9002]);

        Assert.Equal(2, items.Count);

        var first = items[0];
        Assert.Equal(7, first.Rev);
        Assert.Equal(CurrentUserId.ToString("D"), first.AssignedToId);
        Assert.Equal("Jane Doe", first.AssignedToDisplayName);
        Assert.Equal("jane@contoso.com", first.AssignedToUniqueName);
        Assert.Equal(OtherUserId.ToString("D"), first.ChangedById);
        Assert.Equal("Bob Smith", first.ChangedByDisplayName);
        Assert.Equal("bob@contoso.com", first.ChangedByUniqueName);
        Assert.Equal(DateTimeOffset.Parse("2026-12-08T10:15:30Z"), first.ChangedDate);
        Assert.Equal("Active", first.State);

        var second = items[1];
        Assert.Equal(3, second.Rev);
        Assert.Null(second.AssignedToId);
        Assert.Equal("Alice Lee", second.AssignedToDisplayName);
        Assert.Equal("alice@contoso.com", second.AssignedToUniqueName);
        Assert.Equal("System Bot", second.ChangedByDisplayName);
        Assert.Equal("New", second.State);
    }

    [Fact]
    public void AssignmentStore_FirstRunSeeding_NewlyAssigned_BounceBack_ReassignedAway_Unassigned_AndSelfTriggered()
    {
        var statePath = Path.Combine(_tempDir, "assignments.json");
        var store = new JsonWorkItemAssignmentStateStore(statePath);
        var me = CreateCurrentUser();

        // 1. First run: silent seed with item 100
        var wi100Rev1 = CreateWorkItemMetadata(100, rev: 1, assignedToMe: true, changedByMe: false);
        var seedAlerts = store.Reconcile([wi100Rev1], [], me, OrgUrl);

        Assert.Empty(seedAlerts);
        Assert.True(store.IsInitialized);
        Assert.Equal(1, store.TrackedCount);

        // Reload from disk to verify atomic persistence
        var reloaded = new JsonWorkItemAssignmentStateStore(statePath);
        Assert.True(reloaded.IsInitialized);
        Assert.Equal([100], reloaded.GetTrackedWorkItemIds());

        // 2. Newly assigned item 200 (self-triggered!) -> emits AssignedToMe
        var wi200Rev2 = CreateWorkItemMetadata(200, rev: 2, assignedToMe: true, changedByMe: true);
        var assignedAlerts = reloaded.Reconcile([wi100Rev1, wi200Rev2], [], me, OrgUrl);

        var assigned = Assert.Single(assignedAlerts);
        Assert.Equal(WorkItemAssignmentChangeKind.AssignedToMe, assigned.ChangeKind);
        Assert.Equal("wi:200:assign:2", assigned.AlertKey);
        Assert.Equal("Jane Doe", assigned.ChangedByDisplayName);

        // 3. Item 200 reassigned away to Bob (rev 3) and item 100 unassigned (rev 4)
        var wi200Reassigned = CreateWorkItemMetadata(
            200,
            rev: 3,
            assignedToMe: false,
            assignedToOther: true,
            changedByMe: true);
        var wi100Unassigned = CreateWorkItemMetadata(
            100,
            rev: 4,
            assignedToMe: false,
            assignedToOther: false,
            changedByMe: false);

        var removalAlerts = reloaded.Reconcile([], [wi200Reassigned, wi100Unassigned], me, OrgUrl);

        Assert.Equal(2, removalAlerts.Count);
        var reassignedAlert = Assert.Single(removalAlerts, a => a.WorkItemId == 200);
        Assert.Equal(WorkItemAssignmentChangeKind.ReassignedAway, reassignedAlert.ChangeKind);
        Assert.Equal("wi:200:unassign:3", reassignedAlert.AlertKey);
        Assert.Equal("Bob Smith", reassignedAlert.NewAssigneeDisplayName);

        var unassignedAlert = Assert.Single(removalAlerts, a => a.WorkItemId == 100);
        Assert.Equal(WorkItemAssignmentChangeKind.Unassigned, unassignedAlert.ChangeKind);
        Assert.Equal("wi:100:unassign:4", unassignedAlert.AlertKey);
        Assert.Null(unassignedAlert.NewAssigneeDisplayName);
        Assert.Equal(0, reloaded.TrackedCount);

        // 4. Bounce-back: item 200 assigned back to me at rev 5 -> emits fresh AssignedToMe alert
        var wi200BounceBack = CreateWorkItemMetadata(200, rev: 5, assignedToMe: true, changedByMe: false);
        var bounceAlerts = reloaded.Reconcile([wi200BounceBack], [], me, OrgUrl);

        var bounce = Assert.Single(bounceAlerts);
        Assert.Equal(WorkItemAssignmentChangeKind.AssignedToMe, bounce.ChangeKind);
        Assert.Equal("wi:200:assign:5", bounce.AlertKey);
        Assert.Equal(1, reloaded.TrackedCount);
    }

    [Fact]
    public void AssignmentStore_Top200EvictionSafeguard_DoesNotEmitFalsePositiveWhenStillAssignedToMe()
    {
        var statePath = Path.Combine(_tempDir, "eviction.json");
        var store = new JsonWorkItemAssignmentStateStore(statePath);
        var me = CreateCurrentUser();

        var wi300 = CreateWorkItemMetadata(300, rev: 2, assignedToMe: true, changedByMe: false);
        store.Reconcile([wi300], [], me, OrgUrl);

        // WI 300 is omitted from @Me WIQL result (e.g., evicted past $top=200),
        // but batch verification confirms System.AssignedTo is STILL me.
        var alerts = store.Reconcile([], [wi300], me, OrgUrl);

        Assert.Empty(alerts);
        Assert.Equal([300], store.GetTrackedWorkItemIds());
    }

    [Fact]
    public void AssignmentStore_CorruptFile_BacksUpAndResetsToUninitialized()
    {
        var statePath = Path.Combine(_tempDir, "corrupt-assignments.json");
        File.WriteAllText(statePath, "{ not-valid-json");

        var store = new JsonWorkItemAssignmentStateStore(statePath);
        Assert.False(store.IsInitialized);
        Assert.Equal(0, store.TrackedCount);
        Assert.NotEmpty(Directory.GetFiles(_tempDir, "corrupt-assignments.json.corrupt.*.bak"));
    }

    [Fact]
    public async Task WorkItemMentionPoller_PollsAssignmentsAndRespectsIndependentConfigToggles()
    {
        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = OrgUrl,
            AlertOnWorkItemAssignedToMe = true,
            AlertOnWorkItemReassignedAway = false
        });
        var identityService = new StubIdentityService(CreateCurrentUser());
        var apiClient = new StubWorkItemApiClient();
        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "seen.json"));
        var assignmentStore = new JsonWorkItemAssignmentStateStore(Path.Combine(_tempDir, "wi-assign.json"));

        var poller = new WorkItemMentionPoller(
            configService,
            identityService,
            apiClient,
            new WorkItemMentionExtractor(),
            seenStore,
            assignmentStateStore: assignmentStore);

        var receivedAlerts = new List<WorkItemAssignmentAlert>();
        poller.AssignmentAlertsDetected += (_, e) => receivedAlerts.AddRange(e.Alerts);

        // Poll 1: First-run seed (WI 10 assigned to me)
        apiClient.AssignedIds = [10];
        apiClient.MetadataById[10] = CreateWorkItemMetadata(10, rev: 1, assignedToMe: true, changedByMe: false);
        var poll1 = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Seeded, poll1.Outcome);
        Assert.Empty(receivedAlerts);

        // Poll 2: WI 20 assigned to me, WI 10 reassigned away.
        // AlertOnWorkItemAssignedToMe=true, AlertOnWorkItemReassignedAway=false -> only WI 20 emitted.
        apiClient.AssignedIds = [20];
        apiClient.MetadataById[20] = CreateWorkItemMetadata(20, rev: 1, assignedToMe: true, changedByMe: false);
        apiClient.MetadataById[10] = CreateWorkItemMetadata(10, rev: 2, assignedToMe: false, assignedToOther: true, changedByMe: false);
        var poll2 = await poller.PollOnceAsync();
        Assert.Equal(WorkItemPollOutcome.Succeeded, poll2.Outcome);
        var alert = Assert.Single(receivedAlerts);
        Assert.Equal(20, alert.WorkItemId);
        Assert.Equal(WorkItemAssignmentChangeKind.AssignedToMe, alert.ChangeKind);
        Assert.Single(poll2.EmittedAssignmentAlerts);

        // Poll 3: Enable AlertOnWorkItemReassignedAway and unassign WI 20 -> emits Unassigned
        configService.Update(configService.Current with { AlertOnWorkItemReassignedAway = true });
        apiClient.AssignedIds = [];
        apiClient.MetadataById[20] = CreateWorkItemMetadata(20, rev: 3, assignedToMe: false, assignedToOther: false, changedByMe: true);
        var poll3 = await poller.PollOnceAsync();
        Assert.Equal(2, receivedAlerts.Count);
        Assert.Equal(WorkItemAssignmentChangeKind.Unassigned, receivedAlerts[1].ChangeKind);
        Assert.Equal(20, receivedAlerts[1].WorkItemId);
        Assert.Single(poll3.EmittedAssignmentAlerts);
    }

    [Fact]
    public void PullRequestChangeTracker_TracksReviewerRemovalsReadditionsAndRequiredStatusTransitions()
    {
        var seenStore = new JsonSeenMentionStore(Path.Combine(_tempDir, "pr-seen.json"));
        var tracker = new PullRequestChangeTracker(seenStore, new PullRequestMentionExtractor());

        var prAssignedOptional = CreatePr(42, isReviewer: true, isRequired: false);

        // 1. Cold-start seed -> silent
        var seeded = tracker.ProcessReviewerAssignments(
            [prAssignedOptional],
            CurrentUserId,
            OrgUrl,
            isColdStartSeed: true,
            alertEnabled: true,
            alertOnRemovalOrStatusChange: true);
        Assert.Empty(seeded);

        // 2. Optional -> Required transition
        var prRequired = CreatePr(42, isReviewer: true, isRequired: true);
        var toRequired = tracker.ProcessReviewerAssignments(
            [prRequired],
            CurrentUserId,
            OrgUrl,
            isColdStartSeed: false,
            alertEnabled: true,
            alertOnRemovalOrStatusChange: true);
        var reqAlert = Assert.Single(toRequired);
        Assert.Equal(PullRequestReviewerChangeKind.ChangedToRequired, reqAlert.ChangeKind);
        Assert.True(reqAlert.IsRequiredReviewer);

        // 3. Required -> Optional transition
        var toOptional = tracker.ProcessReviewerAssignments(
            [prAssignedOptional],
            CurrentUserId,
            OrgUrl,
            isColdStartSeed: false,
            alertEnabled: true,
            alertOnRemovalOrStatusChange: true);
        var optAlert = Assert.Single(toOptional);
        Assert.Equal(PullRequestReviewerChangeKind.ChangedToOptional, optAlert.ChangeKind);
        Assert.False(optAlert.IsRequiredReviewer);

        // 4. Reviewer removed from active PR
        var prRemoved = CreatePr(42, isReviewer: false, isRequired: false);
        var removed = tracker.ProcessReviewerAssignments(
            [prRemoved],
            CurrentUserId,
            OrgUrl,
            isColdStartSeed: false,
            alertEnabled: true,
            alertOnRemovalOrStatusChange: true);
        var remAlert = Assert.Single(removed);
        Assert.Equal(PullRequestReviewerChangeKind.Removed, remAlert.ChangeKind);

        // 5. Reviewer re-added after removal -> emits fresh Readded alert with unique key
        var readded = tracker.ProcessReviewerAssignments(
            [prRequired],
            CurrentUserId,
            OrgUrl,
            isColdStartSeed: false,
            alertEnabled: true,
            alertOnRemovalOrStatusChange: true);
        var readdAlert = Assert.Single(readded);
        Assert.Equal(PullRequestReviewerChangeKind.Readded, readdAlert.ChangeKind);
        Assert.True(readdAlert.IsRequiredReviewer);
        Assert.NotEqual(reqAlert.AlertKey, readdAlert.AlertKey);
    }

    [Fact]
    public void NotificationFormatting_FormatsWorkItemAssignmentsAndPrReviewerTransitions()
    {
        var now = DateTimeOffset.UtcNow;

        var assignedNotif = MentionNotification.FromWorkItemAssignmentAlert(new WorkItemAssignmentAlert
        {
            AlertKey = "wi:77:assign:3",
            ChangeKind = WorkItemAssignmentChangeKind.AssignedToMe,
            WorkItemId = 77,
            Revision = 3,
            WorkItemType = "Bug",
            Title = "Fix memory leak",
            Project = "Core",
            ChangedByDisplayName = "Bob Smith",
            ChangedAt = now,
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/77"
        });

        Assert.Equal(NotificationSourceKind.WorkItemAssignment, assignedNotif.SourceKind);
        Assert.Equal("Assigned to you", assignedNotif.Snippet);

        var vm = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = assignedNotif.Id,
            SourceKind = assignedNotif.SourceKind,
            ItemId = assignedNotif.ItemId,
            SourceLabel = assignedNotif.SourceLabel,
            Title = assignedNotif.Title,
            Project = assignedNotif.Project,
            AuthorDisplayName = assignedNotif.AuthorDisplayName,
            Snippet = assignedNotif.Snippet,
            DeepLinkUrl = assignedNotif.DeepLinkUrl,
            MentionedAtUtc = assignedNotif.MentionedAtUtc,
            ReceivedAtUtc = now
        });

        Assert.Equal("Assignment", vm.SourceBadgeText);
        Assert.Equal("#77", vm.ItemReference);

        var reassignedNotif = MentionNotification.FromWorkItemAssignmentAlert(new WorkItemAssignmentAlert
        {
            AlertKey = "wi:77:unassign:4",
            ChangeKind = WorkItemAssignmentChangeKind.ReassignedAway,
            WorkItemId = 77,
            Revision = 4,
            WorkItemType = "Bug",
            Title = "Fix memory leak",
            Project = "Core",
            ChangedByDisplayName = "Jane Doe",
            NewAssigneeDisplayName = "Alice Lee",
            ChangedAt = now
        });
        Assert.Equal("Reassigned to Alice Lee", reassignedNotif.Snippet);

        var prRemovedNotif = MentionNotification.FromPullRequestReviewerAlert(new PullRequestReviewerAlert
        {
            AlertKey = "pr:repo-1:42:reviewer:11111111-2222-3333-4444-555555555555:removed:2",
            ChangeKind = PullRequestReviewerChangeKind.Removed,
            PullRequestId = 42,
            RepositoryId = "repo-1",
            PullRequestTitle = "Refactor auth",
            PullRequestCreatedAt = now
        });
        Assert.Equal("Removed as reviewer", prRemovedNotif.Snippet);

        var prRequiredNotif = MentionNotification.FromPullRequestReviewerAlert(new PullRequestReviewerAlert
        {
            AlertKey = "pr:repo-1:42:reviewer:11111111-2222-3333-4444-555555555555:required:3",
            ChangeKind = PullRequestReviewerChangeKind.ChangedToRequired,
            PullRequestId = 42,
            RepositoryId = "repo-1",
            PullRequestTitle = "Refactor auth",
            IsRequiredReviewer = true,
            PullRequestCreatedAt = now
        });
        Assert.Equal("Changed to required reviewer", prRequiredNotif.Snippet);
    }

    [Fact]
    public void SettingsViewModel_PersistsAssignmentAndReviewerTransitionToggles()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var configService = new JsonConfigService(configPath);
        configService.Load();

        var startup = new StubStartupRegistrationService();
        var vm = new SettingsViewModel(configService, startup);

        Assert.True(vm.AlertOnWorkItemAssignedToMe);
        Assert.True(vm.AlertOnWorkItemReassignedAway);
        Assert.True(vm.AlertOnReviewerRemovalOrStatusChange);

        vm.OrganizationUrl = OrgUrl;
        vm.AlertOnWorkItemAssignedToMe = false;
        vm.AlertOnWorkItemReassignedAway = false;
        vm.AlertOnReviewerRemovalOrStatusChange = false;

        Assert.True(vm.HasChanges);
        Assert.True(vm.TrySave());
        Assert.False(vm.HasChanges);

        var reloadedConfigService = new JsonConfigService(configPath);
        var loaded = reloadedConfigService.Load();
        Assert.False(loaded.AlertOnWorkItemAssignedToMe);
        Assert.False(loaded.AlertOnWorkItemReassignedAway);
        Assert.False(loaded.AlertOnReviewerRemovalOrStatusChange);
    }

    private static AzdoUserIdentity CreateCurrentUser() => new(
        CurrentUserId,
        "Jane Doe",
        "jane@contoso.com",
        OrgUrl,
        DateTimeOffset.UtcNow);

    private static WorkItemMetadata CreateWorkItemMetadata(
        int id,
        int rev,
        bool assignedToMe,
        bool assignedToOther = false,
        bool changedByMe = false)
    {
        return new WorkItemMetadata
        {
            Id = id,
            Rev = rev,
            Title = $"Work Item {id}",
            WorkItemType = "Bug",
            TeamProject = "Core",
            HtmlUrl = $"{OrgUrl}/Core/_workitems/edit/{id}",
            AssignedToId = assignedToMe ? CurrentUserId.ToString("D") : (assignedToOther ? OtherUserId.ToString("D") : null),
            AssignedToDisplayName = assignedToMe ? "Jane Doe" : (assignedToOther ? "Bob Smith" : null),
            AssignedToUniqueName = assignedToMe ? "jane@contoso.com" : (assignedToOther ? "bob@contoso.com" : null),
            ChangedById = changedByMe ? CurrentUserId.ToString("D") : OtherUserId.ToString("D"),
            ChangedByDisplayName = changedByMe ? "Jane Doe" : "Bob Smith",
            ChangedByUniqueName = changedByMe ? "jane@contoso.com" : "bob@contoso.com",
            ChangedDate = DateTimeOffset.UtcNow,
            State = "Active"
        };
    }

    private static PullRequestInfo CreatePr(int prId, bool isReviewer, bool isRequired)
    {
        IReadOnlyList<PullRequestReviewer> reviewers = isReviewer
            ? [new PullRequestReviewer { Id = CurrentUserId.ToString("D"), DisplayName = "Jane Doe", IsRequired = isRequired }]
            : [];

        return new PullRequestInfo
        {
            PullRequestId = prId,
            RepositoryId = "repo-1",
            RepositoryName = "addor",
            ProjectName = "Core",
            Title = $"PR {prId}",
            CreatedByDisplayName = "Bob Smith",
            CreationDate = DateTimeOffset.UtcNow,
            Reviewers = reviewers
        };
    }

    private static HttpResponseMessage CreateJsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class RecordingHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class StubConfigService(AppConfig initial) : IConfigService
    {
        public AppConfig Current { get; private set; } = initial;
        public string ConfigFilePath => "memory://config.json";
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
        public AppConfig Load() => Current;
        public AppConfig Save(AppConfig config)
        {
            Update(config);
            return Current;
        }
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            AppConfigValidator.Validate(config, allowEmptyOrganizationUrl);
        public void Update(AppConfig updated)
        {
            var prev = Current;
            Current = updated;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(prev, updated));
        }
    }

    private sealed class StubIdentityService(AzdoUserIdentity identity) : IUserIdentityService
    {
        public Task<AzdoUserIdentity> GetCurrentUserAsync(string organizationUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(identity);
        public void Invalidate(string? organizationUrl = null) { }
    }

    private sealed class StubWorkItemApiClient : IWorkItemApiClient
    {
        public List<int> AssignedIds { get; set; } = [];
        public Dictionary<int, WorkItemMetadata> MetadataById { get; } = [];

        public Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
            string organizationUrl,
            string? project,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyList<int>> QueryAssignedToMeWorkItemIdsAsync(
            string organizationUrl,
            string? project,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([.. AssignedIds]);

        public Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
            string organizationUrl,
            string? project,
            IEnumerable<int> workItemIds,
            CancellationToken cancellationToken = default)
        {
            var results = workItemIds
                .Where(id => MetadataById.ContainsKey(id))
                .Select(id => MetadataById[id])
                .ToArray();
            return Task.FromResult<IReadOnlyList<WorkItemMetadata>>(results);
        }

        public Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
            string organizationUrl,
            string project,
            int workItemId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemComment>>([]);
    }

    private sealed class StubStartupRegistrationService : IStartupRegistrationService
    {
        private bool _enabled;
        public string? LastError => null;
        public bool IsEnabled() => _enabled;
        public bool SetEnabled(bool enabled)
        {
            _enabled = enabled;
            return true;
        }
        public bool Reconcile(bool desiredEnabled) => SetEnabled(desiredEnabled);
    }
}
