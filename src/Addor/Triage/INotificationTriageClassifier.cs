using Addor.Notifications;

namespace Addor.Triage;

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
    /// Verifies connectivity and model responsiveness for the configured triage endpoint.
    /// </summary>
    Task<TriageConnectionTestResult> TestConnectionAsync(
        TriageEndpointSettings settings,
        CancellationToken cancellationToken = default);
}
