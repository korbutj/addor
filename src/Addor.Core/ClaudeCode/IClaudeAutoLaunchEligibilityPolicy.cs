using System.Collections.Frozen;
using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Determines whether a triaged notification is eligible for automatic Claude Code session launching.
/// </summary>
public interface IClaudeAutoLaunchEligibilityPolicy
{
    bool IsEligible(MentionNotification notification);
}

/// <summary>
/// Default policy enabling automatic Claude Code launch for P2-P3 pull request comment notifications,
/// configurable with custom source kinds and priority levels.
/// </summary>
public sealed class ClaudeAutoLaunchEligibilityPolicy : IClaudeAutoLaunchEligibilityPolicy
{
    public static readonly IReadOnlySet<NotificationSourceKind> DefaultEligibleSourceKinds =
        FrozenSet.ToFrozenSet(
        [
            NotificationSourceKind.PullRequest,
            NotificationSourceKind.OwnedPullRequestComment
        ]);

    public static readonly IReadOnlySet<NotificationPriority> DefaultEligiblePriorities =
        FrozenSet.ToFrozenSet(
        [
            NotificationPriority.P2,
            NotificationPriority.P3
        ]);

    public ClaudeAutoLaunchEligibilityPolicy(
        IEnumerable<NotificationSourceKind>? eligibleSourceKinds = null,
        IEnumerable<NotificationPriority>? eligiblePriorities = null)
    {
        EligibleSourceKinds = eligibleSourceKinds is null
            ? DefaultEligibleSourceKinds
            : FrozenSet.ToFrozenSet(eligibleSourceKinds);

        EligiblePriorities = eligiblePriorities is null
            ? DefaultEligiblePriorities
            : FrozenSet.ToFrozenSet(eligiblePriorities);
    }

    public IReadOnlySet<NotificationSourceKind> EligibleSourceKinds { get; }

    public IReadOnlySet<NotificationPriority> EligiblePriorities { get; }

    public bool IsEligible(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        return EligibleSourceKinds.Contains(notification.SourceKind)
            && EligiblePriorities.Contains(notification.Priority);
    }
}
