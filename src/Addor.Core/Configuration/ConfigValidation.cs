using System.IO;
using Addor.Core.Notifications;

namespace Addor.Core.Configuration;

/// <summary>
/// Represents a validation failure for a specific configuration field.
/// </summary>
public sealed record ConfigValidationError(string Field, string Message);

/// <summary>
/// Result of validating an <see cref="AppConfig"/> instance.
/// </summary>
public sealed class ConfigValidationResult
{
    public static ConfigValidationResult Valid { get; } = new([]);

    public IReadOnlyList<ConfigValidationError> Errors { get; }

    public bool IsValid => Errors.Count == 0;

    public ConfigValidationResult(IEnumerable<ConfigValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = errors.ToArray();
    }
}

/// <summary>
/// Exception thrown when saving an invalid <see cref="AppConfig"/>.
/// </summary>
public sealed class ConfigValidationException : Exception
{
    public IReadOnlyList<ConfigValidationError> Errors { get; }

    public ConfigValidationException(IReadOnlyList<ConfigValidationError> errors)
        : base(FormatMessage(errors))
    {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = errors;
    }

    private static string FormatMessage(IReadOnlyList<ConfigValidationError> errors)
    {
        if (errors is null || errors.Count == 0)
        {
            return "Configuration validation failed.";
        }

        return "Configuration validation failed: " +
               string.Join("; ", errors.Select(e => $"{e.Field}: {e.Message}"));
    }
}

/// <summary>
/// Normalizes and validates <see cref="AppConfig"/> instances.
/// </summary>
public static class AppConfigValidator
{
    public static AppConfig Normalize(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var normalizedOrgUrl = (config.OrganizationUrl ?? string.Empty).Trim().TrimEnd('/');

        var seenProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedProjects = new List<string>();
        if (config.Projects is not null)
        {
            foreach (var project in config.Projects)
            {
                if (string.IsNullOrWhiteSpace(project))
                {
                    continue;
                }

                var trimmed = project.Trim();
                if (seenProjects.Add(trimmed))
                {
                    normalizedProjects.Add(trimmed);
                }
            }
        }

        var normalizedSoundPath = string.IsNullOrWhiteSpace(config.CustomSoundPath)
            ? null
            : config.CustomSoundPath.Trim();

        var normalizedTenant = string.IsNullOrWhiteSpace(config.AzureTenant)
            ? null
            : config.AzureTenant.Trim();

        var normalizedTriageEndpointUrl = (config.TriageEndpointUrl ?? string.Empty).Trim().TrimEnd('/');
        var normalizedTriageModelName = (config.TriageModelName ?? string.Empty).Trim();
        var normalizedTriageApiKey = string.IsNullOrWhiteSpace(config.TriageApiKey)
            ? null
            : config.TriageApiKey.Trim();
        var normalizedTriageCliCommand = (config.TriageCliCommand ?? string.Empty).Trim();
        var normalizedTriageCliArguments = (config.TriageCliArguments ?? string.Empty).Trim();
        var normalizedTriageCliOutputDirectory = string.IsNullOrWhiteSpace(config.TriageCliOutputDirectory)
            ? null
            : NormalizeLocalPath(config.TriageCliOutputDirectory);
        var normalizedTriageCliWorkingDirectory = string.IsNullOrWhiteSpace(config.TriageCliWorkingDirectory)
            ? null
            : NormalizeLocalPath(config.TriageCliWorkingDirectory);

        var normalizedMappings = new List<RepositoryMapping>();
        if (config.RepositoryMappings is not null)
        {
            foreach (var mapping in config.RepositoryMappings)
            {
                if (mapping is null)
                {
                    continue;
                }

                normalizedMappings.Add(new RepositoryMapping
                {
                    Name = (mapping.Name ?? string.Empty).Trim(),
                    LocalPath = NormalizeLocalPath(mapping.LocalPath),
                    Description = (mapping.Description ?? string.Empty).Trim()
                });
            }
        }

        var normalizedClaudeCliCommand = string.IsNullOrWhiteSpace(config.ClaudeCliCommand)
            ? AppConfig.DefaultClaudeCliCommand
            : config.ClaudeCliCommand.Trim();

        var normalizedCodexCliCommand = string.IsNullOrWhiteSpace(config.CodexCliCommand)
            ? AppConfig.DefaultCodexCliCommand
            : config.CodexCliCommand.Trim();

        var normalizedAutoRetarget = NormalizeAutoRetarget(config.AutoRetarget);

        return config with
        {
            OrganizationUrl = normalizedOrgUrl,
            AzureTenant = normalizedTenant,
            Projects = normalizedProjects.ToArray(),
            CustomSoundPath = normalizedSoundPath,
            TriageEndpointUrl = normalizedTriageEndpointUrl,
            TriageModelName = normalizedTriageModelName,
            TriageApiKey = normalizedTriageApiKey,
            TriageCliCommand = normalizedTriageCliCommand,
            TriageCliArguments = normalizedTriageCliArguments,
            TriageCliOutputDirectory = normalizedTriageCliOutputDirectory,
            TriageCliWorkingDirectory = normalizedTriageCliWorkingDirectory,
            RepositoryMappings = normalizedMappings.ToArray(),
            ClaudeCliCommand = normalizedClaudeCliCommand,
            CodexCliCommand = normalizedCodexCliCommand,
            AutoRetarget = normalizedAutoRetarget
        };
    }

