namespace Addor.Core.WorkItems;

/// <summary>
/// Extracts structured user mentions from work item comments into <see cref="WorkItemMention"/> alerts.
/// </summary>
public interface IWorkItemMentionExtractor
{
    IReadOnlyList<WorkItemMention> ExtractMentions(
        WorkItemMetadata workItem,
        IEnumerable<WorkItemComment> comments,
        Guid currentUserId,
        string? organizationUrl = null,
        int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength);
}
