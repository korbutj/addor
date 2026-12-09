using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeRetargetSuggestionServiceTests
{
    private static readonly MentionNotification SampleNotification = new()
    {
        Id = "wi-123",
        SourceKind = NotificationSourceKind.WorkItem,
        ItemId = 123,
        SourceLabel = "Bug",
        Title = "Settings window flickers",
        Project = "Addor",
        AuthorDisplayName = "Alex",
        Snippet = "Flicker on theme change",
        FullMessage = "The settings window flickers when switching themes.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_workitems/edit/123",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero)
    };

    private static readonly IReadOnlyList<RepositoryMapping> SampleMappings =
    [
        new RepositoryMapping
        {
            Name = "Addor",
            LocalPath = @"C:\secret\repos\addor",
            Description = "WPF desktop tray app"
        }
    ];

    [Fact]
    public async Task SuggestAsync_WhenTriageDisabled_ReturnsDeterministicFallbackWithoutHttpCall()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = false,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        var result = await service.SuggestAsync(SampleNotification);

        Assert.False(called);
        Assert.False(result.UsedAi);
        Assert.Contains("disabled", result.FallbackReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\secret\repos\addor", result.SuggestedLocalPath);
        Assert.Contains("Bug #123", result.SuggestedPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestAsync_WhenEndpointReturnsValidJson_ReturnsAiSuggestionAndOmitsLocalPathFromPayload()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync();
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"repository":"Addor","prompt":"Fix theme flicker in Bug #123.","reasoning":"Matches WPF tray app."}"""
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            };
        });

        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 5,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        var result = await service.SuggestAsync(SampleNotification);

        Assert.NotNull(capturedBody);
        Assert.DoesNotContain(@"C:\secret\repos\addor", capturedBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WPF desktop tray app", capturedBody, StringComparison.Ordinal);

        Assert.True(result.UsedAi);
        Assert.Null(result.FallbackReason);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\secret\repos\addor", result.SuggestedLocalPath);
        Assert.Equal("Fix theme flicker in Bug #123.", result.SuggestedPrompt);
        Assert.Equal("Matches WPF tray app.", result.Reasoning);
    }

    [Fact]
    public async Task SuggestAsync_OnHttpErrorNetworkErrorOrTimeout_ReturnsDeterministicFallback()
    {
        var httpErrorHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var networkErrorHandler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Connection refused"));
        var timeoutHandler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var config = new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 1,
            RepositoryMappings = SampleMappings
        };
        var configService = new StubConfigService(config);

        var httpResult = await new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(httpErrorHandler), configService).SuggestAsync(SampleNotification);
        Assert.False(httpResult.UsedAi);
        Assert.Contains("HTTP 500", httpResult.FallbackReason, StringComparison.Ordinal);

        var netResult = await new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(networkErrorHandler), configService).SuggestAsync(SampleNotification);
        Assert.False(netResult.UsedAi);
        Assert.Contains("Network error", netResult.FallbackReason, StringComparison.OrdinalIgnoreCase);

        var timeoutResult = await new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(timeoutHandler), configService).SuggestAsync(SampleNotification);
        Assert.False(timeoutResult.UsedAi);
        Assert.Contains("timed out", timeoutResult.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current => current;
#pragma warning disable CS0067
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
#pragma warning restore CS0067
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
        public AppConfig Load() => current;
        public AppConfig Save(AppConfig config) => config;
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