    public static ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false)
    {
        ArgumentNullException.ThrowIfNull(config);

        var normalized = Normalize(config);
        var errors = new List<ConfigValidationError>();

        if (string.IsNullOrWhiteSpace(normalized.OrganizationUrl))
        {
            if (!allowEmptyOrganizationUrl)
            {
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.OrganizationUrl),
                    "Organization URL is required."));
            }
        }
        else if (!Uri.TryCreate(normalized.OrganizationUrl, UriKind.Absolute, out var uri) ||
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrWhiteSpace(uri.Host))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.OrganizationUrl),
                "Organization URL must be a valid HTTPS URL."));
        }

        if (normalized.PollIntervalSeconds < AppConfig.MinPollIntervalSeconds ||
            normalized.PollIntervalSeconds > AppConfig.MaxPollIntervalSeconds)
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.PollIntervalSeconds),
                $"Poll interval must be between {AppConfig.MinPollIntervalSeconds} and {AppConfig.MaxPollIntervalSeconds} seconds."));
        }

        if (!Enum.IsDefined(normalized.NotificationMode))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.NotificationMode),
                $"Invalid notification mode '{normalized.NotificationMode}'."));
        }

        if (!Enum.IsDefined(normalized.ThemeMode))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.ThemeMode),
                $"Invalid theme mode '{normalized.ThemeMode}'."));
        }

        if (normalized.CustomSoundPath is not null)
        {
            var invalidChars = Path.GetInvalidPathChars();
            if (normalized.CustomSoundPath.IndexOfAny(invalidChars) >= 0)
            {
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.CustomSoundPath),
                    "Custom sound path contains invalid path characters."));
            }
        }

        if (!Enum.IsDefined(normalized.TriageProvider))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.TriageProvider),
                $"Invalid triage provider '{normalized.TriageProvider}'."));
        }

        if (!Enum.IsDefined(normalized.TriageCliOutputMode))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.TriageCliOutputMode),
                $"Invalid CLI output mode '{normalized.TriageCliOutputMode}'."));
        }

        if (normalized.TriageTimeoutSeconds < AppConfig.MinTriageTimeoutSeconds ||
            normalized.TriageTimeoutSeconds > AppConfig.MaxTriageTimeoutSeconds)
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.TriageTimeoutSeconds),
                $"Triage timeout must be between {AppConfig.MinTriageTimeoutSeconds} and {AppConfig.MaxTriageTimeoutSeconds} seconds."));
        }

        if (!Enum.IsDefined(normalized.TriageFallbackCategory))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.TriageFallbackCategory),
                $"Invalid triage fallback category '{normalized.TriageFallbackCategory}'."));
        }

        if (normalized.TriageProvider.IsHttpProvider())
        {
            if (string.IsNullOrWhiteSpace(normalized.TriageEndpointUrl))
            {
                if (normalized.TriageEnabled)
                {
                    errors.Add(new ConfigValidationError(
                        nameof(AppConfig.TriageEndpointUrl),
                        "Triage endpoint URL is required when AI triage is enabled."));
                }
            }
            else if (!Uri.TryCreate(normalized.TriageEndpointUrl, UriKind.Absolute, out var triageUri) ||
                     (!string.Equals(triageUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(triageUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
                     string.IsNullOrWhiteSpace(triageUri.Host))
            {
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.TriageEndpointUrl),
                    "Triage endpoint URL must be a valid HTTP or HTTPS URL."));
            }

            if (normalized.TriageEnabled && string.IsNullOrWhiteSpace(normalized.TriageModelName))
            {
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.TriageModelName),
                    "Triage model name is required when AI triage is enabled."));
            }

            if (normalized.TriageEnabled &&
                normalized.TriageProvider is TriageProvider.OpenAi or TriageProvider.Anthropic &&
                string.IsNullOrWhiteSpace(normalized.TriageApiKey))
            {
                var providerLabel = normalized.TriageProvider == TriageProvider.Anthropic ? "Anthropic" : "OpenAI";
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.TriageApiKey),
                    $"{providerLabel} API key is required when {providerLabel} AI triage is enabled."));
            }
        }
        else if (normalized.TriageProvider.IsCliProvider())
        {
            if (string.IsNullOrWhiteSpace(normalized.TriageCliCommand))
            {
                if (normalized.TriageEnabled)
                {
                    errors.Add(new ConfigValidationError(
                        nameof(AppConfig.TriageCliCommand),
                        "CLI command is required when CLI AI triage is enabled."));
                }
            }
            else if (normalized.TriageCliCommand.Any(char.IsControl) ||
                     normalized.TriageCliCommand.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.TriageCliCommand),
                    "CLI command cannot contain invalid or control characters."));
            }

            if (normalized.TriageEnabled &&
                normalized.TriageCliArguments.Contains("{model}", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(normalized.TriageModelName))
            {
                errors.Add(new ConfigValidationError(
                    nameof(AppConfig.TriageModelName),
                    "Model name is required when CLI arguments reference {model}."));
            }

            if (normalized.TriageCliOutputDirectory is not null)
            {
                if (normalized.TriageCliOutputDirectory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                {
                    errors.Add(new ConfigValidationError(
                        nameof(AppConfig.TriageCliOutputDirectory),
                        "Markdown output folder contains invalid path characters."));
                }
                else if (!Path.IsPathFullyQualified(normalized.TriageCliOutputDirectory))
                {
                    errors.Add(new ConfigValidationError(
                        nameof(AppConfig.TriageCliOutputDirectory),
                        "Markdown output folder must be a fully qualified path."));
                }
            }

            if (normalized.TriageCliWorkingDirectory is not null)
            {
                if (normalized.TriageCliWorkingDirectory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                {
                    errors.Add(new ConfigValidationError(
                        nameof(AppConfig.TriageCliWorkingDirectory),
                        "Starting directory contains invalid path characters."));
                }
                else if (!Path.IsPathFullyQualified(normalized.TriageCliWorkingDirectory))
                {
                    errors.Add(new ConfigValidationError(
                        nameof(AppConfig.TriageCliWorkingDirectory),
                        "Starting directory must be a fully qualified path."));
                }
            }
        }

        if (!Enum.IsDefined(normalized.ClaudeTerminalPreference))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.ClaudeTerminalPreference),
                $"Invalid Claude terminal preference '{normalized.ClaudeTerminalPreference}'."));
        }

        if (!Enum.IsDefined(normalized.DefaultRetargetAgent))
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.DefaultRetargetAgent),
                $"Invalid default re-target agent '{normalized.DefaultRetargetAgent}'."));
        }

        if (string.IsNullOrWhiteSpace(normalized.ClaudeCliCommand) ||
            normalized.ClaudeCliCommand.Any(char.IsControl) ||
            normalized.ClaudeCliCommand.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.ClaudeCliCommand),
                "Claude CLI command must be non-empty and cannot contain invalid or control characters."));
        }

        if (string.IsNullOrWhiteSpace(normalized.CodexCliCommand) ||
            normalized.CodexCliCommand.Any(char.IsControl) ||
            normalized.CodexCliCommand.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            errors.Add(new ConfigValidationError(
                nameof(AppConfig.CodexCliCommand),
                "Codex CLI command must be non-empty and cannot contain invalid or control characters."));
        }

        ValidateAutoRetarget(normalized.AutoRetarget, errors);

        var invalidPathChars = Path.GetInvalidPathChars();
        var seenRepoNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < normalized.RepositoryMappings.Count; i++)
        {
            var mapping = normalized.RepositoryMappings[i];
            var nameField = $"{nameof(AppConfig.RepositoryMappings)}[{i}].{nameof(RepositoryMapping.Name)}";
            var pathField = $"{nameof(AppConfig.RepositoryMappings)}[{i}].{nameof(RepositoryMapping.LocalPath)}";

            if (string.IsNullOrWhiteSpace(mapping.Name))
            {
                errors.Add(new ConfigValidationError(nameField, "Repository name is required."));
            }
            else if (!seenRepoNames.Add(mapping.Name))
            {
                errors.Add(new ConfigValidationError(nameField, $"Duplicate repository name '{mapping.Name}'."));
            }

            if (string.IsNullOrWhiteSpace(mapping.LocalPath))
            {
                errors.Add(new ConfigValidationError(pathField, "Repository local path is required."));
            }
            else if (mapping.LocalPath.IndexOfAny(invalidPathChars) >= 0)
            {
                errors.Add(new ConfigValidationError(pathField, "Repository local path contains invalid path characters."));
            }
            else if (!Path.IsPathFullyQualified(mapping.LocalPath))
            {
                errors.Add(new ConfigValidationError(pathField, "Repository local path must be a fully qualified path."));
            }
        }

        return errors.Count == 0
            ? ConfigValidationResult.Valid
            : new ConfigValidationResult(errors);
    }

    private static AutoRetargetSettings NormalizeAutoRetarget(AutoRetargetSettings? settings)
    {
        if (settings is null)
        {
            return new AutoRetargetSettings();
        }

        var normalizedPriorities = new List<NotificationPriority>();
        if (settings.EligiblePriorities is not null)
        {
            var seen = new HashSet<NotificationPriority>();
            foreach (var candidate in AutoRetargetSettings.OrderedSupportedPriorities)
            {
                if (settings.EligiblePriorities.Contains(candidate) && seen.Add(candidate))
                {
                    normalizedPriorities.Add(candidate);
                }
            }

            foreach (var item in settings.EligiblePriorities)
            {
                if (item != NotificationPriority.Unknown && seen.Add(item))
                {
                    normalizedPriorities.Add(item);
                }
            }
        }

        return settings with
        {
            EligiblePriorities = normalizedPriorities.ToArray(),
            DefaultModel = (settings.DefaultModel ?? string.Empty).Trim()
        };
    }

    private static void ValidateAutoRetarget(AutoRetargetSettings settings, List<ConfigValidationError> errors)
    {
        const string prefix = nameof(AppConfig.AutoRetarget);

        if (!Enum.IsDefined(settings.ModelSelectionMode))
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.ModelSelectionMode)}",
                $"Invalid auto-retarget model selection mode '{settings.ModelSelectionMode}'."));
        }

        if (!Enum.IsDefined(settings.PermissionMode))
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.PermissionMode)}",
                $"Invalid auto-retarget permission mode '{settings.PermissionMode}'."));
        }

        if (settings.DefaultModel.Any(char.IsControl))
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.DefaultModel)}",
                "Default model name cannot contain control characters."));
        }

        if (settings.EligiblePriorities.Any(p => !Enum.IsDefined(p) || p == NotificationPriority.Unknown))
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.EligiblePriorities)}",
                "Eligible issue levels must contain only P0, P1, P2, or P3."));
        }

        if (settings.Enabled && settings.EligiblePriorities.Count == 0)
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.EligiblePriorities)}",
                "Select at least one issue level (P0-P3) when automatic re-targeting is enabled."));
        }

        if (settings.Enabled && !settings.IncludeOwnedPrComments && !settings.IncludePrMentions)
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.IncludeOwnedPrComments)}",
                "Select at least one PR comment source when automatic re-targeting is enabled."));
        }

        if (settings.AutoPush && !settings.AutoCommit)
        {
            errors.Add(new ConfigValidationError(
                $"{prefix}.{nameof(AutoRetargetSettings.AutoPush)}",
                "Automatic pushing requires automatic committing to be enabled."));
        }
    }

    private static string NormalizeLocalPath(string? path)
    {
        var trimmed = (path ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return trimmed;
        }

        var rootLength = Path.GetPathRoot(trimmed)?.Length ?? 0;
        while (trimmed.Length > rootLength &&
               (trimmed.EndsWith('\\') || trimmed.EndsWith('/')))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed;
    }
}
