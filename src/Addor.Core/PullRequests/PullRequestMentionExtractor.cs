using System.Text.RegularExpressions;
using Addor.Core.Auth;
using Addor.Core.WorkItems;

namespace Addor.Core.PullRequests;

/// <summary>
/// Parses Azure DevOps pull request thread comments for Markdown <c>@&lt;GUID&gt;</c> and HTML <c>data-vss-mention</c>
/// user mentions, filters out non-actionable entries, and constructs normalized <see cref="PullRequestMention"/> payloads.
/// </summary>
public sealed partial class PullRequestMentionExtractor : IPullRequestMentionExtractor
{
    private const string MarkdownMentionReplacement = "@mention";
    private const string TextCommentType = "text";

    /// <inheritdoc />
    public bool ContainsUserMention(string? content, Guid currentUserId)
    {
        if (string.IsNullOrWhiteSpace(content) || currentUserId == Guid.Empty)
        {
            return false;
        }

        foreach (Match match in MarkdownMentionRegex().Matches(content))
        {
            if (Guid.TryParse(match.Groups[1].ValueSpan, out var parsed) && parsed == currentUserId)
            {
                return true;
            }
        }

        foreach (Match attrMatch in DataVssMentionAttributeRegex().Matches(content))
        {
            var attrValue = attrMatch.Groups[1].Success
                ? attrMatch.Groups[1].Value
                : attrMatch.Groups[2].Value;

            if (string.IsNullOrWhiteSpace(attrValue))
            {
                continue;
            }

            foreach (Match tokenMatch in GuidTokenRegex().Matches(attrValue))
            {
                if (Guid.TryParse(tokenMatch.ValueSpan, out var parsed) && parsed == currentUserId)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<PullRequestMention> ExtractMentions(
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

        var normalizedRepoId = pullRequest.RepositoryId.Trim();
        var repoName = pullRequest.RepositoryName?.Trim() ?? string.Empty;
        var projectName = pullRequest.ProjectName?.Trim() ?? string.Empty;
        var prTitle = pullRequest.Title?.Trim() ?? string.Empty;

        var results = new List<PullRequestMention>();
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

                if (!seenCommentKeys.Add((thread.Id, comment.Id)))
                {
                    continue;
                }

                if (!ContainsUserMention(comment.Content, currentUserId))
                {
                    continue;
                }

                threadDeepLink ??= FormatPullRequestDeepLink(organizationUrl, pullRequest, thread.Id);
                var fullMessage = FormatCommentFullMessage(comment.Content);

                results.Add(new PullRequestMention
                {
                    MentionKey = PullRequestMention.CreateMentionKey(normalizedRepoId, pullRequest.PullRequestId, thread.Id, comment.Id),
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
                    Snippet = FormatCommentSnippet(comment.Content, maxSnippetLength),
                    FullMessage = string.IsNullOrWhiteSpace(fullMessage) ? null : fullMessage,
                    CommentTimestamp = ResolveCommentTimestamp(comment),
                    DeepLinkUrl = threadDeepLink,
                    SourceBranch = string.IsNullOrWhiteSpace(pullRequest.SourceBranch)
                        ? null
                        : pullRequest.SourceBranch.Trim()
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Formats a browser deep-link URL for a pull request, optionally targeting a specific discussion thread.
    /// </summary>
    /// <param name="organizationUrl">The Azure DevOps organization URL or organization name.</param>
    /// <param name="pullRequest">The pull request metadata.</param>
    /// <param name="discussionId">Optional discussion thread ID to append as <c>?discussionId=...</c>.</param>
    /// <returns>The formatted pull request URL.</returns>
    public static string FormatPullRequestDeepLink(
        string organizationUrl,
        PullRequestInfo pullRequest,
        int? discussionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationUrl);
        ArgumentNullException.ThrowIfNull(pullRequest);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequest.PullRequestId);

        if (discussionId.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(discussionId.Value);
        }

        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
        var repoSegment = !string.IsNullOrWhiteSpace(pullRequest.RepositoryName)
            ? pullRequest.RepositoryName.Trim()
            : pullRequest.RepositoryId?.Trim();

        if (string.IsNullOrWhiteSpace(repoSegment))
        {
            throw new ArgumentException(
                "Pull request must specify either a repository name or repository ID.",
                nameof(pullRequest));
        }

        var escapedRepo = Uri.EscapeDataString(repoSegment);
        var projectName = pullRequest.ProjectName?.Trim();

        var baseUrl = string.IsNullOrEmpty(projectName)
            ? $"{normalizedOrgUrl}/_git/{escapedRepo}/pullrequest/{pullRequest.PullRequestId}"
            : $"{normalizedOrgUrl}/{Uri.EscapeDataString(projectName)}/_git/{escapedRepo}/pullrequest/{pullRequest.PullRequestId}";

        return discussionId.HasValue
            ? $"{baseUrl}?discussionId={discussionId.Value}"
            : baseUrl;
    }

    internal static string FormatCommentSnippet(
        string? content,
        int maxSnippetLength = HtmlSnippetFormatter.DefaultMaxSnippetLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSnippetLength);

        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var sanitized = SanitizeMarkdownMentions(content);
        return HtmlSnippetFormatter.FormatSnippet(sanitized, maxSnippetLength);
    }

    internal static string FormatCommentFullMessage(
        string? content,
        int maxLength = HtmlSnippetFormatter.DefaultMaxFullMessageLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);

        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var sanitized = SanitizeMarkdownMentions(content);
        return HtmlSnippetFormatter.FormatFullMessage(sanitized, maxLength);
    }

    // Replace Markdown @<GUID> (and HTML-encoded @&lt;GUID&gt;) before HTML tag stripping
    // so <GUID> is not treated as an HTML tag and reduced to a bare "@".
    private static string SanitizeMarkdownMentions(string content) =>
        MarkdownMentionRegex().Replace(content, MarkdownMentionReplacement);

    internal static DateTimeOffset ResolveCommentTimestamp(PullRequestComment comment)
    {
        if (comment.PublishedDate != DateTimeOffset.MinValue)
        {
            return comment.PublishedDate;
        }

        return comment.LastUpdatedDate ?? comment.LastContentUpdatedDate ?? comment.PublishedDate;
    }

    [GeneratedRegex(
        @"@(?:<|&lt;)([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})(?:>|&gt;)",
        RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex MarkdownMentionRegex();

    [GeneratedRegex(
        @"(?<=\s|^)data-vss-mention\s*=\s*(?:""([^""]*)""|'([^']*)')",
        RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex DataVssMentionAttributeRegex();

    [GeneratedRegex(
        @"(?<![0-9a-f])(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})(?![0-9a-f])",
        RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GuidTokenRegex();
}
