using Addor.Core.WorkItems;

namespace Addor.Core.PullRequests;

/// <summary>
/// Detects non-self comments on pull requests created by the current user and extracts normalized alert payloads.
/// </summary>
public interface IPullRequestOwnedCommentExtractor
{
    /// <summary>
    /// Determines whether <paramref name="pullRequest"/> was created by <paramref name="currentUserId"/>.
    /// </summary>
    /// <param name="pullRequest">The pull request metadata.</param>
    /// <param name="currentUserId">The signed-in user's Azure DevOps identity ID.</param>
    /// <returns><see langword="true"/> if <paramref name="pullRequest"/> is owned by <paramref name="currentUserId"/>; otherwise, <see langword="false"/>.</returns>
    bool IsOwnedPullRequest(PullRequestInfo pullRequest, Guid currentUserId);

    /// <summary>
    /// Extracts normalized <see cref="OwnedPullRequestCommentAlert"/> entries for non-self text comments
    /// on a pull request owned by <paramref name="currentUserId"/>.
    /// </summary>
    /// <param name="pullRequest">Metadata for the pull request owning the threads.</param>
    /// <param name="threads">The discussion threads retrieved for the pull request.</param>
    /// <param name="currentUserId">The signed-in user's Azure DevOps identity ID.</param>
    /// <param name="organizationUrl">The Azure DevOps organization URL or organization name.</param>
    /// <param name="maxSnippetLength">Maximum length of the formatted comment snippet.</param>
    /// <returns>A read-only list of extracted owned pull request comment alerts.</returns>
    IReadOnlyList<OwnedPullRequestCommentAlert> ExtractOwnedComments(
        PullRequestInfo pullRequest,
        IEnumerable<PullRequestThread> threads,
        Guid currentUserId,
        string organizationUrl,
        int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength);
}
