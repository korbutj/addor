using System.Globalization;
using System.Text;
using Addor.Core.Configuration;
using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Deterministically appends pull request context and automation workflow guardrails
/// (committing, pushing, and PR thread responding) to auto-retargeted Claude Code prompts.
/// </summary>
public static class ClaudeAutoRetargetPromptBuilder
{
    public const string AzureDevOpsResourceId = "499b84ac-1321-427f-aa17-267ca6975798";

    public static string BuildPrompt(
        string basePrompt,
        MentionNotification notification,
        AppConfig config,
        AutoRetargetSettings settings)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(settings);

        var trimmedBase = (basePrompt ?? string.Empty).Trim();
        var coordinates = ResolveCoordinates(notification);

        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(trimmedBase))
        {
            sb.AppendLine(trimmedBase);
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine("## PR Context & Automation Instructions");

        var orgUrl = string.IsNullOrWhiteSpace(config.OrganizationUrl)
            ? null
            : config.OrganizationUrl.Trim().TrimEnd('/');

        if (!string.IsNullOrWhiteSpace(orgUrl))
        {
            sb.AppendLine($"- Organization: {orgUrl}");
        }

        if (!string.IsNullOrWhiteSpace(notification.Project))
        {
            sb.AppendLine($"- Project: {notification.Project.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(notification.RepositoryName))
        {
            sb.AppendLine($"- Repository: {notification.RepositoryName.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(coordinates.RepositoryId))
        {
            sb.AppendLine($"- Repository ID: {coordinates.RepositoryId}");
        }

        if (notification.ItemId > 0)
        {
            sb.AppendLine($"- Pull Request: #{notification.ItemId}");
        }

        if (!string.IsNullOrWhiteSpace(coordinates.SourceBranch))
        {
            sb.AppendLine($"- PR Source Branch: {coordinates.SourceBranch}");
        }

        if (coordinates.ThreadId.HasValue)
        {
            sb.AppendLine($"- PR Thread ID: {coordinates.ThreadId.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (coordinates.CommentId.HasValue)
        {
            sb.AppendLine($"- PR Comment ID: {coordinates.CommentId.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(notification.DeepLinkUrl))
        {
            sb.AppendLine($"- Reference URL: {notification.DeepLinkUrl.Trim()}");
        }

        sb.AppendLine();
        sb.AppendLine("### Git, Commit & Push Policy");
        if (!string.IsNullOrWhiteSpace(coordinates.SourceBranch))
        {
            sb.AppendLine($"- First check `git status` and the active branch. Ensure you are on the PR source branch `{coordinates.SourceBranch}`. If you are on a different branch, switch to `{coordinates.SourceBranch}` only when the working tree is clean; otherwise stop and ask the user before making edits.");
        }
        else
        {
            sb.AppendLine("- First check `git status` and verify you are on the PR's source branch (never make PR fixes directly on `main` or `master`).");
        }

        if (!settings.AutoCommit)
        {
            sb.AppendLine("- Automatic commit is OFF: Do NOT run `git commit` or `git push`. Leave your edits in the working tree, summarize what you changed, and wait for the user to review, commit, and push.");
        }
        else if (!settings.AutoPush)
        {
            sb.AppendLine($"- Automatic commit is ON (push is OFF): After running relevant build/tests and confirming they pass, stage only the files you modified for PR #{notification.ItemId} and create a concise local commit. Do NOT amend existing commits and do NOT run `git push`; wait for the user to push.");
        }
        else
        {
            var pushTarget = !string.IsNullOrWhiteSpace(coordinates.SourceBranch)
                ? $"`origin {coordinates.SourceBranch}`"
                : "the verified PR source branch on `origin`";
            sb.AppendLine($"- Automatic commit and push are ON: After running relevant build/tests and confirming they pass, stage only the files you modified for PR #{notification.ItemId}, create a concise commit, and push to {pushTarget}.");
            sb.AppendLine("- Safety guardrails: NEVER force-push (`--force` or `--force-with-lease`), NEVER amend existing commits, and NEVER push to `main`, `master`, or any branch other than the PR's source branch. If the PR branch cannot be verified or unrelated uncommitted changes exist, stop and ask the user.");
        }

        sb.AppendLine();
        sb.AppendLine("### PR Comment Reply Policy");
        if (!settings.AutoRespondToPrComment)
        {
            sb.AppendLine("- Automatic PR reply is OFF: Do NOT post a reply to the Azure DevOps PR comment thread. Draft a concise suggested reply in the terminal and wait for the user to approve before posting.");
        }
        else
        {
            var statusNote = settings.AutoPush
                ? "Include a brief summary of the fix and the pushed commit SHA (when committed and pushed)."
                : settings.AutoCommit
                    ? "Include a brief summary of the fix and clearly state that the commit is ready locally and pending push."
                    : "Include a brief summary of the fix and clearly state that the changes are ready locally in the working tree and pending commit/push.";

            sb.AppendLine($"- Automatic PR reply is ON: After finishing the fix (and any enabled commit/push step), post a concise reply to this Azure DevOps PR comment thread. {statusNote}");
            sb.AppendLine("- Post a reply comment only — do NOT resolve or close the PR thread.");

            var replyUri = TryBuildReplyCommentsUri(orgUrl, notification.Project, coordinates.RepositoryId, notification.ItemId, coordinates.ThreadId);
            if (!string.IsNullOrWhiteSpace(replyUri))
            {
                var parentCommentPart = coordinates.CommentId.HasValue
                    ? $"\"parentCommentId\":{coordinates.CommentId.Value.ToString(CultureInfo.InvariantCulture)},"
                    : string.Empty;
                sb.AppendLine("- You can post the reply using the authenticated Azure CLI session:");
                sb.AppendLine($"  `az rest --method post --resource {AzureDevOpsResourceId} --uri \"{replyUri}\" --headers \"Content-Type=application/json\" --body '{{{parentCommentPart}\"content\":\"<your reply>\",\"commentType\":1}}'`");
            }
            else
            {
                sb.AppendLine("- Use the authenticated Azure CLI (`az rest` with resource `" + AzureDevOpsResourceId + "`) against the PR thread referenced above to post the reply.");
            }
        }

        return sb.ToString().TrimEnd();
    }

    internal static PullRequestCommentCoordinates ResolveCoordinates(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var repositoryId = string.IsNullOrWhiteSpace(notification.RepositoryId)
            ? null
            : notification.RepositoryId.Trim();
        var threadId = notification.ThreadId is > 0 ? notification.ThreadId : null;
        var commentId = notification.CommentId is > 0 ? notification.CommentId : null;
        var sourceBranch = string.IsNullOrWhiteSpace(notification.SourceBranch)
            ? null
            : notification.SourceBranch.Trim();

        if ((repositoryId is null || threadId is null || commentId is null) &&
            TryParseNotificationKey(notification.Id, out var parsedRepoId, out var parsedThreadId, out var parsedCommentId))
        {
            repositoryId ??= parsedRepoId;
            threadId ??= parsedThreadId;
            commentId ??= parsedCommentId;
        }

        return new PullRequestCommentCoordinates(repositoryId, threadId, commentId, sourceBranch);
    }

    internal static bool TryParseNotificationKey(
        string? notificationId,
        out string? repositoryId,
        out int? threadId,
        out int? commentId)
    {
        repositoryId = null;
        threadId = null;
        commentId = null;

        if (string.IsNullOrWhiteSpace(notificationId))
        {
            return false;
        }

        // Format: "pr:{repoId}:{prId}:thread:{threadId}:comment:{commentId}"
        // or      "pr-owned-comment:{repoId}:{prId}:thread:{threadId}:comment:{commentId}"
        var parts = notificationId.Trim().Split(':');
        if (parts.Length < 7)
        {
            return false;
        }

        if (!string.Equals(parts[0], "pr", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parts[0], "pr-owned-comment", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var commentIndex = parts.Length - 2;
        var threadIndex = parts.Length - 4;
        if (!string.Equals(parts[threadIndex], "thread", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parts[commentIndex], "comment", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (int.TryParse(parts[threadIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedThread) &&
            parsedThread > 0)
        {
            threadId = parsedThread;
        }

        if (int.TryParse(parts[commentIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedComment) &&
            parsedComment > 0)
        {
            commentId = parsedComment;
        }

        // Repository ID sits between prefix (index 0) and prId (index threadIndex - 1).
        if (threadIndex > 2)
        {
            var repoSegment = string.Join(':', parts[1..(threadIndex - 1)]).Trim();
            if (!string.IsNullOrWhiteSpace(repoSegment))
            {
                repositoryId = repoSegment;
            }
        }

        return repositoryId is not null || threadId is not null || commentId is not null;
    }

    internal static string? TryBuildReplyCommentsUri(
        string? organizationUrl,
        string? project,
        string? repositoryId,
        int pullRequestId,
        int? threadId)
    {
        if (string.IsNullOrWhiteSpace(organizationUrl) ||
            string.IsNullOrWhiteSpace(repositoryId) ||
            pullRequestId <= 0 ||
            threadId is not > 0)
        {
            return null;
        }

        var org = organizationUrl.Trim().TrimEnd('/');
        var repo = Uri.EscapeDataString(repositoryId.Trim());
        var pr = pullRequestId.ToString(CultureInfo.InvariantCulture);
        var thread = threadId.Value.ToString(CultureInfo.InvariantCulture);

        return string.IsNullOrWhiteSpace(project)
            ? $"{org}/_apis/git/repositories/{repo}/pullRequests/{pr}/threads/{thread}/comments?api-version=7.1"
            : $"{org}/{Uri.EscapeDataString(project.Trim())}/_apis/git/repositories/{repo}/pullRequests/{pr}/threads/{thread}/comments?api-version=7.1";
    }

    internal sealed record PullRequestCommentCoordinates(
        string? RepositoryId,
        int? ThreadId,
        int? CommentId,
        string? SourceBranch);
}
