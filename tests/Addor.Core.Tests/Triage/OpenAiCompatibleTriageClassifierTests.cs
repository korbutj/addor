using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Triage;

public sealed class OpenAiCompatibleTriageClassifierTests
{
    [Theory]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://localhost:11434/v1/", "http://localhost:11434/v1/chat/completions")]
    [InlineData("https://local-llm.internal/", "https://local-llm.internal/chat/completions")]
    [InlineData("http://localhost:11434/v1/chat/completions", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://localhost:11434/v1/chat/completions/", "http://localhost:11434/v1/chat/completions")]
    [InlineData("  http://localhost:11434/v1  ", "http://localhost:11434/v1/chat/completions")]
    public void BuildChatCompletionsUri_NormalizesValidUrls(string input, string expectedUri)
    {
        var actual = OpenAiCompatibleTriageClassifier.BuildChatCompletionsUri(input);

        Assert.NotNull(actual);
        Assert.Equal(expectedUri, actual.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("/v1/chat/completions")]
    [InlineData("ftp://localhost:11434/v1")]
    [InlineData("file:///C:/models/qwen")]
    public void BuildChatCompletionsUri_InvalidUrls_ReturnsNull(string? input)
    {
        var actual = OpenAiCompatibleTriageClassifier.BuildChatCompletionsUri(input);

        Assert.Null(actual);
    }

    [Theory]
    [InlineData("AI", NotificationTriageCategory.Ai)]
    [InlineData("H00man", NotificationTriageCategory.H00man)]
    [InlineData("<think>Minor typo comment on PR.</think>\nAI", NotificationTriageCategory.Ai)]
    public async Task ClassifyAsync_ParsesCompletionContentAndSendsExpectedPayload(
        string modelContent,
        NotificationTriageCategory expectedCategory)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateCompletionResponse(modelContent)));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, NullLogger<OpenAiCompatibleTriageClassifier>.Instance);

