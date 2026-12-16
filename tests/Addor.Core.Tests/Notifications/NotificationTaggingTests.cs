using System.Net;
using System.Net.Http;
using System.Text;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Notifications;

public sealed class NotificationTaggingTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "AddorTaggingTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void Extract_PullRequestReviewByJohnNowak_IncludesJohnNowakTag()
    {
        var notification = new MentionNotification
        {
            Id = "pr-101-comment-1",
            SourceKind = NotificationSourceKind.OwnedPullRequestComment,
            ItemId = 101,
            SourceLabel = "PR Comment",
            Title = "Refactor auth handler",
            AuthorDisplayName = "John Nowak",
            Snippet = "Looks good, just one question on token refresh.",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var tags = NotificationTagExtractor.Extract(notification);

        Assert.Equal(["John Nowak"], tags);
    }

    [Fact]
    public void Extract_UserStoryMentioningSethAndEric_IncludesBothPeople()
    {
        var notification = new MentionNotification
        {
            Id = "wi-202-comment-5",
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 202,
            SourceLabel = "User Story",
            Title = "Billing invoice export",
            AuthorDisplayName = "Alice",
            Snippet = "@Seth and @Eric can you confirm the CSV columns?",
            FullMessage = "@Seth and @Eric can you confirm the CSV columns? Email billing@example.com.",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var tags = NotificationTagExtractor.Extract(notification);

        Assert.Contains("Alice", tags);
        Assert.Contains("Seth", tags);
        Assert.Contains("Eric", tags);
        Assert.DoesNotContain("example.com", tags);
    }

    [Fact]
    public void Extract_TeamWideNotificationWithMentions_IncludesTeamAndPeople()
    {
        var notification = new MentionNotification
        {
            Id = "wi-303-comment-2",
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 303,
            SourceLabel = "User Story",
            Title = "Team XYZ deployment readiness",
            AuthorDisplayName = "Unknown",
            Snippet = "Heads up Team XYZ: @Seth and @Eric please sign off.",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var tags = NotificationTagExtractor.Extract(notification);

        Assert.Equal(["Team XYZ", "Seth", "Eric"], tags);
    }

    [Fact]
    public void Extract_WorkItemReassigned_IncludesChangedByAndNewAssignee()
    {
        var notification = new MentionNotification
        {
            Id = "wi-404-assign",
            SourceKind = NotificationSourceKind.WorkItemAssignment,
            ItemId = 404,
            SourceLabel = "User Story",
            Title = "Fix retry policy",
            AuthorDisplayName = "John Nowak",
            Snippet = "Reassigned to Seth",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var tags = NotificationTagExtractor.Extract(notification);

        Assert.Equal(["John Nowak", "Seth"], tags);
    }

    [Theory]
    [InlineData("{\"category\":\"H00man\",\"tags\":[\"Team XYZ\",\"Seth\",\"Eric\"]}", NotificationTriageCategory.H00man, new[] { "Team XYZ", "Seth", "Eric" })]
    [InlineData("<think>User story discussion mentioning Seth, Eric, and Team XYZ.</think>\n```json\n{\"category\":\"H00man\",\"tags\":[\"@Seth\",\"Eric\",\"Team XYZ\",\"seth\"]}\n```", NotificationTriageCategory.H00man, new[] { "Seth", "Eric", "Team XYZ" })]
    [InlineData("AI", NotificationTriageCategory.Ai, new string[0])]
    public void ParseTriageAndTags_ParsesJsonThinkBlocksAndPlainFallback(
        string rawContent,
        NotificationTriageCategory expectedCategory,
        string[] expectedTags)
    {
        var result = TriageResponseParser.ParseTriageAndTags(rawContent, NotificationTriageCategory.H00man);

        Assert.Equal(expectedCategory, result.Category);
        Assert.Equal(expectedTags, result.Tags);
    }

    [Fact]
    public async Task ClassifyAndTagAsync_MergesLlmTagsWithDeterministicTags()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "choices": [
                        {
                          "message": {
                            "content": "{\"category\":\"H00man\",\"tags\":[\"Team XYZ\",\"Seth\",\"Eric\"]}"
                          }
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            }));

        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, NullLogger<OpenAiCompatibleTriageClassifier>.Instance);

        var notification = new MentionNotification
        {
            Id = "wi-505-comment-1",
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 505,
            SourceLabel = "User Story",
            Title = "Cross-team sync",
            AuthorDisplayName = "John Nowak",
            Snippet = "Seth and Eric should align with Team XYZ.",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var settings = new TriageEndpointSettings("http://localhost:11434/v1", "qwen3:8b", TimeSpan.FromSeconds(5));
        var result = await classifier.ClassifyAndTagAsync(notification, settings);

        Assert.Equal(NotificationTriageCategory.H00man, result.Category);
        Assert.Equal(["John Nowak", "Team XYZ", "Seth", "Eric"], result.Tags);
    }

    [Fact]
    public async Task ClassifyAndTagAsync_ReviewerAlert_ShortCircuitsWithDeterministicTags()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var notification = new MentionNotification
        {
            Id = "pr-606-reviewer",
            SourceKind = NotificationSourceKind.PullRequestReviewer,
            ItemId = 606,
            SourceLabel = "PR Reviewer",
            Title = "Add telemetry",
            AuthorDisplayName = "John Nowak",
            Snippet = "Assigned as required reviewer",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var settings = new TriageEndpointSettings("http://localhost:11434/v1", "qwen3:8b", TimeSpan.FromSeconds(5));
        var result = await classifier.ClassifyAndTagAsync(notification, settings);

        Assert.False(called);
        Assert.Equal(NotificationTriageCategory.H00man, result.Category);
        Assert.Equal(["John Nowak"], result.Tags);
    }

    [Fact]
    public async Task NotificationServiceAndTriageService_PersistAndRetriageTags()
    {
        Directory.CreateDirectory(_tempDirectory);
        var statePath = Path.Combine(_tempDirectory, "notification-state.json");
        var store = new JsonNotificationStateStore(statePath);
        using var notificationService = new NotificationService(store, new NoOpBrowserLauncher());

        notificationService.AddMentions(
        [
            new MentionNotification
            {
                Id = "wi-707-comment-1",
                SourceKind = NotificationSourceKind.WorkItem,
                ItemId = 707,
                SourceLabel = "User Story",
                Title = "Discuss rollout",
                AuthorDisplayName = "John Nowak",
                Snippet = "Looping in @Seth",
                Tags = ["John Nowak", "Seth"],
                MentionedAtUtc = DateTimeOffset.UtcNow
            }
        ]);

        var vm = Assert.Single(notificationService.Mentions);
        Assert.True(vm.HasTags);
        Assert.Equal(["John Nowak", "Seth"], vm.Tags);

        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 5
        });

        var classifier = new StubTriageClassifier(
            new NotificationTriageResult(NotificationTriageCategory.H00man, ["Team XYZ", "Eric"], NotificationPriority.P1));

        using var triageService = new NotificationTriageService(notificationService, classifier, configService);
        var category = await triageService.RetriageItemAsync("wi-707-comment-1");

        Assert.Equal(NotificationTriageCategory.H00man, category);
        Assert.Equal(NotificationPriority.P1, vm.Priority);
        Assert.Equal(["John Nowak", "Seth", "Team XYZ", "Eric"], vm.Tags);

        // Reload from disk to verify persistence.
        using var reloadedService = new NotificationService(new JsonNotificationStateStore(statePath), new NoOpBrowserLauncher());
        reloadedService.Load();
        var reloadedVm = Assert.Single(reloadedService.Mentions);
        Assert.Equal(NotificationPriority.P1, reloadedVm.Priority);
        Assert.Equal(["John Nowak", "Seth", "Team XYZ", "Eric"], reloadedVm.Tags);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class NoOpBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "config.json";

        public AppConfig Current { get; } = current;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged
        {
            add { }
            remove { }
        }

        public AppConfig Load() => Current;

        public AppConfig Save(AppConfig config) => config;

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
    }

    private sealed class StubTriageClassifier(NotificationTriageResult result) : INotificationTriageClassifier
    {
        public Task<NotificationTriageCategory> ClassifyAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result.Category);

        public Task<NotificationTriageResult> ClassifyAndTagAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result);

        public Task<TriageConnectionTestResult> TestConnectionAsync(
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TriageConnectionTestResult(true, "OK"));
    }
}
