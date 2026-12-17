using System.Net.Http;
using System.Text;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Queries the configured AI triage endpoint (Local, OpenAI, or Anthropic) to suggest a repository and starter prompt.
/// </summary>
public sealed class OpenAiCompatibleClaudeRetargetSuggestionService : IClaudeRetargetSuggestionService
{
    private const int SuggestMaxTokens = 512;
    private const int BatchSuggestMaxTokens = 1024;
    internal const int MaxBatchTotalChars = 12000;
    private const double SuggestTemperature = 0.2;

    public const string SystemPrompt =
        """
        You help route Azure DevOps notifications to a local coding agent CLI session (Claude Code or Codex).
        Given a notification and a list of configured repositories (name and description), select the single best matching repository, draft a concise, actionable starter prompt, and recommend a preferred model level.

        Rules:
        - Pick "repository" ONLY from the provided repository names (exact name), or null if none matches or the list is empty.
        - Draft "prompt" as a clear, self-contained instruction for the coding agent referencing the notification's task/PR/work item details and link.
        - Pick "modelLevel" as one of:
          - "low": simple, mechanical, or quick tasks (e.g., typo fix, minor doc/comment tweak, straightforward config change).
          - "mid": standard bug fixes, PR feedback, or moderate single-feature changes.
          - "high": complex, architectural, security-sensitive, or multi-component investigations/changes.
        - Include a brief 1-sentence "reasoning" explaining the repository match (or why none matched) and model level choice.
        - When "Current Draft" and "User Extra Instructions" are provided, honor the user's extra instructions — including overriding "repository", adjusting "modelLevel", or refining/rewriting the current starter "prompt" when requested.
        - Respond with ONLY a valid JSON object and nothing else:
          {"repository":"<name or null>","prompt":"<starter prompt>","modelLevel":"low|mid|high","reasoning":"<brief reason>"}
        """;

    public const string BatchSystemPrompt =
        """
        You help route a batch of Azure DevOps notifications/comments to a single local coding agent CLI session (Claude Code or Codex).
        Given the shared item context, a numbered list of selected comments/notifications, and a list of configured repositories (name and description), select the single best matching repository, consolidate all numbered comments into a single actionable starter prompt, and recommend one unified model level.

        Rules:
        - Pick "repository" ONLY from the provided repository names (exact name), or null if none matches or the list is empty.
        - Draft "prompt" as a clear, well-structured, self-contained instruction (e.g., a consolidated checklist) covering every numbered comment, referencing the task/PR/work item details and relevant links.
        - Pick one unified "modelLevel" reflecting the overall complexity of addressing the batch as one of:
          - "low": simple, mechanical, or quick tasks (e.g., typo fixes, minor doc/comment tweaks, straightforward config changes).
          - "mid": standard bug fixes, PR feedback, or moderate single-feature changes.
          - "high": complex, architectural, security-sensitive, or multi-component investigations/changes.
        - Include a brief 1-sentence "reasoning" explaining the repository match (or why none matched) and unified model level choice.
        - When "Current Draft" and "User Extra Instructions" are provided, honor the user's extra instructions — including overriding "repository", adjusting "modelLevel", or refining/rewriting the current starter "prompt" when requested.
        - Respond with ONLY a valid JSON object and nothing else:
          {"repository":"<name or null>","prompt":"<consolidated starter prompt>","modelLevel":"low|mid|high","reasoning":"<brief reason>"}
        """;

    private readonly HttpClient _httpClient;
    private readonly IConfigService _configService;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<OpenAiCompatibleClaudeRetargetSuggestionService> _logger;

    public OpenAiCompatibleClaudeRetargetSuggestionService(
        HttpClient httpClient,
        IConfigService configService,
        ILogger<OpenAiCompatibleClaudeRetargetSuggestionService>? logger = null,
        IProcessRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(configService);

        _httpClient = httpClient;
        _configService = configService;
        _processRunner = processRunner ?? new HiddenProcessRunner();
        _logger = logger ?? NullLogger<OpenAiCompatibleClaudeRetargetSuggestionService>.Instance;
    }

    public Task<ClaudeRetargetSuggestion> SuggestAsync(
        MentionNotification notification,
        CancellationToken cancellationToken = default) =>
        SuggestAsync(notification, regenerationContext: null, cancellationToken);

    public Task<ClaudeRetargetSuggestion> SuggestAsync(
        MentionNotification notification,
        ClaudeRetargetRegenerationContext? regenerationContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return SuggestAsync([notification], regenerationContext, cancellationToken);
    }

