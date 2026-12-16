using Addor.Core.Configuration;
using Addor.Core.Notifications;

namespace Addor.Core.Triage;

/// <summary>
/// Configuration settings for querying an AI notification triage endpoint.
/// </summary>
public sealed record TriageEndpointSettings(
    string EndpointUrl,
    string ModelName,
    TimeSpan Timeout,
    NotificationTriageCategory FallbackCategory = NotificationTriageCategory.H00man,
    TriageProvider Provider = TriageProvider.Local,
    string? ApiKey = null,
    string? CliCommand = null,
    string? CliArguments = null,
    TriageCliOutputMode CliOutputMode = TriageCliOutputMode.Stdout,
    string? CliOutputDirectory = null,
    string? CliWorkingDirectory = null)
{
    public TriageEndpointSettings()
        : this(string.Empty, string.Empty, TimeSpan.FromSeconds(15))
    {
    }

    public static TriageEndpointSettings FromConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var clampedTimeoutSeconds = Math.Clamp(
            config.TriageTimeoutSeconds,
            AppConfig.MinTriageTimeoutSeconds,
            AppConfig.MaxTriageTimeoutSeconds);

        return new TriageEndpointSettings(
            config.TriageEndpointUrl,
            config.TriageModelName,
            TimeSpan.FromSeconds(clampedTimeoutSeconds),
            config.TriageFallbackCategory,
            config.TriageProvider,
            config.TriageApiKey,
            config.TriageCliCommand,
            config.TriageCliArguments,
            config.TriageCliOutputMode,
            config.TriageCliOutputDirectory,
            config.TriageCliWorkingDirectory);
    }
}

/// <summary>
/// Result of testing connectivity to a configured OpenAI-compatible triage endpoint.
/// </summary>
public sealed record TriageConnectionTestResult(
    bool Succeeded,
    string Message,
    TimeSpan? Latency = null);

/// <summary>
/// Combined AI triage classification, priority, and extracted participant/team tags for a notification.
/// </summary>
public sealed record NotificationTriageResult(
    NotificationTriageCategory Category,
    IReadOnlyList<string> Tags,
    NotificationPriority Priority = NotificationPriority.Unknown);

/// <summary>
/// Classifies incoming Azure DevOps notifications as AI-handleable or human-required.
/// </summary>
public interface INotificationTriageClassifier
{
    /// <summary>
    /// Classifies the specified <paramref name="notification"/> using the configured triage endpoint.
    /// </summary>
    Task<NotificationTriageCategory> ClassifyAsync(
        MentionNotification notification,
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Classifies the specified <paramref name="notification"/> and extracts connected person/team tags.
    /// </summary>
    async Task<NotificationTriageResult> ClassifyAndTagAsync(
        MentionNotification notification,
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default)
    {
        var category = await ClassifyAsync(notification, settings, cancellationToken).ConfigureAwait(false);
        var tags = NotificationTagExtractor.Extract(notification);
        return new NotificationTriageResult(category, tags);
    }

    /// <summary>
    /// Verifies connectivity and model responsiveness for the configured triage endpoint.
    /// </summary>
    Task<TriageConnectionTestResult> TestConnectionAsync(
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default);
}
