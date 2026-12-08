using Addor.Core.Auth;

namespace Addor.Core.WorkItems;

/// <summary>
/// Matches structured <c>mentions[].targetId</c> GUIDs against the current user and maps matching comments to <see cref="WorkItemMention"/>.
/// </summary>
public sealed class WorkItemMentionExtractor : IWorkItemMentionExtractor
{
    public IReadOnlyList<WorkItemMention> ExtractMentions(
        WorkItemMetadata workItem,
        IEnumerable<WorkItemComment> comments,
        Guid currentUserId,
        string? organizationUrl = null,
        int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentNullException.ThrowIfNull(comments);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workItem.Id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSnippetLength);

        if (currentUserId == Guid.Empty)
        {
            throw new ArgumentException("Current user ID must be a non-empty GUID.", nameof(currentUserId));
        }

        var deepLinkUrl = FormatDeepLinkUrl(workItem, organizationUrl);
        var results = new List<WorkItemMention>();
        var seenCommentIds = new HashSet<int>();

        foreach (var comment in comments)
        {
            if (comment is null || comment.Id <= 0 || comment.IsDeleted)
            {
                continue;
            }

            if (!seenCommentIds.Add(comment.Id))
            {
                continue;
            }

            if (comment.Mentions is null || comment.Mentions.Count == 0)
            {
                continue;
            }

            var mentionsCurrentUser = comment.Mentions.Any(m => m is not null && IsMatchingUserId(m.TargetId, currentUserId));
            if (!mentionsCurrentUser)
            {
                continue;
            }

            var fullMessage = HtmlSnippetFormatter.FormatFullMessage(comment.Text);

            results.Add(new WorkItemMention
            {
                MentionKey = WorkItemMention.CreateMentionKey(workItem.Id, comment.Id),
                WorkItemId = workItem.Id,
                WorkItemType = workItem.WorkItemType,
                Title = workItem.Title,
                Project = workItem.TeamProject,
                CommentId = comment.Id,
                AuthorDisplayName = string.IsNullOrWhiteSpace(comment.AuthorDisplayName)
                    ? "Unknown"
                    : comment.AuthorDisplayName.Trim(),
                AuthorUniqueName = string.IsNullOrWhiteSpace(comment.AuthorUniqueName)
                    ? null
                    : comment.AuthorUniqueName.Trim(),
                MentionedAt = comment.CreatedAt,
                Snippet = HtmlSnippetFormatter.FormatSnippet(comment.Text, maxSnippetLength),
                FullMessage = string.IsNullOrWhiteSpace(fullMessage) ? null : fullMessage,
                DeepLinkUrl = deepLinkUrl
            });
        }

        return results;
    }

    internal static bool IsMatchingUserId(string? candidateId, Guid currentUserId)
    {
        if (string.IsNullOrWhiteSpace(candidateId) || currentUserId == Guid.Empty)
        {
            return false;
        }

        return Guid.TryParse(candidateId.Trim(), out var parsed) && parsed == currentUserId;
    }

    internal static string FormatDeepLinkUrl(WorkItemMetadata workItem, string? organizationUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(workItem.HtmlUrl))
        {
            return workItem.HtmlUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(organizationUrl))
        {
            var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
            return WorkItemApiClient.BuildFallbackWorkItemHtmlUrl(normalizedOrgUrl, workItem.TeamProject, workItem.Id);
        }

        return string.Empty;
    }
}
