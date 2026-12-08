using System.IO;

namespace Addor.Configuration;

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

        return config with
        {
            OrganizationUrl = normalizedOrgUrl,
            AzureTenant = normalizedTenant,
            Projects = normalizedProjects.ToArray(),
            CustomSoundPath = normalizedSoundPath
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

        return errors.Count == 0
            ? ConfigValidationResult.Valid
            : new ConfigValidationResult(errors);
    }
}
