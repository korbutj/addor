using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Addor.Core.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Triage;

/// <summary>
/// Notification triage classifier that queries an OpenAI-compatible local chat completions endpoint.
/// </summary>
public sealed class OpenAiCompatibleTriageClassifier : INotificationTriageClassifier
{
    internal const int MaxMessageBodyChars = 4000;
    private const int ClassifyMaxTokens = 64;
    private const int ClassifyAndTagMaxTokens = 192;
    private const int TestConnectionMaxTokens = 8;

    /// <summary>
    /// System prompt instructing the model to classify notifications strictly as <c>AI</c> or <c>H00man</c>.
    /// </summary>
    public const string SystemPrompt =
        """
        You classify incoming Azure DevOps notifications strictly as either AI or H00man.

        Categories:
        - AI: minor or mechanical work redirectable to Claude (such as minor AI PR review comments, small formatting/style/typo/nitpick suggestions, or straightforward mechanical fixes).
        - H00man: items requiring human verification, judgment, or decision-making (such as user story tags, major PR review comments, architecture/design discussions, business requirements, or approvals).

        Output rules:
        - Respond with ONLY AI or H00man and nothing else.
        - Whenever you are unsure or the notification is ambiguous, you MUST always pick H00man.
        """;

    /// <summary>
    /// System prompt instructing the model to classify notifications and extract connected people and team tags as JSON.
    /// </summary>
    public const string TaggingSystemPrompt =
        """
        You classify incoming Azure DevOps notifications as either AI or H00man and extract connected people and team tags.

        Categories:
        - AI: minor or mechanical work redirectable to Claude (such as minor AI PR review comments, small formatting/style/typo/nitpick suggestions, or straightforward mechanical fixes).
        - H00man: items requiring human verification, judgment, or decision-making (such as user story tags, major PR review comments, architecture/design discussions, business requirements, or approvals).

        Tags:
        - Include full names or usernames of people connected to the notification (author/reviewer and anyone mentioned or discussed, e.g. "John Nowak", "Seth", "Eric").
        - Include team names if the notification is team-wide or mentions a team (e.g. "Team XYZ").
        - Do not include "Unknown", generic words, or duplicate names.

        Output rules:
        - Respond with ONLY a single-line JSON object and nothing else:
          {"category":"AI"|"H00man","tags":["Name 1","Team XYZ"]}
        - Whenever you are unsure about category, you MUST always pick H00man.
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<OpenAiCompatibleTriageClassifier> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenAiCompatibleTriageClassifier"/> class.
    /// </summary>
    /// <param name="httpClient">Dedicated <see cref="HttpClient"/> for local triage endpoint requests.</param>
    /// <param name="logger">Optional logger instance.</param>
    public OpenAiCompatibleTriageClassifier(
        HttpClient httpClient,
        ILogger<OpenAiCompatibleTriageClassifier>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _logger = logger ?? NullLogger<OpenAiCompatibleTriageClassifier>.Instance;
    }

    /// <summary>
    /// Builds a validated <c>/chat/completions</c> URI from an <c>http</c> or <c>https</c> endpoint URL.
    /// </summary>
    public static Uri? BuildChatCompletionsUri(string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        var builder = new UriBuilder(uri);
        var trimmedPath = builder.Path.TrimEnd('/');
        if (trimmedPath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = trimmedPath;
        }
        else
        {
            builder.Path = string.IsNullOrEmpty(trimmedPath)
                ? "/chat/completions"
                : $"{trimmedPath}/chat/completions";
        }

        return builder.Uri;
    }

    /// <inheritdoc />
    public async Task<NotificationTriageCategory> ClassifyAsync(
        MentionNotification notification,
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        if (notification.SourceKind is NotificationSourceKind.WorkItemAssignment or NotificationSourceKind.PullRequestReviewer)
        {
            return NotificationTriageCategory.H00man;
        }

        var requestUri = BuildChatCompletionsUri(settings.EndpointUrl);
        if (requestUri is null)
        {
            _logger.LogWarning(
                "Triage endpoint URL '{EndpointUrl}' is invalid; falling back to {FallbackCategory}.",
                settings.EndpointUrl,
                settings.FallbackCategory);
            return settings.FallbackCategory;
        }

        if (string.IsNullOrWhiteSpace(settings.ModelName))
        {
            _logger.LogWarning(
                "Triage model name is missing; falling back to {FallbackCategory}.",
                settings.FallbackCategory);
            return settings.FallbackCategory;
        }

        if (settings.Timeout <= TimeSpan.Zero)
        {
            _logger.LogWarning(
                "Triage timeout {Timeout} is not positive; falling back to {FallbackCategory}.",
                settings.Timeout,
                settings.FallbackCategory);
            return settings.FallbackCategory;
        }

        var userPrompt = BuildUserPrompt(notification);
        var result = await SendChatCompletionAsync(
            requestUri,
            settings.ModelName.Trim(),
            userPrompt,
            ClassifyMaxTokens,
            settings.Timeout,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _logger.LogWarning(
                "Triage classification failed for notification {NotificationId} ({Error}); falling back to {FallbackCategory}.",
                notification.Id,
                result.ErrorMessage,
                settings.FallbackCategory);
            return settings.FallbackCategory;
        }

        return TriageResponseParser.Parse(result.Content, settings.FallbackCategory);
    }

    /// <inheritdoc />
    public async Task<NotificationTriageResult> ClassifyAndTagAsync(
        MentionNotification notification,
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        var deterministicTags = NotificationTagExtractor.Extract(notification);

        if (notification.SourceKind is NotificationSourceKind.WorkItemAssignment or NotificationSourceKind.PullRequestReviewer)
        {
            return new NotificationTriageResult(NotificationTriageCategory.H00man, deterministicTags);
        }

        var requestUri = BuildChatCompletionsUri(settings.EndpointUrl);
        if (requestUri is null ||
            string.IsNullOrWhiteSpace(settings.ModelName) ||
            settings.Timeout <= TimeSpan.Zero)
        {
            return new NotificationTriageResult(settings.FallbackCategory, deterministicTags);
        }

        var userPrompt = BuildUserPrompt(notification);
        var result = await SendChatCompletionAsync(
            requestUri,
            settings.ModelName.Trim(),
            userPrompt,
            ClassifyAndTagMaxTokens,
            settings.Timeout,
            cancellationToken,
            TaggingSystemPrompt).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _logger.LogWarning(
                "Triage classification and tagging failed for notification {NotificationId} ({Error}); falling back to {FallbackCategory}.",
                notification.Id,
                result.ErrorMessage,
                settings.FallbackCategory);
            return new NotificationTriageResult(settings.FallbackCategory, deterministicTags);
        }

        var parsed = TriageResponseParser.ParseTriageAndTags(result.Content, settings.FallbackCategory);
        var mergedTags = NotificationTagExtractor.MergeTags(deterministicTags, parsed.Tags);
        return new NotificationTriageResult(parsed.Category, mergedTags);
    }

    /// <inheritdoc />
    public async Task<TriageConnectionTestResult> TestConnectionAsync(
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        var requestUri = BuildChatCompletionsUri(settings.EndpointUrl);
        if (requestUri is null)
        {
            return new TriageConnectionTestResult(false, "Endpoint URL must be a valid http or https URL.");
        }

        if (string.IsNullOrWhiteSpace(settings.ModelName))
        {
            return new TriageConnectionTestResult(false, "Model name is required.");
        }

        if (settings.Timeout <= TimeSpan.Zero)
        {
            return new TriageConnectionTestResult(false, "Timeout must be greater than zero.");
        }

        var modelName = settings.ModelName.Trim();
        var stopwatch = Stopwatch.StartNew();
        var result = await SendChatCompletionAsync(
            requestUri,
            modelName,
            "Connection test: reply with H00man.",
            TestConnectionMaxTokens,
            settings.Timeout,
            cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        var elapsed = stopwatch.Elapsed;
        if (!result.Succeeded)
        {
            return new TriageConnectionTestResult(false, result.ErrorMessage ?? "Connection test failed.", elapsed);
        }

        var latencyMs = Math.Max(0, (long)Math.Round(elapsed.TotalMilliseconds));
        return new TriageConnectionTestResult(
            true,
            $"Connected to '{modelName}' ({latencyMs} ms).",
            elapsed);
    }

    private static string BuildUserPrompt(MentionNotification notification)
    {
        var body = !string.IsNullOrWhiteSpace(notification.FullMessage)
            ? notification.FullMessage.Trim()
            : notification.Snippet.Trim();

        if (body.Length > MaxMessageBodyChars)
        {
            body = body[..MaxMessageBodyChars];
        }

        return
            $"""
            SourceKind: {notification.SourceKind}
            SourceLabel: {notification.SourceLabel}
            Title: {notification.Title}
            Author: {notification.AuthorDisplayName}
            Message:
            {body}
            """;
    }

    private async Task<ChatCompletionCallResult> SendChatCompletionAsync(
        Uri requestUri,
        string modelName,
        string userPrompt,
        int maxTokens,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string systemPrompt = SystemPrompt)
    {
        var payload = new ChatCompletionRequest(
            Model: modelName,
            Temperature: 0,
            MaxTokens: maxTokens,
            Messages:
            [
                new ChatMessage("system", systemPrompt),
                new ChatMessage("user", userPrompt)
            ]);

        var requestJson = JsonSerializer.Serialize(payload, JsonOptions);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, linkedCts.Token)
                .ConfigureAwait(false);

            var responseBody = response.Content is null
                ? string.Empty
                : await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                return ChatCompletionCallResult.Failure($"Endpoint returned HTTP {statusCode} ({reason}).");
            }

            if (!TryExtractMessageContent(responseBody, out var content))
            {
                return ChatCompletionCallResult.Failure("Endpoint returned an unexpected JSON response shape.");
            }

            return ChatCompletionCallResult.Success(content);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ChatCompletionCallResult.Failure($"Request timed out after {timeout.TotalSeconds:0.#}s.");
        }
        catch (HttpRequestException ex)
        {
            return ChatCompletionCallResult.Failure($"Network error: {ex.Message}");
        }
        catch (JsonException ex)
        {
            return ChatCompletionCallResult.Failure($"Invalid JSON response: {ex.Message}");
        }
    }

    private static bool TryExtractMessageContent(string responseBody, out string? content)
    {
        content = null;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choicesElement) ||
            choicesElement.ValueKind != JsonValueKind.Array ||
            choicesElement.GetArrayLength() == 0)
        {
            return false;
        }

        var firstChoice = choicesElement[0];
        if (firstChoice.ValueKind != JsonValueKind.Object ||
            !firstChoice.TryGetProperty("message", out var messageElement) ||
            messageElement.ValueKind != JsonValueKind.Object ||
            !messageElement.TryGetProperty("content", out var contentElement) ||
            contentElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        content = contentElement.GetString();
        return content is not null;
    }

    private readonly record struct ChatCompletionCallResult(bool Succeeded, string? Content, string? ErrorMessage)
    {
        public static ChatCompletionCallResult Success(string? content) => new(true, content, null);

        public static ChatCompletionCallResult Failure(string errorMessage) => new(false, null, errorMessage);
    }

    private sealed record ChatCompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("temperature")] int Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);
}
