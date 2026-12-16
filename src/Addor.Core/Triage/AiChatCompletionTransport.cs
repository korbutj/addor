using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Addor.Core.Configuration;

namespace Addor.Core.Triage;

internal readonly record struct AiCompletionCallResult(bool Succeeded, string? Content, string? ErrorMessage)
{
    public static AiCompletionCallResult Success(string? content) => new(true, content, null);

    public static AiCompletionCallResult Failure(string errorMessage) => new(false, null, errorMessage);
}

/// <summary>
/// Shared HTTP transport for Local OpenAI-compatible, OpenAI, and Anthropic text completion endpoints.
/// </summary>
internal static class AiChatCompletionTransport
{
    internal const string AnthropicVersion = "2023-06-01";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static Uri? BuildRequestUri(TriageProvider provider, string? endpointUrl) => provider switch
    {
        TriageProvider.Anthropic => BuildAnthropicMessagesUri(endpointUrl),
        _ => BuildChatCompletionsUri(endpointUrl)
    };

    public static Uri? BuildChatCompletionsUri(string? endpointUrl)
    {
        var uri = TryParseHttpUri(endpointUrl);
        if (uri is null)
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

    public static Uri? BuildAnthropicMessagesUri(string? endpointUrl)
    {
        var uri = TryParseHttpUri(endpointUrl);
        if (uri is null)
        {
            return null;
        }

        var builder = new UriBuilder(uri);
        var trimmedPath = builder.Path.TrimEnd('/');
        if (trimmedPath.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = trimmedPath;
        }
        else if (string.IsNullOrEmpty(trimmedPath))
        {
            builder.Path = "/v1/messages";
        }
        else
        {
            builder.Path = $"{trimmedPath}/messages";
        }

        return builder.Uri;
    }

    public static string GetProviderDisplayName(TriageProvider provider) => provider switch
    {
        TriageProvider.OpenAi => "OpenAI",
        TriageProvider.Anthropic => "Anthropic",
        TriageProvider.ClaudeCli => "Claude CLI",
        TriageProvider.CodexCli => "Codex CLI",
        TriageProvider.CustomCli => "Custom CLI",
        _ => "Local AI"
    };

    public static async Task<AiCompletionCallResult> SendAsync(
        HttpClient httpClient,
        TriageProvider provider,
        Uri requestUri,
        string? apiKey,
        string modelName,
        string systemPrompt,
        string userPrompt,
        double temperature,
        int maxTokens,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var trimmedApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        if (provider is TriageProvider.OpenAi or TriageProvider.Anthropic && trimmedApiKey is null)
        {
            return AiCompletionCallResult.Failure($"{GetProviderDisplayName(provider)} API key is required.");
        }

        var requestJson = BuildRequestJson(provider, modelName, systemPrompt, userPrompt, temperature, maxTokens);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (provider == TriageProvider.Anthropic)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", trimmedApiKey!);
                request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
            }
            else if (trimmedApiKey is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedApiKey);
            }

            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, linkedCts.Token)
                .ConfigureAwait(false);

            var responseBody = response.Content is null
                ? string.Empty
                : await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                return AiCompletionCallResult.Failure($"Endpoint returned HTTP {statusCode} ({reason}).");
            }

            var extracted = provider == TriageProvider.Anthropic
                ? TryExtractAnthropicContent(responseBody, out var content)
                : TryExtractOpenAiContent(responseBody, out content);

            if (!extracted)
            {
                return AiCompletionCallResult.Failure("Endpoint returned an unexpected JSON response shape.");
            }

            return AiCompletionCallResult.Success(content);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AiCompletionCallResult.Failure($"Request timed out after {timeout.TotalSeconds:0.#}s.");
        }
        catch (HttpRequestException ex)
        {
            return AiCompletionCallResult.Failure($"Network error: {ex.Message}");
        }
        catch (JsonException ex)
        {
            return AiCompletionCallResult.Failure($"Invalid JSON response: {ex.Message}");
        }
    }

    private static Uri? TryParseHttpUri(string? endpointUrl)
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

        return string.IsNullOrWhiteSpace(uri.Host) ? null : uri;
    }

    private static string BuildRequestJson(
        TriageProvider provider,
        string modelName,
        string systemPrompt,
        string userPrompt,
        double temperature,
        int maxTokens)
    {
        if (provider == TriageProvider.Anthropic)
        {
            if (temperature == 0)
            {
                var payload = new AnthropicMessagesIntTempRequest(
                    Model: modelName,
                    MaxTokens: maxTokens,
                    Temperature: 0,
                    System: systemPrompt,
                    Messages: [new ChatMessage("user", userPrompt)]);
                return JsonSerializer.Serialize(payload, JsonOptions);
            }
            else
            {
                var payload = new AnthropicMessagesRequest(
                    Model: modelName,
                    MaxTokens: maxTokens,
                    Temperature: temperature,
                    System: systemPrompt,
                    Messages: [new ChatMessage("user", userPrompt)]);
                return JsonSerializer.Serialize(payload, JsonOptions);
            }
        }

        if (provider == TriageProvider.OpenAi && UsesOpenAiReasoningParameters(modelName))
        {
            var payload = new OpenAiReasoningChatCompletionRequest(
                Model: modelName,
                MaxCompletionTokens: maxTokens,
                Messages:
                [
                    new ChatMessage("system", systemPrompt),
                    new ChatMessage("user", userPrompt)
                ]);
            return JsonSerializer.Serialize(payload, JsonOptions);
        }

        if (temperature == 0)
        {
            var payload = new OpenAiChatCompletionIntTempRequest(
                Model: modelName,
                Temperature: 0,
                MaxTokens: maxTokens,
                Messages:
                [
                    new ChatMessage("system", systemPrompt),
                    new ChatMessage("user", userPrompt)
                ]);
            return JsonSerializer.Serialize(payload, JsonOptions);
        }
        else
        {
            var payload = new OpenAiChatCompletionRequest(
                Model: modelName,
                Temperature: temperature,
                MaxTokens: maxTokens,
                Messages:
                [
                    new ChatMessage("system", systemPrompt),
                    new ChatMessage("user", userPrompt)
                ]);
            return JsonSerializer.Serialize(payload, JsonOptions);
        }
    }

    private static bool UsesOpenAiReasoningParameters(string modelName) =>
        modelName.StartsWith("o1", StringComparison.OrdinalIgnoreCase) ||
        modelName.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
        modelName.StartsWith("o4", StringComparison.OrdinalIgnoreCase) ||
        modelName.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase);

    private static bool TryExtractOpenAiContent(string responseBody, out string? content)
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

    private static bool TryExtractAnthropicContent(string responseBody, out string? content)
    {
        content = null;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("content", out var contentArray) ||
            contentArray.ValueKind != JsonValueKind.Array ||
            contentArray.GetArrayLength() == 0)
        {
            return false;
        }

        var sb = new StringBuilder();
        var foundTextBlock = false;
        foreach (var block in contentArray.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (block.TryGetProperty("type", out var typeElement) &&
                typeElement.ValueKind == JsonValueKind.String &&
                string.Equals(typeElement.GetString(), "text", StringComparison.OrdinalIgnoreCase) &&
                block.TryGetProperty("text", out var textElement) &&
                textElement.ValueKind == JsonValueKind.String)
            {
                var text = textElement.GetString();
                if (text is not null)
                {
                    sb.Append(text);
                    foundTextBlock = true;
                }
            }
        }

        if (!foundTextBlock)
        {
            return false;
        }

        content = sb.ToString();
        return true;
    }

    private sealed record OpenAiChatCompletionIntTempRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("temperature")] int Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record OpenAiChatCompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record OpenAiReasoningChatCompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("max_completion_tokens")] int MaxCompletionTokens,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record AnthropicMessagesIntTempRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("temperature")] int Temperature,
        [property: JsonPropertyName("system")] string System,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record AnthropicMessagesRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("system")] string System,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);
}
