using System.Collections.Concurrent;
using System.IO;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Automatically resolves prompt suggestions, model tiers, and local repository directories
/// for eligible triaged notifications and launches visible Claude Code sessions.
/// </summary>
public sealed class ClaudeAutoLaunchService : IClaudeAutoLaunchService
{
    private readonly IConfigService _configService;
    private readonly IClaudeRetargetSuggestionService _suggestionService;
    private readonly IClaudeSessionLauncher _sessionLauncher;
    private readonly IClaudeAutoLaunchEligibilityPolicy _eligibilityPolicy;
    private readonly ILogger<ClaudeAutoLaunchService> _logger;
    private readonly Func<string, bool> _directoryExists;
    private readonly ConcurrentDictionary<string, byte> _processedNotificationIds = new(StringComparer.OrdinalIgnoreCase);

    public ClaudeAutoLaunchService(
        IConfigService configService,
        IClaudeRetargetSuggestionService suggestionService,
        IClaudeSessionLauncher sessionLauncher,
        IClaudeAutoLaunchEligibilityPolicy? eligibilityPolicy = null,
        ILogger<ClaudeAutoLaunchService>? logger = null,
        Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(suggestionService);
        ArgumentNullException.ThrowIfNull(sessionLauncher);

        _configService = configService;
        _suggestionService = suggestionService;
        _sessionLauncher = sessionLauncher;
        _eligibilityPolicy = eligibilityPolicy ?? new ClaudeAutoLaunchEligibilityPolicy(configService);
        _logger = logger ?? NullLogger<ClaudeAutoLaunchService>.Instance;
        _directoryExists = directoryExists ?? Directory.Exists;
    }

    public async Task<ClaudeAutoLaunchResult> TryAutoLaunchAsync(
        MentionNotification notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        cancellationToken.ThrowIfCancellationRequested();

        var config = _configService.Current ?? AppConfig.CreateDefault();
        var autoRetarget = config.AutoRetarget ?? new AutoRetargetSettings();
        if (!autoRetarget.Enabled)
        {
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SkippedDisabled,
                Detail: "Automatic PR comment re-targeting is disabled in Settings.");
        }

