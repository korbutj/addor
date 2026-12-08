using Addor.Core.Notifications;

namespace Addor.Core.Triage;

/// <summary>
/// Summary of a bulk re-categorization run over existing notifications.
/// </summary>
public sealed record RetriageAllResult(
    int TotalCount,
    int UpdatedCount,
    int AiCount,
    int H00manCount,
    int UnknownCount);

/// <summary>
/// Re-triggers AI triage classification for existing persisted notifications.
/// </summary>
public interface INotificationTriageService : IDisposable
{
    /// <summary>
    /// Classifies a single existing notification and updates its persisted triage category.
    /// </summary>
    Task<NotificationTriageCategory?> RetriageItemAsync(
        string mentionId,
        TriageEndpointSettings? settingsOverride = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Classifies all currently existing notifications and updates their persisted triage categories.
    /// </summary>
    Task<RetriageAllResult> RetriageAllAsync(
        TriageEndpointSettings? settingsOverride = null,
        CancellationToken cancellationToken = default);
}
