namespace Addor.Core.PullRequests;

/// <summary>
/// Client for querying Azure DevOps active pull requests and pull request comment threads.
/// </summary>
public interface IAzureDevOpsPrClient
{
    /// <summary>
    /// Retrieves active pull requests for an organization, optionally scoped to a project and/or repository.
    /// </summary>
    /// <param name="organizationUrl">The Azure DevOps organization URL or name.</param>
    /// <param name="project">Optional team project name or ID to scope the query.</param>
    /// <param name="repositoryId">Optional Git repository ID to scope the query.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A deduplicated list of active pull requests.</returns>
    Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
        string organizationUrl,
        string? project = null,
        string? repositoryId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves all comment threads for a specific pull request.
    /// </summary>
    /// <param name="organizationUrl">The Azure DevOps organization URL or name.</param>
    /// <param name="project">Optional team project name or ID.</param>
    /// <param name="repositoryId">The Git repository ID containing the pull request.</param>
    /// <param name="pullRequestId">The pull request ID.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The comment threads for the pull request.</returns>
    Task<IReadOnlyList<PullRequestThread>> GetPullRequestThreadsAsync(
        string organizationUrl,
        string? project,
        string repositoryId,
        int pullRequestId,
        CancellationToken cancellationToken = default);
}
