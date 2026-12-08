using Addor.Core.Notifications;

namespace Addor.Core.Triage;

/// <summary>
/// Configuration settings for querying an OpenAI-compatible notification triage endpoint.
/// </summary>
public sealed record TriageEndpointSettings(
    string EndpointUrl,
    string ModelName,
    TimeSpan Timeout,
    NotificationTriageCategory FallbackCategory = NotificationTriageCategory.H00man)
{
    public TriageEndpointSettings()
        : this(string.Empty, string.Empty, TimeSpan.FromSeconds(15))
    {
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
/// Combined AI triage classification and extracted participant/team tags for a notification.
/// </summary>
public sealed record NotificationTriageResult(
    NotificationTriageCategory Category,
    IReadOnlyList<string> Tags);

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
