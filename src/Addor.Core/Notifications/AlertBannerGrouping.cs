namespace Addor.Core.Notifications;

/// <summary>
/// Distinguishes the grouping domain of an <see cref="AlertBannerGroupKey"/> so Pull Requests
/// and Work Items never collide even when they share the same numeric ID and project.
/// </summary>
public enum AlertBannerGroupKind
{
    Individual = 0,
    PullRequest = 1,
    WorkItem = 2
}

/// <summary>
/// Identifies whether a notification belongs to a shared Pull Request or Work Item group,
/// or an individual ungrouped notification.
/// </summary>
public readonly record struct AlertBannerGroupKey : IEquatable<AlertBannerGroupKey>
{
    private AlertBannerGroupKey(
        AlertBannerGroupKind kind,
        string project,
        int itemId,
        string individualId)
    {
        Kind = kind;
        Project = project;
        ItemId = itemId;
        IndividualId = individualId;
    }

    public AlertBannerGroupKind Kind { get; }

    public bool IsGrouped => Kind != AlertBannerGroupKind.Individual;

    public bool IsPullRequestGroup => Kind == AlertBannerGroupKind.PullRequest;

    public bool IsWorkItemGroup => Kind == AlertBannerGroupKind.WorkItem;

    public string Project { get; }

    public int ItemId { get; }

    public int PullRequestId => IsPullRequestGroup ? ItemId : 0;

    public string IndividualId { get; }

    public static bool IsPullRequestSourceKind(NotificationSourceKind sourceKind) =>
        sourceKind is NotificationSourceKind.PullRequest
            or NotificationSourceKind.PullRequestReviewer
            or NotificationSourceKind.OwnedPullRequestComment;

    public static bool IsWorkItemSourceKind(NotificationSourceKind sourceKind) =>
        sourceKind is NotificationSourceKind.WorkItem
            or NotificationSourceKind.WorkItemAssignment;

    public static AlertBannerGroupKey From(MentionNotificationViewModel mention)
    {
        ArgumentNullException.ThrowIfNull(mention);
        return CreateKey(mention.SourceKind, mention.Project, mention.ItemId, mention.Id);
    }

    public static AlertBannerGroupKey From(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return CreateKey(notification.SourceKind, notification.Project, notification.ItemId, notification.Id);
    }

    public static AlertBannerGroupKey ForPullRequest(string? project, int pullRequestId) =>
        new(
            kind: AlertBannerGroupKind.PullRequest,
            project: string.IsNullOrWhiteSpace(project) ? string.Empty : project.Trim(),
            itemId: pullRequestId,
            individualId: string.Empty);

    public static AlertBannerGroupKey ForWorkItem(string? project, int workItemId) =>
        new(
            kind: AlertBannerGroupKind.WorkItem,
            project: string.IsNullOrWhiteSpace(project) ? string.Empty : project.Trim(),
            itemId: workItemId,
            individualId: string.Empty);

    public static AlertBannerGroupKey ForIndividual(string mentionId)
    {
        ArgumentNullException.ThrowIfNull(mentionId);
        return new(
            kind: AlertBannerGroupKind.Individual,
            project: string.Empty,
            itemId: 0,
            individualId: mentionId.Trim());
    }

    public bool Equals(AlertBannerGroupKey other) =>
        Kind == other.Kind
        && ItemId == other.ItemId
        && StringComparer.OrdinalIgnoreCase.Equals(Project ?? string.Empty, other.Project ?? string.Empty)
        && StringComparer.OrdinalIgnoreCase.Equals(IndividualId ?? string.Empty, other.IndividualId ?? string.Empty);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(ItemId);
        hash.Add(Project ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        hash.Add(IndividualId ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }

    private static AlertBannerGroupKey CreateKey(
        NotificationSourceKind sourceKind,
        string? project,
        int itemId,
        string id)
    {
        if (IsPullRequestSourceKind(sourceKind) && itemId > 0)
        {
            return ForPullRequest(project, itemId);
        }

        if (IsWorkItemSourceKind(sourceKind) && itemId > 0)
        {
            return ForWorkItem(project, itemId);
        }

        return ForIndividual(id ?? string.Empty);
    }
}

/// <summary>
/// A grouped batch of notifications that should share a single alert banner pill or workspace card.
/// </summary>
public sealed record AlertBannerGroup(
    AlertBannerGroupKey Key,
    IReadOnlyList<MentionNotificationViewModel> Mentions);

/// <summary>
/// Groups incoming notifications so PR-scoped and Work-Item-scoped alerts for the same project and item ID
/// share a single group while notifications without a valid item ID remain individual.
/// </summary>
public static class AlertBannerGrouper
{
    public static IReadOnlyList<AlertBannerGroup> GroupBatch(IEnumerable<MentionNotificationViewModel> mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);

        var groups = new List<GroupBuilder>();
        var groupIndexByKey = new Dictionary<AlertBannerGroupKey, int>();

        foreach (var mention in mentions)
        {
            if (mention is null || string.IsNullOrWhiteSpace(mention.Id))
            {
                continue;
            }

            var key = AlertBannerGroupKey.From(mention);
            if (!groupIndexByKey.TryGetValue(key, out var groupIndex))
            {
                groupIndex = groups.Count;
                groupIndexByKey[key] = groupIndex;
                groups.Add(new GroupBuilder(key));
            }

            groups[groupIndex].TryAdd(mention);
        }

        if (groups.Count == 0)
        {
            return [];
        }

        var result = new AlertBannerGroup[groups.Count];
        for (var i = 0; i < groups.Count; i++)
        {
            result[i] = new AlertBannerGroup(groups[i].Key, groups[i].Mentions);
        }

        return result;
    }

    private sealed class GroupBuilder(AlertBannerGroupKey key)
    {
        private readonly HashSet<string> _seenIds = new(StringComparer.OrdinalIgnoreCase);

        public AlertBannerGroupKey Key { get; } = key;

        public List<MentionNotificationViewModel> Mentions { get; } = [];

        public void TryAdd(MentionNotificationViewModel mention)
        {
            if (_seenIds.Add(mention.Id.Trim()))
            {
                Mentions.Add(mention);
            }
        }
    }
}
