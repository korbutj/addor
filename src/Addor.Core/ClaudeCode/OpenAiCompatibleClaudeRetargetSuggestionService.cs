using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Queries the configured OpenAI-compatible local Qwen endpoint to suggest a repository and starter prompt.
/// </summary>
public sealed class OpenAiCompatibleClaudeRetargetSuggestionService : IClaudeRetargetSuggestionService
{
    private const int SuggestMaxTokens = 512;
    private const double SuggestTemperature = 0.2;

    public const string SystemPrompt =
        """
        You help route Azure DevOps notifications to a local Claude Code CLI session.
        Given a notification and a list of configured repositories (name and description), select the single best matching repository and draft a concise, actionable starter prompt for Claude Code.

        Rules:
        - Pick "repository" ONLY from the provided repository names (exact name), or null if none matches or the list is empty.
        - Draft "prompt" as a clear, self-contained instruction for Claude Code referencing the notification's task/PR/work item details and link.
        - Include a brief 1-sentence "reasoning" explaining the repository match (or why none matched).
        - Respond with ONLY a valid JSON object and nothing else:
          {"repository":"<name or null>","prompt":"<starter prompt>","reasoning":"<brief reason>"}
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly IConfigService _configService;
    private readonly ILogger<OpenAiCompatibleClaudeRetargetSuggestionService> _logger;

    public OpenAiCompatibleClaudeRetargetSuggestionService(
        HttpClient httpClient,
        IConfigService configService,
        ILogger<OpenAiCompatibleClaudeRetargetSuggestionService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(configService);

        _httpClient = httpClient;
        _configService = configService;
        _logger = logger ?? NullLogger<OpenAiCompatibleClaudeRetargetSuggestionService>.Instance;
    }

    public async Task<ClaudeRetargetSuggestion> SuggestAsync(
        MentionNotification notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        cancellationToken.ThrowIfCancellationRequested();

        var config = _configService.Current;
        var mappings = config.RepositoryMappings ?? [];

        if (!config.TriageEnabled)
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI triage is disabled in Settings; using deterministic suggestion.");
        }

        var requestUri = OpenAiCompatibleTriageClassifier.BuildChatCompletionsUri(config.TriageEndpointUrl);
        if (requestUri is null)
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI endpoint URL is not configured or invalid; using deterministic suggestion.");
        }

        var modelName = (config.TriageModelName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notification,
                mappings,
                "Local AI model name is not configured; using deterministic suggestion.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(
            config.TriageTimeoutSeconds,
            AppConfig.MinTriageTimeoutSeconds,
            AppConfig.MaxTriageTimeoutSeconds));

        var userPrompt = BuildUserPrompt(notification, mappings);
        var payload = new ChatCompletionRequest(
            Model: modelName,
            Temperature: SuggestTemperature,
            MaxTokens: SuggestMaxTokens,
            Messages:
            [
                new ChatMessage("system", SystemPrompt),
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
                var errorMessage = $"Local AI endpoint returned HTTP {statusCode} ({reason}).";
                _logger.LogWarning("Claude re-target suggestion failed for {NotificationId}: {Error}",
                    notification.Id,
                    errorMessage);
                return ClaudeRetargetFallbackBuilder.BuildFallback(notification, mappings, errorMessage);
            }

            if (!TryExtractMessageContent(responseBody, out var content))
            {
                const string shapeError = "Local AI endpoint returned an unexpected JSON response shape.";
                _logger.LogWarning("Claude re-target suggestion failed for {NotificationId}: {Error}",
                    notification.Id,
                    shapeError);
                return ClaudeRetargetFallbackBuilder.BuildFallback(notification, mappings, shapeError);
            }

            return ClaudeRetargetResponseParser.Parse(content, notification, mappings);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            var timeoutMessage = $"Local AI request timed out after {timeout.TotalSeconds:0.#}s.";
            _logger.LogWarning("Claude re-target suggestion timed out for {NotificationId}: {Error}",
                notification.Id,
                timeoutMessage);
            return ClaudeRetargetFallbackBuilder.BuildFallback(notification, mappings, timeoutMessage);
        }
        catch (HttpRequestException ex)
        {
            var networkError = $"Local AI network error: {ex.Message}";
            _logger.LogWarning(ex, "Claude re-target suggestion network failure for {NotificationId}.", notification.Id);
            return ClaudeRetargetFallbackBuilder.BuildFallback(notification, mappings, networkError);
        }
        catch (JsonException ex)
        {
            var jsonError = $"Local AI returned invalid JSON: {ex.Message}";
            _logger.LogWarning(ex, "Claude re-target suggestion JSON failure for {NotificationId}.", notification.Id);
            return ClaudeRetargetFallbackBuilder.BuildFallback(notification, mappings, jsonError);
        }
    }

    internal static string BuildUserPrompt(
        MentionNotification notification,
        IReadOnlyList<RepositoryMapping> mappings)
    {
        var body = !string.IsNullOrWhiteSpace(notification.FullMessage)
            ? notification.FullMessage.Trim()
            : notification.Snippet.Trim();

        if (body.Length > OpenAiCompatibleTriageClassifier.MaxMessageBodyChars)
        {
            body = body[..OpenAiCompatibleTriageClassifier.MaxMessageBodyChars];
        }

        var sb = new StringBuilder();
        sb.AppendLine("Notification:");
        sb.AppendLine($"Title: {notification.Title}");
        sb.AppendLine($"Project: {notification.Project}");
        sb.AppendLine($"SourceKind: {notification.SourceKind}");
        sb.AppendLine($"SourceLabel: {notification.SourceLabel}");
        sb.AppendLine($"ItemId: {notification.ItemId}");
        sb.AppendLine($"Author: {notification.AuthorDisplayName}");
        sb.AppendLine($"DeepLinkUrl: {notification.DeepLinkUrl}");
        sb.AppendLine("Message:");
        sb.AppendLine(body);
        sb.AppendLine();
        sb.AppendLine("Configured Repositories:");

        if (mappings.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (var mapping in mappings)
            {
                var description = string.IsNullOrWhiteSpace(mapping.Description)
                    ? "(no description)"
                    : mapping.Description.Trim();
                sb.AppendLine($"- {mapping.Name}: {description}");
            }
        }

        return sb.ToString().TrimEnd();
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

    private sealed record ChatCompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);
}