        var notification = CreateCommentNotification(
            sourceKind: NotificationSourceKind.PullRequest,
            sourceLabel: "Pull Request",
            title: "Fix typo in README",
            authorDisplayName: "Alice",
            snippet: "Short snippet",
            fullMessage: "Please fix typo 'teh' -> 'the' on line 12.");
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1/",
            "qwen3:8b",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.H00man);

        var category = await classifier.ClassifyAsync(notification, settings);

        Assert.Equal(expectedCategory, category);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://localhost:11434/v1/chat/completions", request.Uri?.AbsoluteUri);

        using var doc = JsonDocument.Parse(request.Body!);
        var root = doc.RootElement;
        Assert.Equal("qwen3:8b", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetInt32());

        var maxTokens = root.GetProperty("max_tokens").GetInt32();
        Assert.InRange(maxTokens, 1, 64);

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());

        var systemMessage = messages[0];
        Assert.Equal("system", systemMessage.GetProperty("role").GetString());
        var systemContent = systemMessage.GetProperty("content").GetString();
        Assert.NotNull(systemContent);
        Assert.Contains("AI:", systemContent, StringComparison.Ordinal);
        Assert.Contains("H00man:", systemContent, StringComparison.Ordinal);
        Assert.Contains("always pick H00man", systemContent, StringComparison.OrdinalIgnoreCase);

        var userMessage = messages[1];
        Assert.Equal("user", userMessage.GetProperty("role").GetString());
        var userContent = userMessage.GetProperty("content").GetString();
        Assert.NotNull(userContent);
        Assert.Contains($"SourceKind: {notification.SourceKind}", userContent, StringComparison.Ordinal);
        Assert.Contains($"SourceLabel: {notification.SourceLabel}", userContent, StringComparison.Ordinal);
        Assert.Contains($"Title: {notification.Title}", userContent, StringComparison.Ordinal);
        Assert.Contains($"Author: {notification.AuthorDisplayName}", userContent, StringComparison.Ordinal);
        Assert.Contains(notification.FullMessage!, userContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClassifyAsync_WhenFullMessageIsNull_FallsBackToSnippetInUserPrompt()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateCompletionResponse("H00man")));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var notification = CreateCommentNotification(
            sourceKind: NotificationSourceKind.WorkItem,
            sourceLabel: "User Story",
            title: "Confirm acceptance criteria",
            authorDisplayName: "Bob",
            snippet: "Can you sign off on the scope?",
            fullMessage: null);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5));

        var category = await classifier.ClassifyAsync(notification, settings);

        Assert.Equal(NotificationTriageCategory.H00man, category);
        var request = Assert.Single(handler.Requests);
        using var doc = JsonDocument.Parse(request.Body!);
        var userContent = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
        Assert.NotNull(userContent);
        Assert.Contains("Can you sign off on the scope?", userContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(NotificationTriageCategory.H00man)]
    [InlineData(NotificationTriageCategory.Ai)]
    public async Task ClassifyAsync_Http500_ReturnsConfiguredFallbackWithoutThrowing(
        NotificationTriageCategory fallbackCategory)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                ReasonPhrase = "Internal Server Error",
                Content = new StringContent("server error")
            }));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5),
            fallbackCategory);

        var result = await classifier.ClassifyAsync(CreateCommentNotification(), settings);

        Assert.Equal(fallbackCategory, result);
    }

    [Theory]
    [InlineData(NotificationTriageCategory.H00man)]
    [InlineData(NotificationTriageCategory.Ai)]
    public async Task ClassifyAsync_ConnectionRefused_ReturnsConfiguredFallbackWithoutThrowing(
        NotificationTriageCategory fallbackCategory)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException(
                "Connection refused",
                new SocketException((int)SocketError.ConnectionRefused)));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5),
            fallbackCategory);

        var result = await classifier.ClassifyAsync(CreateCommentNotification(), settings);

        Assert.Equal(fallbackCategory, result);
    }

    [Fact]
    public async Task ClassifyAsync_TimeoutCancellation_ReturnsFallbackWithoutThrowing()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return CreateCompletionResponse("AI");
        });
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromMilliseconds(30),
            NotificationTriageCategory.H00man);

        var result = await classifier.ClassifyAsync(CreateCommentNotification(), settings);

        Assert.Equal(NotificationTriageCategory.H00man, result);
    }

    [Fact]
    public async Task ClassifyAsync_CallerCancellation_PropagatesOperationCanceledException()
    {
        using var callerCts = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return CreateCompletionResponse("AI");
        });
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(30));

        var classifyTask = classifier.ClassifyAsync(CreateCommentNotification(), settings, callerCts.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        callerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => classifyTask);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not valid json")]
    [InlineData("{}")]
    [InlineData("{\"choices\": []}")]
    [InlineData("{\"choices\": [{\"message\": {}}]}")]
    [InlineData("{\"choices\": [{\"message\": {\"content\": 42}}]}")]
    public async Task ClassifyAsync_MalformedJson_ReturnsFallbackWithoutThrowing(string responseBody)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.H00man);

        var result = await classifier.ClassifyAsync(CreateCommentNotification(), settings);

        Assert.Equal(NotificationTriageCategory.H00man, result);
    }

    [Theory]
    [InlineData(NotificationSourceKind.WorkItemAssignment)]
    [InlineData(NotificationSourceKind.PullRequestReviewer)]
    public async Task ClassifyAsync_NonCommentAlerts_ReturnH00manDeterministicallyWithZeroHttpRequests(
        NotificationSourceKind sourceKind)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP call should not be made for deterministic non-comment alerts."));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var notification = CreateCommentNotification(sourceKind: sourceKind);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.Ai);

        var result = await classifier.ClassifyAsync(notification, settings);

        Assert.Equal(NotificationTriageCategory.H00man, result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TestConnectionAsync_WhenEndpointResponds_ReturnsSucceededWithLatency()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateCompletionResponse("H00man")));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5));

        var result = await classifier.TestConnectionAsync(settings);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Latency);
        Assert.True(result.Latency >= TimeSpan.Zero);
        Assert.Contains("qwen2.5:7b", result.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TestConnectionAsync_Http500_ReturnsFailureWithStatusMessage()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                ReasonPhrase = "Internal Server Error"
            }));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5));

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Latency);
        Assert.Contains("500", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestConnectionAsync_ConnectionRefused_ReturnsFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Connection refused"));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5));

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.Contains("Network error", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestConnectionAsync_Timeout_ReturnsFailure()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return CreateCompletionResponse("H00man");
        });
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen2.5:7b",
            TimeSpan.FromMilliseconds(30));

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.Contains("timed out", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("ftp://localhost:11434/v1")]
    public async Task TestConnectionAsync_InvalidUrl_ReturnsFailureWithoutHttpRequest(string endpointUrl)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP call expected for invalid URL."));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            endpointUrl,
            "qwen2.5:7b",
            TimeSpan.FromSeconds(5));

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.Null(result.Latency);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TestConnectionAsync_EmptyModelName_ReturnsFailureWithoutHttpRequest(string modelName)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No HTTP call expected for empty model name."));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);
        var settings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            modelName,
            TimeSpan.FromSeconds(5));

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.Null(result.Latency);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://api.anthropic.com/v1", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/v1/", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/v1/messages/", "https://api.anthropic.com/v1/messages")]
    public void BuildAnthropicMessagesUri_NormalizesValidUrls(string input, string expectedUri)
    {
        var actual = OpenAiCompatibleTriageClassifier.BuildAnthropicMessagesUri(input);

        Assert.NotNull(actual);
        Assert.Equal(expectedUri, actual.AbsoluteUri);
    }

    [Fact]
    public async Task ClassifyAsync_OpenAiProvider_SendsBearerHeaderAndParsesResponse()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateCompletionResponse("AI")));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var settings = new TriageEndpointSettings(
            "https://api.openai.com/v1",
            "gpt-4o-mini",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.H00man,
            TriageProvider.OpenAi,
            "sk-test-openai-key-1234567890");

        var category = await classifier.ClassifyAsync(CreateCommentNotification(), settings);

        Assert.Equal(NotificationTriageCategory.Ai, category);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.openai.com/v1/chat/completions", request.Uri?.AbsoluteUri);
        Assert.Equal("Bearer sk-test-openai-key-1234567890", request.AuthorizationHeader);

        using var doc = JsonDocument.Parse(request.Body!);
        Assert.Equal("gpt-4o-mini", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("temperature").GetInt32());
        Assert.True(doc.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Fact]
    public async Task ClassifyAsync_OpenAiGpt5Model_UsesMaxCompletionTokensAndOmitsTemperature()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateCompletionResponse("H00man")));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var settings = new TriageEndpointSettings(
            "https://api.openai.com/v1",
            "gpt-5-nano",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.Ai,
            TriageProvider.OpenAi,
            "sk-test-openai-key-1234567890");

        var category = await classifier.ClassifyAsync(CreateCommentNotification(), settings);

        Assert.Equal(NotificationTriageCategory.H00man, category);
        var request = Assert.Single(handler.Requests);
        using var doc = JsonDocument.Parse(request.Body!);
        Assert.Equal("gpt-5-nano", doc.RootElement.GetProperty("model").GetString());
        Assert.True(doc.RootElement.TryGetProperty("max_completion_tokens", out _));
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task ClassifyAndTagAsync_AnthropicProvider_SendsAnthropicHeadersAndParsesContentBlocks()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateAnthropicResponse("""{"category":"AI","tags":["Alice","Core Team"]}""")));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var settings = new TriageEndpointSettings(
            "https://api.anthropic.com/v1",
            "claude-haiku-4-5",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.H00man,
            TriageProvider.Anthropic,
            "sk-ant-test-key-1234567890");

        var result = await classifier.ClassifyAndTagAsync(CreateCommentNotification(), settings);

        Assert.Equal(NotificationTriageCategory.Ai, result.Category);
        Assert.Contains("Alice", result.Tags);
        Assert.Contains("Core Team", result.Tags);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.anthropic.com/v1/messages", request.Uri?.AbsoluteUri);
        Assert.Null(request.AuthorizationHeader);
        Assert.Equal("sk-ant-test-key-1234567890", request.AnthropicApiKeyHeader);
        Assert.Equal("2023-06-01", request.AnthropicVersionHeader);

        using var doc = JsonDocument.Parse(request.Body!);
        var root = doc.RootElement;
        Assert.Equal("claude-haiku-4-5", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetInt32());
        Assert.True(root.GetProperty("max_tokens").GetInt32() > 0);
        Assert.Contains("JSON object", root.GetProperty("system").GetString(), StringComparison.Ordinal);

        var messages = root.GetProperty("messages");
        Assert.Equal(1, messages.GetArrayLength());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
    }

    [Theory]
    [InlineData(TriageProvider.OpenAi, "https://api.openai.com/v1", "gpt-4o-mini", "OpenAI API key is required.")]
    [InlineData(TriageProvider.Anthropic, "https://api.anthropic.com/v1", "claude-haiku-4-5", "Anthropic API key is required.")]
    public async Task TestConnectionAsync_CloudProviderWithoutApiKey_FailsWithoutSendingHttpRequest(
        TriageProvider provider,
        string endpointUrl,
        string modelName,
        string expectedMessage)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP request should not have been sent."));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var settings = new TriageEndpointSettings(
            endpointUrl,
            modelName,
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.H00man,
            provider,
            ApiKey: null);

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.Equal(expectedMessage, result.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("""{"category":"H00man","priority":"P0","tags":["Alice"]}""", NotificationTriageCategory.H00man, NotificationPriority.P0)]
    [InlineData("""{"category":"H00man","priority":"P1","tags":[]}""", NotificationTriageCategory.H00man, NotificationPriority.P1)]
    [InlineData("""{"category":"AI","priority":"P2","tags":[]}""", NotificationTriageCategory.Ai, NotificationPriority.P2)]
    [InlineData("""{"category":"AI","priority":"p3","tags":[]}""", NotificationTriageCategory.Ai, NotificationPriority.P3)]
    public async Task ClassifyAndTagAsync_ParsesPriorityFromLlmResponse(
        string jsonContent,
        NotificationTriageCategory expectedCategory,
        NotificationPriority expectedPriority)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateCompletionResponse(jsonContent)));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var settings = new TriageEndpointSettings("http://localhost:11434/v1", "qwen3:8b", TimeSpan.FromSeconds(5));
        var result = await classifier.ClassifyAndTagAsync(CreateCommentNotification(), settings);

        Assert.Equal(expectedCategory, result.Category);
        Assert.Equal(expectedPriority, result.Priority);
    }

    [Theory]
    [InlineData(NotificationSourceKind.WorkItemAssignment)]
    [InlineData(NotificationSourceKind.PullRequestReviewer)]
    public async Task ClassifyAndTagAsync_FastPathKinds_ReturnUnknownPriority(NotificationSourceKind kind)
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(CreateCompletionResponse("""{"category":"AI","priority":"P2","tags":[]}"""));
        });
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var settings = new TriageEndpointSettings("http://localhost:11434/v1", "qwen3:8b", TimeSpan.FromSeconds(5));
        var result = await classifier.ClassifyAndTagAsync(CreateCommentNotification(sourceKind: kind), settings);

        Assert.False(called);
        Assert.Equal(NotificationTriageCategory.H00man, result.Category);
        Assert.Equal(NotificationPriority.Unknown, result.Priority);
    }

    [Fact]
    public async Task ClassifyAndTagAsync_OnFailureOrNonPositiveTimeout_ReturnsUnknownPriority()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var httpClient = new HttpClient(handler);
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient);

        var failureSettings = new TriageEndpointSettings(
            "http://localhost:11434/v1",
            "qwen3:8b",
            TimeSpan.FromSeconds(5),
            NotificationTriageCategory.H00man);
        var failedResult = await classifier.ClassifyAndTagAsync(CreateCommentNotification(), failureSettings);

        Assert.Equal(NotificationTriageCategory.H00man, failedResult.Category);
        Assert.Equal(NotificationPriority.Unknown, failedResult.Priority);

        var zeroTimeoutSettings = failureSettings with { Timeout = TimeSpan.Zero };
        var timeoutResult = await classifier.ClassifyAndTagAsync(CreateCommentNotification(), zeroTimeoutSettings);

        Assert.Equal(NotificationTriageCategory.H00man, timeoutResult.Category);
        Assert.Equal(NotificationPriority.Unknown, timeoutResult.Priority);
    }

    private static MentionNotification CreateCommentNotification(
        NotificationSourceKind sourceKind = NotificationSourceKind.WorkItem,
        string sourceLabel = "Bug",
        string title = "Test item",
        string authorDisplayName = "Ada",
        string snippet = "@dev please check",
        string? fullMessage = "@dev please check full comment") => new()
    {
        Id = $"test:{sourceKind}:1",
        SourceKind = sourceKind,
        ItemId = 42,
        SourceLabel = sourceLabel,
        Title = title,
        Project = "Core",
        AuthorDisplayName = authorDisplayName,
        Snippet = snippet,
        FullMessage = fullMessage,
        DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/42",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero)
    };

    private static HttpResponseMessage CreateCompletionResponse(string content)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant",
                        content
                    }
                }
            }
        });

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage CreateAnthropicResponse(string text)
    {
        var payload = JsonSerializer.Serialize(new
        {
            id = "msg_test",
            type = "message",
            role = "assistant",
            content = new[]
            {
                new
                {
                    type = "text",
                    text
                }
            }
        });

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }

    private sealed record RecordedHttpRequest(
        HttpMethod Method,
        Uri? Uri,
        string? Body,
        string? AuthorizationHeader,
        string? AnthropicApiKeyHeader,
        string? AnthropicVersionHeader);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<RecordedHttpRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var authHeader = request.Headers.Authorization?.ToString();
            var anthropicKey = request.Headers.TryGetValues("x-api-key", out var keyValues)
                ? keyValues.FirstOrDefault()
                : null;
            var anthropicVersion = request.Headers.TryGetValues("anthropic-version", out var versionValues)
                ? versionValues.FirstOrDefault()
                : null;
            Requests.Add(new RecordedHttpRequest(
                request.Method,
                request.RequestUri,
                body,
                authHeader,
                anthropicKey,
                anthropicVersion));

            return await responder(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
