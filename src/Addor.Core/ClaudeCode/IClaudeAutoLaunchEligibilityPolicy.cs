using System.Collections.Frozen;
using Addor.Core.Configuration;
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
/// Evaluates automatic Claude Code launch eligibility either dynamically from <see cref="IConfigService"/>
/// (<see cref="AppConfig.AutoRetarget"/>) or from explicit static source/priority sets.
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

    private readonly IConfigService? _configService;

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

    public ClaudeAutoLaunchEligibilityPolicy(IConfigService configService)
    {
        ArgumentNullException.ThrowIfNull(configService);
        _configService = configService;
        EligibleSourceKinds = DefaultEligibleSourceKinds;
        EligiblePriorities = DefaultEligiblePriorities;
    }

    public IReadOnlySet<NotificationSourceKind> EligibleSourceKinds { get; }

    public IReadOnlySet<NotificationPriority> EligiblePriorities { get; }

    public bool IsEligible(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        if (_configService is not null)
        {
            var settings = _configService.Current?.AutoRetarget ?? new AutoRetargetSettings();
            return IsEligible(notification, settings);
        }

        return EligibleSourceKinds.Contains(notification.SourceKind)
            && EligiblePriorities.Contains(notification.Priority);
    }

    public static bool IsEligible(MentionNotification notification, AutoRetargetSettings settings)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.Enabled)
        {
            return false;
        }

        var sourceAllowed = notification.SourceKind switch
        {
            NotificationSourceKind.OwnedPullRequestComment => settings.IncludeOwnedPrComments,
            NotificationSourceKind.PullRequest => settings.IncludePrMentions,
            _ => false
        };

        if (!sourceAllowed)
        {
            return false;
        }

        if (settings.RequireAiTriageCategory && notification.TriageCategory != NotificationTriageCategory.Ai)
        {
            return false;
        }

        var eligiblePriorities = settings.EligiblePriorities;
        if (eligiblePriorities is null || eligiblePriorities.Count == 0)
        {
            return false;
        }

        return notification.Priority != NotificationPriority.Unknown
            && eligiblePriorities.Contains(notification.Priority);
    }
}