        if (!_eligibilityPolicy.IsEligible(notification))
        {
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SkippedIneligible,
                Detail: $"Notification {notification.Id} ({notification.SourceKind}, {notification.Priority}) is not eligible for auto-launch.");
        }

        var normalizedId = notification.Id?.Trim();
        if (string.IsNullOrEmpty(normalizedId))
        {
            _logger.LogWarning("Skipping Claude auto-launch because notification ID is blank.");
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SkippedIneligible,
                Detail: "Notification ID is blank.");
        }

        if (!_processedNotificationIds.TryAdd(normalizedId, 0))
        {
            _logger.LogDebug(
                "Skipping duplicate Claude auto-launch for notification {NotificationId}.",
                normalizedId);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SkippedDuplicate,
                Detail: $"Notification {normalizedId} has already been processed for auto-launch.");
        }

        ClaudeRetargetSuggestion? suggestion;
        try
        {
            suggestion = await _suggestionService.SuggestAsync(notification, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _processedNotificationIds.TryRemove(normalizedId, out _);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Prompt suggestion failed during Claude auto-launch for notification {NotificationId}.",
                normalizedId);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SuggestionFailed,
                Detail: ex.Message);
        }

        if (suggestion is null)
        {
            _logger.LogWarning(
                "Prompt suggestion returned null during Claude auto-launch for notification {NotificationId}.",
                normalizedId);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SuggestionFailed,
                Detail: "Prompt suggestion returned null.");
        }

        var resolvedModel = ResolveModel(notification, suggestion, autoRetarget);

        var mappings = config.RepositoryMappings ?? [];
        var matchedMapping = ResolveRepositoryMapping(notification, suggestion, mappings);
        if (matchedMapping is null || string.IsNullOrWhiteSpace(matchedMapping.LocalPath))
        {
            _logger.LogWarning(
                "Skipping Claude auto-launch for notification {NotificationId}: no mapped local repository matched PR repository '{RepositoryName}'.",
                normalizedId,
                notification.RepositoryName);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SkippedUnmappedRepository,
                Model: resolvedModel,
                Detail: "No matching repository mapping with a local directory was found.");
        }

        var targetDirectory = matchedMapping.LocalPath.Trim();
        if (!_directoryExists(targetDirectory))
        {
            _logger.LogWarning(
                "Skipping Claude auto-launch for notification {NotificationId}: resolved local directory '{WorkingDirectory}' does not exist.",
                normalizedId,
                targetDirectory);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.SkippedMissingDirectory,
                WorkingDirectory: targetDirectory,
                Model: resolvedModel,
                Detail: $"Local directory '{targetDirectory}' does not exist.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            _processedNotificationIds.TryRemove(normalizedId, out _);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var basePrompt = !string.IsNullOrWhiteSpace(suggestion.SuggestedPrompt)
            ? suggestion.SuggestedPrompt.Trim()
            : ClaudeRetargetFallbackBuilder.BuildPrompt(notification);
        var prompt = ClaudeAutoRetargetPromptBuilder.BuildPrompt(basePrompt, notification, config, autoRetarget);
        var cliCommand = RetargetModelCatalog.GetCliCommand(RetargetAgent.Claude, config);
        var permissionMode = AutoRetargetSettings.GetClaudePermissionModeCliValue(autoRetarget.PermissionMode);
        var launchRequest = new ClaudeLaunchRequest(
            WorkingDirectory: targetDirectory,
            Prompt: prompt,
            TerminalPreference: config.ClaudeTerminalPreference,
            ClaudeCliCommand: cliCommand,
            Agent: RetargetAgent.Claude,
            Model: resolvedModel,
            PermissionMode: permissionMode);

        ClaudeLaunchResult launchResult;
        try
        {
            launchResult = _sessionLauncher.Launch(launchRequest);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to auto-launch Claude session for notification {NotificationId} in {WorkingDirectory}.",
                normalizedId,
                targetDirectory);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.LaunchFailed,
                WorkingDirectory: targetDirectory,
                Model: resolvedModel,
                Detail: ex.Message);
        }

        if (!launchResult.Succeeded)
        {
            _logger.LogWarning(
                "Claude auto-launch failed for notification {NotificationId} in {WorkingDirectory}: {Error}",
                normalizedId,
                targetDirectory,
                launchResult.ErrorMessage);
            return new ClaudeAutoLaunchResult(
                ClaudeAutoLaunchStatus.LaunchFailed,
                WorkingDirectory: targetDirectory,
                Model: resolvedModel,
                Detail: launchResult.ErrorMessage);
        }

        _logger.LogInformation(
            "Auto-launched visible Claude session ({Model}) via {Terminal} in {WorkingDirectory} for notification {NotificationId}.",
            resolvedModel,
            launchResult.LaunchedTerminal,
            targetDirectory,
            normalizedId);

        return new ClaudeAutoLaunchResult(
            ClaudeAutoLaunchStatus.Launched,
            WorkingDirectory: targetDirectory,
            Model: resolvedModel,
            LaunchedTerminal: launchResult.LaunchedTerminal);
    }

    internal static string? ResolveModel(
        MentionNotification notification,
        ClaudeRetargetSuggestion suggestion,
        AutoRetargetSettings settings)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(suggestion);
        ArgumentNullException.ThrowIfNull(settings);

        var configuredDefault = string.IsNullOrWhiteSpace(settings.DefaultModel)
            ? null
            : settings.DefaultModel.Trim();

        if (settings.ModelSelectionMode == AutoRetargetModelSelectionMode.AlwaysUseDefaultModel)
        {
            return configuredDefault;
        }

        if (suggestion.SuggestedModelLevel.HasValue)
        {
            return RetargetModelCatalog.GetModelForLevel(RetargetAgent.Claude, suggestion.SuggestedModelLevel.Value);
        }

        if (configuredDefault is not null)
        {
            return configuredDefault;
        }

        var fallbackLevel = ResolveModelLevel(notification, suggestion);
        return RetargetModelCatalog.GetModelForLevel(RetargetAgent.Claude, fallbackLevel);
    }

    internal static RetargetModelLevel ResolveModelLevel(
        MentionNotification notification,
        ClaudeRetargetSuggestion suggestion)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(suggestion);

        if (suggestion.SuggestedModelLevel.HasValue)
        {
            return suggestion.SuggestedModelLevel.Value;
        }

        return notification.Priority == NotificationPriority.P3
            ? RetargetModelLevel.Low
            : RetargetModelLevel.Mid;
    }

    internal static RepositoryMapping? ResolveRepositoryMapping(
        MentionNotification notification,
        ClaudeRetargetSuggestion suggestion,
        IReadOnlyList<RepositoryMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(suggestion);
        ArgumentNullException.ThrowIfNull(mappings);

        if (mappings.Count == 0)
        {
            return null;
        }

        var prRepoName = !string.IsNullOrWhiteSpace(notification.RepositoryName)
            ? notification.RepositoryName.Trim()
            : TryExtractRepositoryNameFromUrl(notification.DeepLinkUrl);

        if (!string.IsNullOrWhiteSpace(prRepoName))
        {
            var exactMatch = FindMappingByName(mappings, prRepoName);
            if (exactMatch is not null)
            {
                return exactMatch;
            }

            var unambiguousLeafMatch = FindUnambiguousMappingByLeafFolderName(mappings, prRepoName);
            if (unambiguousLeafMatch is not null)
            {
                return unambiguousLeafMatch;
            }
        }

        if (string.IsNullOrWhiteSpace(prRepoName) || suggestion.UsedAi)
        {
            if (!string.IsNullOrWhiteSpace(suggestion.SuggestedRepositoryName))
            {
                var bySuggestedName = FindMappingByName(mappings, suggestion.SuggestedRepositoryName.Trim());
                if (bySuggestedName is not null)
                {
                    return bySuggestedName;
                }
            }

            if (!string.IsNullOrWhiteSpace(suggestion.SuggestedLocalPath))
            {
                var suggestedPath = suggestion.SuggestedLocalPath.Trim();
                var bySuggestedPath = mappings.FirstOrDefault(m =>
                    !string.IsNullOrWhiteSpace(m.LocalPath) &&
                    string.Equals(m.LocalPath.Trim(), suggestedPath, StringComparison.OrdinalIgnoreCase));
                if (bySuggestedPath is not null)
                {
                    return bySuggestedPath;
                }
            }
        }

        return null;
    }

    internal static string? TryExtractRepositoryNameFromUrl(string? deepLinkUrl)
    {
        if (string.IsNullOrWhiteSpace(deepLinkUrl) ||
            !Uri.TryCreate(deepLinkUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.Segments;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i].Trim('/');
            if (!string.Equals(segment, "_git", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var nextSegment = segments[i + 1].Trim('/');
            if (string.IsNullOrWhiteSpace(nextSegment))
            {
                return null;
            }

            var decoded = Uri.UnescapeDataString(nextSegment).Trim();
            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }

        return null;
    }

    private static RepositoryMapping? FindMappingByName(IReadOnlyList<RepositoryMapping> mappings, string name) =>
        mappings.FirstOrDefault(m =>
            !string.IsNullOrWhiteSpace(m.Name) &&
            string.Equals(m.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));

    private static RepositoryMapping? FindUnambiguousMappingByLeafFolderName(
        IReadOnlyList<RepositoryMapping> mappings,
        string repoName)
    {
        RepositoryMapping? match = null;
        foreach (var mapping in mappings)
        {
            var leaf = GetLeafFolderName(mapping.LocalPath);
            if (leaf is null || !string.Equals(leaf, repoName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match is not null)
            {
                return null;
            }

            match = mapping;
        }

        return match;
    }

    private static string? GetLeafFolderName(string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return null;
        }

        var trimmed = localPath.Trim().TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(trimmed) || trimmed.EndsWith(':'))
        {
            return null;
        }

        var lastSlash = trimmed.LastIndexOfAny(['\\', '/']);
        var leaf = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
        if (string.IsNullOrWhiteSpace(leaf) || leaf.EndsWith(':'))
        {
            return null;
        }

        return leaf.Trim();
    }
}