    public Task<ClaudeRetargetSuggestion> SuggestAsync(
        IReadOnlyList<MentionNotification> notifications,
        CancellationToken cancellationToken = default) =>
        SuggestAsync(notifications, regenerationContext: null, cancellationToken);

    public async Task<ClaudeRetargetSuggestion> SuggestAsync(
        IReadOnlyList<MentionNotification> notifications,
        ClaudeRetargetRegenerationContext? regenerationContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var config = _configService.Current;
        var mappings = config.RepositoryMappings ?? [];
        var providerLabel = AiChatCompletionTransport.GetProviderDisplayName(config.TriageProvider);

        if (!config.TriageEnabled)
        {
            return ClaudeRetargetFallbackBuilder.BuildFallback(
                notifications,
                mappings,
                "AI triage is disabled in Settings; using deterministic suggestion.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(
            config.TriageTimeoutSeconds,
            AppConfig.MinTriageTimeoutSeconds,
            AppConfig.MaxTriageTimeoutSeconds));

        var isBatch = notifications.Count > 1;
        var systemPrompt = isBatch ? BatchSystemPrompt : SystemPrompt;
        var maxTokens = isBatch ? BatchSuggestMaxTokens : SuggestMaxTokens;
        var userPrompt = isBatch
            ? BuildBatchUserPrompt(notifications, mappings, regenerationContext)
            : BuildUserPrompt(notifications[0], mappings, regenerationContext);
        AiCompletionCallResult result;

        if (config.TriageProvider.IsCliProvider())
        {
            result = await CliTriageProcessTransport.RunAsync(
                _processRunner,
                config.TriageProvider,
                config.TriageCliCommand,
                config.TriageCliArguments,
                config.TriageCliOutputMode,
                config.TriageCliOutputDirectory,
                config.TriageModelName,
                systemPrompt,
                userPrompt,
                timeout,
                cancellationToken,
                config.TriageCliWorkingDirectory).ConfigureAwait(false);
        }
        else
        {
            var requestUri = AiChatCompletionTransport.BuildRequestUri(config.TriageProvider, config.TriageEndpointUrl);
            if (requestUri is null)
            {
                return ClaudeRetargetFallbackBuilder.BuildFallback(
                    notifications,
                    mappings,
                    $"{providerLabel} endpoint URL is not configured or invalid; using deterministic suggestion.");
            }

            var modelName = (config.TriageModelName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(modelName))
            {
                return ClaudeRetargetFallbackBuilder.BuildFallback(
                    notifications,
                    mappings,
                    $"{providerLabel} model name is not configured; using deterministic suggestion.");
            }

            result = await AiChatCompletionTransport.SendAsync(
                _httpClient,
                config.TriageProvider,
                requestUri,
                config.TriageApiKey,
                modelName,
                systemPrompt,
                userPrompt,
                SuggestTemperature,
                maxTokens,
                timeout,
                cancellationToken).ConfigureAwait(false);
        }

        if (!result.Succeeded)
        {
            var errorMessage = $"{providerLabel} suggestion failed: {result.ErrorMessage}";
            _logger.LogWarning("Claude re-target suggestion failed for {NotificationId} (count={Count}): {Error}",
                notifications[0].Id,
                notifications.Count,
                errorMessage);
            return ClaudeRetargetFallbackBuilder.BuildFallback(notifications, mappings, errorMessage);
        }

        return ClaudeRetargetResponseParser.Parse(result.Content, notifications, mappings);
    }

    internal static string BuildUserPrompt(
        MentionNotification notification,
        IReadOnlyList<RepositoryMapping> mappings,
        ClaudeRetargetRegenerationContext? regenerationContext = null)
    {
        var body = !string.IsNullOrWhiteSpace(notification.FullMessage)
            ? notification.FullMessage.Trim()
            : notification.Snippet.Trim();

        body = TruncateToMaxBody(body);

        var sb = new StringBuilder();
        sb.AppendLine("Notification:");
        sb.AppendLine($"Title: {notification.Title}");
        sb.AppendLine($"Project: {notification.Project}");
        if (!string.IsNullOrWhiteSpace(notification.RepositoryName))
        {
            sb.AppendLine($"Repository: {notification.RepositoryName.Trim()}");
        }
        sb.AppendLine($"SourceKind: {notification.SourceKind}");
        sb.AppendLine($"SourceLabel: {notification.SourceLabel}");
        sb.AppendLine($"ItemId: {notification.ItemId}");
        sb.AppendLine($"Author: {notification.AuthorDisplayName}");
        sb.AppendLine($"DeepLinkUrl: {notification.DeepLinkUrl}");
        sb.AppendLine("Message:");
        sb.AppendLine(body);
        AppendRepositoriesAndRegenerationContext(sb, mappings, regenerationContext);

        return sb.ToString().TrimEnd();
    }

