using Addor.Core.WorkItems;

namespace Addor.Core.PullRequests;

/// <summary>
/// Filters Azure DevOps pull request discussion threads on pull requests created by the current user
/// and constructs normalized <see cref="OwnedPullRequestCommentAlert"/> payloads for non-self comments.
/// </summary>
public sealed class PullRequestOwnedCommentExtractor : IPullRequestOwnedCommentExtractor
{
    private const string TextCommentType = "text";
    private const string ActivePullRequestStatus = "active";

    /// <inheritdoc />
    public bool IsOwnedPullRequest(PullRequestInfo pullRequest, Guid currentUserId)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);

        if (currentUserId == Guid.Empty || string.IsNullOrWhiteSpace(pullRequest.CreatedById))
        {
            return false;
        }

        return Guid.TryParse(pullRequest.CreatedById, out var creatorId) && creatorId == currentUserId;
    }

    /// <inheritdoc />
    public IReadOnlyList<OwnedPullRequestCommentAlert> ExtractOwnedComments(
        PullRequestInfo pullRequest,
        IEnumerable<PullRequestThread> threads,
        Guid currentUserId,
        string organizationUrl,
        int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        ArgumentNullException.ThrowIfNull(threads);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequest.PullRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pullRequest.RepositoryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationUrl);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSnippetLength);

        if (currentUserId == Guid.Empty)
        {
            throw new ArgumentException("Current user ID must be a non-empty GUID.", nameof(currentUserId));
        }

        if (!IsOwnedPullRequest(pullRequest, currentUserId))
        {
            return [];
        }

        if (!string.IsNullOrWhiteSpace(pullRequest.Status) &&
            !string.Equals(pullRequest.Status.Trim(), ActivePullRequestStatus, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var normalizedRepoId = pullRequest.RepositoryId.Trim();
        var repoName = pullRequest.RepositoryName?.Trim() ?? string.Empty;
        var projectName = pullRequest.ProjectName?.Trim() ?? string.Empty;
        var prTitle = pullRequest.Title?.Trim() ?? string.Empty;

        var results = new List<OwnedPullRequestCommentAlert>();
        var seenCommentKeys = new HashSet<(int ThreadId, int CommentId)>();

        foreach (var thread in threads)
        {
            if (thread is null || thread.IsDeleted || thread.Id <= 0 || thread.Comments is null)
            {
                continue;
            }

            string? threadDeepLink = null;

            foreach (var comment in thread.Comments)
            {
                if (comment is null || comment.IsDeleted || comment.Id <= 0)
                {
                    continue;
                }

                if (!string.Equals(comment.CommentType, TextCommentType, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(comment.Content))
                {
                    continue;
                }

                if (!seenCommentKeys.Add((thread.Id, comment.Id)))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(comment.AuthorId) &&
                    Guid.TryParse(comment.AuthorId, out var authorId) &&
                    authorId == currentUserId)
                {
                    continue;
                }

                var snippet = PullRequestMentionExtractor.FormatCommentSnippet(comment.Content, maxSnippetLength);
                var fullMessage = PullRequestMentionExtractor.FormatCommentFullMessage(comment.Content);
                if (string.IsNullOrWhiteSpace(snippet) && string.IsNullOrWhiteSpace(fullMessage))
                {
                    continue;
                }

                threadDeepLink ??= PullRequestMentionExtractor.FormatPullRequestDeepLink(organizationUrl, pullRequest, thread.Id);

                results.Add(new OwnedPullRequestCommentAlert
                {
                    AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey(
                        normalizedRepoId,
                        pullRequest.PullRequestId,
                        thread.Id,
                        comment.Id),
                    PullRequestId = pullRequest.PullRequestId,
                    RepositoryId = normalizedRepoId,
                    RepositoryName = repoName,
                    ProjectName = projectName,
                    PullRequestTitle = prTitle,
                    ThreadId = thread.Id,
                    CommentId = comment.Id,
                    AuthorDisplayName = string.IsNullOrWhiteSpace(comment.AuthorDisplayName)
                        ? "Unknown"
                        : comment.AuthorDisplayName.Trim(),
                    AuthorUniqueName = string.IsNullOrWhiteSpace(comment.AuthorUniqueName)
                        ? null
                        : comment.AuthorUniqueName.Trim(),
                    Snippet = snippet,
                    FullMessage = string.IsNullOrWhiteSpace(fullMessage) ? null : fullMessage,
                    CommentTimestamp = PullRequestMentionExtractor.ResolveCommentTimestamp(comment),
                    DeepLinkUrl = threadDeepLink,
                    SourceBranch = string.IsNullOrWhiteSpace(pullRequest.SourceBranch)
                        ? null
                        : pullRequest.SourceBranch.Trim()
                });
            }
        }

        return results;
    }
}
