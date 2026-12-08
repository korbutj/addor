using Addor.Core.WorkItems;

namespace Addor.Core.PullRequests;

/// <summary>
/// Detects user mentions in Azure DevOps pull request comment threads and extracts normalized alert payloads.
/// </summary>
public interface IPullRequestMentionExtractor
{
    /// <summary>
    /// Determines whether the supplied comment content contains a mention targeting <paramref name="currentUserId"/>.
    /// </summary>
    /// <param name="content">The raw Markdown or HTML comment content.</param>
    /// <param name="currentUserId">The Azure DevOps user ID to match.</param>
    /// <returns><c>true</c> if the content mentions <paramref name="currentUserId"/>; otherwise, <c>false</c>.</returns>
    bool ContainsUserMention(string? content, Guid currentUserId);

    /// <summary>
    /// Extracts normalized <see cref="PullRequestMention"/> entries for comments mentioning <paramref name="currentUserId"/>.
    /// </summary>
    /// <param name="pullRequest">Metadata for the pull request owning the threads.</param>
    /// <param name="threads">The discussion threads retrieved for the pull request.</param>
    /// <param name="currentUserId">The signed-in user's Azure DevOps identity ID.</param>
    /// <param name="organizationUrl">The Azure DevOps organization URL or organization name.</param>
    /// <param name="maxSnippetLength">Maximum length of the formatted comment snippet.</param>
    /// <returns>A read-only list of extracted mentions.</returns>
    IReadOnlyList<PullRequestMention> ExtractMentions(
        PullRequestInfo pullRequest,
        IEnumerable<PullRequestThread> threads,
        Guid currentUserId,
        string organizationUrl,
        int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength);
}