    internal static string BuildBatchUserPrompt(
        IReadOnlyList<MentionNotification> notifications,
        IReadOnlyList<RepositoryMapping> mappings,
        ClaudeRetargetRegenerationContext? regenerationContext = null)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        var primary = notifications[0];
        var project = ClaudeRetargetFallbackBuilder.FindFirstProject(notifications) ?? primary.Project;
        var repositoryName = ClaudeRetargetFallbackBuilder.FindFirstRepositoryName(notifications);

        var sb = new StringBuilder();
        sb.AppendLine($"Notification Batch ({notifications.Count} items):");
        sb.AppendLine($"Title: {primary.Title}");
        sb.AppendLine($"Project: {project}");
        if (!string.IsNullOrWhiteSpace(repositoryName))
        {
            sb.AppendLine($"Repository: {repositoryName.Trim()}");
        }
        sb.AppendLine($"SourceKind: {primary.SourceKind}");
        sb.AppendLine($"SourceLabel: {primary.SourceLabel}");
        sb.AppendLine($"ItemId: {primary.ItemId}");
        sb.AppendLine();
        sb.AppendLine("Comments:");

        var perItemBudget = Math.Max(200, MaxBatchTotalChars / notifications.Count);
        var remainingTotal = MaxBatchTotalChars;

        for (var i = 0; i < notifications.Count; i++)
        {
            var item = notifications[i];
            var rawBody = !string.IsNullOrWhiteSpace(item.FullMessage)
                ? item.FullMessage.Trim()
                : (item.Snippet ?? string.Empty).Trim();

            var allowed = Math.Min(perItemBudget, remainingTotal);
            var body = rawBody.Length > allowed ? rawBody[..allowed] : rawBody;
            remainingTotal -= body.Length;

            sb.AppendLine($"{i + 1}. Author: {item.AuthorDisplayName}");
            if (item.Priority != NotificationPriority.Unknown)
            {
                sb.AppendLine($"   Priority: {item.Priority}");
            }

            if (!string.IsNullOrWhiteSpace(item.DeepLinkUrl))
            {
                sb.AppendLine($"   DeepLinkUrl: {item.DeepLinkUrl}");
            }

            sb.AppendLine($"   Message: {body}");
        }

        AppendRepositoriesAndRegenerationContext(sb, mappings, regenerationContext);
        return sb.ToString().TrimEnd();
    }

    private static void AppendRepositoriesAndRegenerationContext(
        StringBuilder sb,
        IReadOnlyList<RepositoryMapping> mappings,
        ClaudeRetargetRegenerationContext? regenerationContext)
    {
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

        if (regenerationContext is not null && !string.IsNullOrWhiteSpace(regenerationContext.ExtraContext))
        {
            var extraContext = TruncateToMaxBody(regenerationContext.ExtraContext.Trim());
            var currentPrompt = string.IsNullOrWhiteSpace(regenerationContext.CurrentPrompt)
                ? "(empty)"
                : TruncateToMaxBody(regenerationContext.CurrentPrompt.Trim());
            var currentRepo = string.IsNullOrWhiteSpace(regenerationContext.CurrentRepositoryName)
                ? "(none)"
                : regenerationContext.CurrentRepositoryName.Trim();

            sb.AppendLine();
            sb.AppendLine("Current Draft:");
            sb.AppendLine($"Repository: {currentRepo}");
            sb.AppendLine($"ModelLevel: {FormatModelLevel(regenerationContext.CurrentModelLevel)}");
            sb.AppendLine("Prompt:");
            sb.AppendLine(currentPrompt);
            sb.AppendLine();
            sb.AppendLine("User Extra Instructions:");
            sb.AppendLine(extraContext);
        }
    }

    private static string TruncateToMaxBody(string text) =>
        text.Length > OpenAiCompatibleTriageClassifier.MaxMessageBodyChars
            ? text[..OpenAiCompatibleTriageClassifier.MaxMessageBodyChars]
            : text;

    private static string FormatModelLevel(RetargetModelLevel? level) => level switch
    {
        RetargetModelLevel.Low => "low",
        RetargetModelLevel.Mid => "mid",
        RetargetModelLevel.High => "high",
        _ => "(none)"
    };
}
