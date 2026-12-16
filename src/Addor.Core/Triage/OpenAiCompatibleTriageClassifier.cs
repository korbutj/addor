using System.Diagnostics;
using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Triage;

/// <summary>
/// Notification triage classifier that queries Local OpenAI-compatible, OpenAI, Anthropic, or local CLI providers.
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
    /// System prompt instructing the model to classify notifications, assign priority, and extract connected people and team tags as JSON.
    /// </summary>
    public const string TaggingSystemPrompt =
        """
        You classify incoming Azure DevOps notifications as either AI or H00man, assign a priority level (P0-P3), and extract connected people and team tags.

        Categories:
        - AI: minor or mechanical work redirectable to Claude (such as minor AI PR review comments, small formatting/style/typo/nitpick suggestions, or straightforward mechanical fixes).
        - H00man: items requiring human verification, judgment, or decision-making (such as user story tags, major PR review comments, architecture/design discussions, business requirements, or approvals).

        Priorities:
        - P0-P1: critical/major issues, architectural/design changes, security/data-loss risks, blocking feedback.
        - P2-P3: minor code fixes, small refactors, style/nitpicks, typos, straightforward mechanical PR comments.

        Tags:
        - Include full names or usernames of people connected to the notification (author/reviewer and anyone mentioned or discussed, e.g. "John Nowak", "Seth", "Eric").
        - Include team names if the notification is team-wide or mentions a team (e.g. "Team XYZ").
        - Do not include "Unknown", generic words, or duplicate names.

        Output rules:
        - Respond with ONLY a single-line JSON object and nothing else:
          {"category":"AI"|"H00man","priority":"P0"|"P1"|"P2"|"P3","tags":["Name 1","Team XYZ"]}
        - Whenever you are unsure about category, you MUST always pick H00man.
        """;

    private readonly HttpClient _httpClient;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<OpenAiCompatibleTriageClassifier> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenAiCompatibleTriageClassifier"/> class.
    /// </summary>
    /// <param name="httpClient">Dedicated <see cref="HttpClient"/> for HTTP triage endpoint requests.</param>
    /// <param name="logger">Optional logger instance.</param>
    /// <param name="processRunner">Optional process runner for local CLI triage providers.</param>
    public OpenAiCompatibleTriageClassifier(
        HttpClient httpClient,
        ILogger<OpenAiCompatibleTriageClassifier>? logger = null,
        IProcessRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _processRunner = processRunner ?? new HiddenProcessRunner();
        _logger = logger ?? NullLogger<OpenAiCompatibleTriageClassifier>.Instance;
    }

    /// <summary>
    /// Builds a validated <c>/chat/completions</c> URI from an <c>http</c> or <c>https</c> endpoint URL.
    /// </summary>
    public static Uri? BuildChatCompletionsUri(string? endpointUrl) =>
        AiChatCompletionTransport.BuildChatCompletionsUri(endpointUrl);

    /// <summary>
    /// Builds a validated Anthropic <c>/messages</c> URI from an <c>http</c> or <c>https</c> endpoint URL.
    /// </summary>
    public static Uri? BuildAnthropicMessagesUri(string? endpointUrl) =>
        AiChatCompletionTransport.BuildAnthropicMessagesUri(endpointUrl);

    /// <summary>
    /// Builds a validated provider-specific request URI from an <c>http</c> or <c>https</c> endpoint URL.
    /// </summary>
    public static Uri? BuildRequestUri(TriageProvider provider, string? endpointUrl) =>
        AiChatCompletionTransport.BuildRequestUri(provider, endpointUrl);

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

        if (settings.Timeout <= TimeSpan.Zero)
        {
            _logger.LogWarning(
                "Triage timeout {Timeout} is not positive; falling back to {FallbackCategory}.",
                settings.Timeout,
                settings.FallbackCategory);
            return settings.FallbackCategory;
        }

        var userPrompt = BuildUserPrompt(notification);
        var result = await ExecuteCompletionAsync(
            settings,
            SystemPrompt,
            userPrompt,
            ClassifyMaxTokens,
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
            return new NotificationTriageResult(
                NotificationTriageCategory.H00man,
                deterministicTags,
                NotificationPriority.Unknown);
        }

        if (settings.Timeout <= TimeSpan.Zero)
        {
            return new NotificationTriageResult(
                settings.FallbackCategory,
                deterministicTags,
                NotificationPriority.Unknown);
        }

        var userPrompt = BuildUserPrompt(notification);
        var result = await ExecuteCompletionAsync(
            settings,
            TaggingSystemPrompt,
            userPrompt,
            ClassifyAndTagMaxTokens,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _logger.LogWarning(
                "Triage classification and tagging failed for notification {NotificationId} ({Error}); falling back to {FallbackCategory}.",
                notification.Id,
                result.ErrorMessage,
                settings.FallbackCategory);
            return new NotificationTriageResult(
                settings.FallbackCategory,
                deterministicTags,
                NotificationPriority.Unknown);
        }

        var parsed = TriageResponseParser.ParseTriageAndTags(result.Content, settings.FallbackCategory);
        var mergedTags = NotificationTagExtractor.MergeTags(deterministicTags, parsed.Tags);
        return new NotificationTriageResult(parsed.Category, mergedTags, parsed.Priority);
    }

    /// <inheritdoc />
    public async Task<TriageConnectionTestResult> TestConnectionAsync(
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        if (settings.Timeout <= TimeSpan.Zero)
        {
            return new TriageConnectionTestResult(false, "Timeout must be greater than zero.");
        }

        if (settings.Provider.IsHttpProvider())
        {
            if (BuildRequestUri(settings.Provider, settings.EndpointUrl) is null)
            {
                return new TriageConnectionTestResult(false, "Endpoint URL must be a valid http or https URL.");
            }

            if (string.IsNullOrWhiteSpace(settings.ModelName))
            {
                return new TriageConnectionTestResult(false, "Model name is required.");
            }
        }
        else if (settings.Provider.IsCliProvider())
        {
            var effectiveCommand = string.IsNullOrWhiteSpace(settings.CliCommand)
                ? AppConfig.GetDefaultTriageCliCommand(settings.Provider)
                : settings.CliCommand.Trim();
            if (string.IsNullOrWhiteSpace(effectiveCommand))
            {
                return new TriageConnectionTestResult(false, "CLI command is required.");
            }
        }

        var stopwatch = Stopwatch.StartNew();
        var result = await ExecuteCompletionAsync(
            settings,
            SystemPrompt,
            "Connection test: reply with H00man.",
            TestConnectionMaxTokens,
            cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        var elapsed = stopwatch.Elapsed;
        if (!result.Succeeded)
        {
            return new TriageConnectionTestResult(false, result.ErrorMessage ?? "Connection test failed.", elapsed);
        }

        var latencyMs = Math.Max(0, (long)Math.Round(elapsed.TotalMilliseconds));
        var targetLabel = settings.Provider.IsCliProvider()
            ? (string.IsNullOrWhiteSpace(settings.CliCommand)
                ? AppConfig.GetDefaultTriageCliCommand(settings.Provider)
                : settings.CliCommand.Trim())
            : settings.ModelName.Trim();

        return new TriageConnectionTestResult(
            true,
            $"Connected to '{targetLabel}' ({latencyMs} ms).",
            elapsed);
    }

    private Task<AiCompletionCallResult> ExecuteCompletionAsync(
        TriageEndpointSettings settings,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        CancellationToken cancellationToken)
    {
        if (settings.Provider.IsCliProvider())
        {
            return CliTriageProcessTransport.RunAsync(
                _processRunner,
                settings.Provider,
                settings.CliCommand,
                settings.CliArguments,
                settings.CliOutputMode,
                settings.CliOutputDirectory,
                settings.ModelName,
                systemPrompt,
                userPrompt,
                settings.Timeout,
                cancellationToken,
                settings.CliWorkingDirectory);
        }

        var requestUri = BuildRequestUri(settings.Provider, settings.EndpointUrl);
        if (requestUri is null)
        {
            return Task.FromResult(AiCompletionCallResult.Failure("Endpoint URL must be a valid http or https URL."));
        }

        if (string.IsNullOrWhiteSpace(settings.ModelName))
        {
            return Task.FromResult(AiCompletionCallResult.Failure("Model name is required."));
        }

        return AiChatCompletionTransport.SendAsync(
            _httpClient,
            settings.Provider,
            requestUri,
            settings.ApiKey,
            settings.ModelName.Trim(),
            systemPrompt,
            userPrompt,
            temperature: 0,
            maxTokens: maxTokens,
            settings.Timeout,
            cancellationToken);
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
}
