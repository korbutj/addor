using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Addor.Core.Auth;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.PullRequests;

/// <summary>
/// Azure DevOps REST API client for querying active Git pull requests and their comment threads.
/// </summary>
public sealed class AzureDevOpsPrClient : IAzureDevOpsPrClient
{
    internal const string ApiVersion = "7.1";
    internal const int DefaultPageSize = 100;
    internal const int MaxPages = 100;
    internal const int DefaultMaxRetries = 2;
    internal static readonly TimeSpan DefaultBaseRetryDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly int _pageSize;
    private readonly int _maxRetries;
    private readonly TimeSpan _baseRetryDelay;
    private readonly TimeSpan _maxRetryDelay;
    private readonly ILogger<AzureDevOpsPrClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureDevOpsPrClient"/> class.
    /// </summary>
    /// <param name="httpClient">The <see cref="HttpClient"/> used to issue Azure DevOps REST requests.</param>
    /// <param name="timeProvider">Optional <see cref="TimeProvider"/> for retry delays and HTTP-date calculations.</param>
    /// <param name="pageSize">The page size used for <c>$top</c>/<c>$skip</c> pull request pagination.</param>
    /// <param name="maxRetries">Maximum number of retries for HTTP 429 and transient errors.</param>
    /// <param name="baseRetryDelay">Base delay used for exponential backoff on transient failures.</param>
    /// <param name="maxRetryDelay">Maximum delay cap for both <c>Retry-After</c> and exponential backoff.</param>
    /// <param name="logger">Optional logger instance.</param>
    public AzureDevOpsPrClient(
        HttpClient httpClient,
        TimeProvider? timeProvider = null,
        int pageSize = DefaultPageSize,
        int maxRetries = DefaultMaxRetries,
        TimeSpan? baseRetryDelay = null,
        TimeSpan? maxRetryDelay = null,
        ILogger<AzureDevOpsPrClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);

        var resolvedBaseDelay = baseRetryDelay ?? DefaultBaseRetryDelay;
        var resolvedMaxDelay = maxRetryDelay ?? DefaultMaxRetryDelay;
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedBaseDelay, TimeSpan.Zero, nameof(baseRetryDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedMaxDelay, TimeSpan.Zero, nameof(maxRetryDelay));

        _httpClient = httpClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pageSize = pageSize;
        _maxRetries = maxRetries;
        _baseRetryDelay = resolvedBaseDelay;
        _maxRetryDelay = resolvedMaxDelay;
        _logger = logger ?? NullLogger<AzureDevOpsPrClient>.Instance;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestInfo>> GetActivePullRequestsAsync(
        string organizationUrl,
        string? project = null,
        string? repositoryId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
        var results = new List<PullRequestInfo>();
        var seenKeys = new HashSet<(string RepositoryId, int PullRequestId)>(PullRequestKeyComparer.Instance);

        var skip = 0;
        for (var pageIndex = 0; pageIndex < MaxPages; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var endpointUri = BuildActivePullRequestsUri(
                normalizedOrgUrl,
                project,
                repositoryId,
                _pageSize,
                skip);

            var response = await GetJsonWithRetryAsync<PullRequestListResponse>(
                endpointUri,
                "active pull requests query",
                cancellationToken).ConfigureAwait(false);

            var items = response?.Value;
            if (items is null || items.Count == 0)
            {
                break;
            }

            foreach (var dto in items)
            {
                if (dto is null || dto.PullRequestId <= 0)
                {
                    continue;
                }

                var repoId = !string.IsNullOrWhiteSpace(dto.Repository?.Id)
                    ? dto.Repository.Id.Trim()
                    : repositoryId?.Trim() ?? string.Empty;

                if (!seenKeys.Add((repoId, dto.PullRequestId)))
                {
                    continue;
                }

                results.Add(MapPullRequest(dto, normalizedOrgUrl, project, repoId));
            }

            if (items.Count < _pageSize)
            {
                break;
            }

            if (pageIndex == MaxPages - 1)
            {
                _logger.LogWarning(
                    "Active pull requests pagination reached max page limit ({MaxPages}); stopping early for {OrganizationUrl}.",
                    MaxPages,
                    normalizedOrgUrl);
                break;
            }

            skip += items.Count;
        }

        _logger.LogDebug(
            "Fetched {PullRequestCount} distinct active pull request(s) from {OrganizationUrl}.",
            results.Count,
            normalizedOrgUrl);

        return results;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestThread>> GetPullRequestThreadsAsync(
        string organizationUrl,
        string? project,
        string repositoryId,
        int pullRequestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pullRequestId);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
        var trimmedRepositoryId = repositoryId.Trim();
        var endpointUri = BuildPullRequestThreadsUri(normalizedOrgUrl, project, trimmedRepositoryId, pullRequestId);

        var response = await GetJsonWithRetryAsync<PullRequestThreadListResponse>(
            endpointUri,
            $"pull request {pullRequestId} threads query",
            cancellationToken).ConfigureAwait(false);

        if (response?.Value is null || response.Value.Count == 0)
        {
            return [];
        }

        var threads = new List<PullRequestThread>(response.Value.Count);
        foreach (var dto in response.Value)
        {
            if (dto is null || dto.Id <= 0)
            {
                continue;
            }

            threads.Add(MapThread(dto, pullRequestId, trimmedRepositoryId));
        }

        _logger.LogDebug(
            "Fetched {ThreadCount} thread(s) for pull request {PullRequestId} in repository {RepositoryId}.",
            threads.Count,
            pullRequestId,
            trimmedRepositoryId);

        return threads;
    }

    internal static Uri BuildActivePullRequestsUri(
        string normalizedOrgUrl,
        string? project,
        string? repositoryId,
        int top,
        int skip)
    {
        var basePath = string.IsNullOrWhiteSpace(project)
            ? $"{normalizedOrgUrl}/_apis/git/pullrequests"
            : $"{normalizedOrgUrl}/{Uri.EscapeDataString(project.Trim())}/_apis/git/pullrequests";

        var repoFilter = string.IsNullOrWhiteSpace(repositoryId)
            ? string.Empty
            : $"&searchCriteria.repositoryId={Uri.EscapeDataString(repositoryId.Trim())}";

        return new Uri(
            $"{basePath}?searchCriteria.status=active{repoFilter}&$top={top}&$skip={skip}&api-version={ApiVersion}",
            UriKind.Absolute);
    }

    internal static Uri BuildPullRequestThreadsUri(
        string normalizedOrgUrl,
        string? project,
        string repositoryId,
        int pullRequestId)
    {
        var escapedRepoId = Uri.EscapeDataString(repositoryId.Trim());
        var basePath = string.IsNullOrWhiteSpace(project)
            ? $"{normalizedOrgUrl}/_apis/git/repositories/{escapedRepoId}/pullRequests/{pullRequestId}/threads"
            : $"{normalizedOrgUrl}/{Uri.EscapeDataString(project.Trim())}/_apis/git/repositories/{escapedRepoId}/pullRequests/{pullRequestId}/threads";

        return new Uri($"{basePath}?api-version={ApiVersion}", UriKind.Absolute);
    }

    private async Task<TResponse?> GetJsonWithRetryAsync<TResponse>(
        Uri endpointUri,
        string operationName,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var request = CreateGetRequest(endpointUri);
                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);

                var statusCode = response.StatusCode;
                var numericStatus = (int)statusCode;

                if (statusCode == HttpStatusCode.NonAuthoritativeInformation || numericStatus is >= 300 and < 400)
                {
                    throw new HttpRequestException(
                        $"Azure DevOps {operationName} returned HTTP {numericStatus} ({statusCode}), indicating an authentication redirect or sign-in prompt.",
                        inner: null,
                        statusCode);
                }

                if (statusCode == HttpStatusCode.TooManyRequests)
                {
                    if (attempt < _maxRetries)
                    {
                        var delay = ResolveTooManyRequestsDelay(response.Headers.RetryAfter, attempt);
                        _logger.LogWarning(
                            "Azure DevOps {OperationName} returned HTTP 429 (TooManyRequests) on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs} ms.",
                            operationName,
                            attempt + 1,
                            _maxRetries + 1,
                            (long)delay.TotalMilliseconds);

                        await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    var rateLimitBody = await ReadBodySafeAsync(response, cancellationToken).ConfigureAwait(false);
                    throw CreateHttpFailureException(operationName, response, rateLimitBody);
                }

                if (IsTransientServerError(statusCode))
                {
                    if (attempt < _maxRetries)
                    {
                        var delay = CalculateExponentialBackoff(attempt);
                        _logger.LogWarning(
                            "Azure DevOps {OperationName} returned transient HTTP {StatusCode} on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs} ms.",
                            operationName,
                            numericStatus,
                            attempt + 1,
                            _maxRetries + 1,
                            (long)delay.TotalMilliseconds);

                        await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    var serverErrorBody = await ReadBodySafeAsync(response, cancellationToken).ConfigureAwait(false);
                    throw CreateHttpFailureException(operationName, response, serverErrorBody);
                }

                var body = await ReadBodySafeAsync(response, cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    throw CreateHttpFailureException(operationName, response, body);
                }

                var mediaType = response.Content?.Headers.ContentType?.MediaType;
                if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase) ||
                    body.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    throw new HttpRequestException(
                        $"Azure DevOps {operationName} returned HTML content instead of JSON, indicating a sign-in redirect.",
                        inner: null,
                        HttpStatusCode.Unauthorized);
                }

                if (string.IsNullOrWhiteSpace(body))
                {
                    return default;
                }

                return JsonSerializer.Deserialize<TResponse>(body, JsonOptions);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsTransientHttpRequestException(ex) && attempt < _maxRetries)
            {
                var delay = CalculateExponentialBackoff(attempt);
                _logger.LogWarning(
                    ex,
                    "Azure DevOps {OperationName} encountered a transient network error on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs} ms.",
                    operationName,
                    attempt + 1,
                    _maxRetries + 1,
                    (long)delay.TotalMilliseconds);

                await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static HttpRequestMessage CreateGetRequest(Uri endpointUri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, endpointUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-TFS-FedAuthRedirect", "Suppress");
        return request;
    }

    private static async Task<string> ReadBodySafeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        return response.Content is null
            ? string.Empty
            : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static HttpRequestException CreateHttpFailureException(
        string operationName,
        HttpResponseMessage response,
        string body)
    {
        var statusCode = response.StatusCode;
        var numericStatus = (int)statusCode;
        var snippet = CreateErrorSnippet(body);
        var message = string.IsNullOrEmpty(snippet)
            ? $"Azure DevOps {operationName} failed with HTTP {numericStatus} ({response.ReasonPhrase ?? statusCode.ToString()})."
            : $"Azure DevOps {operationName} failed with HTTP {numericStatus} ({response.ReasonPhrase ?? statusCode.ToString()}): {snippet}";

        return new HttpRequestException(message, inner: null, statusCode);
    }

    private static bool IsTransientServerError(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;
    }

    private static bool IsTransientHttpRequestException(HttpRequestException exception)
    {
        return exception.StatusCode is null
            || exception.StatusCode == HttpStatusCode.TooManyRequests
            || IsTransientServerError(exception.StatusCode.Value);
    }

    private TimeSpan ResolveTooManyRequestsDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        TimeSpan rawDelay;
        if (retryAfter?.Delta is { } delta)
        {
            rawDelay = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            rawDelay = date - _timeProvider.GetUtcNow();
        }
        else
        {
            rawDelay = CalculateExponentialBackoff(attempt);
        }

        if (rawDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return rawDelay > _maxRetryDelay ? _maxRetryDelay : rawDelay;
    }

    private TimeSpan CalculateExponentialBackoff(int attempt)
    {
        if (_baseRetryDelay <= TimeSpan.Zero || _maxRetryDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var factor = Math.Pow(2, attempt);
        var scaledTicks = _baseRetryDelay.Ticks * factor;
        if (scaledTicks >= _maxRetryDelay.Ticks || double.IsInfinity(scaledTicks))
        {
            return _maxRetryDelay;
        }

        return TimeSpan.FromTicks((long)scaledTicks);
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
    }

    private static PullRequestInfo MapPullRequest(
        PullRequestDto dto,
        string normalizedOrgUrl,
        string? fallbackProject,
        string repoId)
    {
        var repoName = dto.Repository?.Name?.Trim() ?? string.Empty;
        var projectName = !string.IsNullOrWhiteSpace(dto.Repository?.Project?.Name)
            ? dto.Repository.Project.Name.Trim()
            : fallbackProject?.Trim() ?? string.Empty;

        var reviewers = dto.Reviewers is null || dto.Reviewers.Count == 0
            ? (IReadOnlyList<PullRequestReviewer>)[]
            : dto.Reviewers
                .Where(r => r is not null)
                .Select(r => new PullRequestReviewer
                {
                    Id = r!.Id?.Trim() ?? string.Empty,
                    DisplayName = ResolveDisplayName(r.DisplayName, r.UniqueName),
                    UniqueName = string.IsNullOrWhiteSpace(r.UniqueName) ? null : r.UniqueName.Trim(),
                    Vote = r.Vote,
                    IsRequired = r.IsRequired,
                    IsContainer = r.IsContainer
                })
                .ToArray();

        return new PullRequestInfo
        {
            PullRequestId = dto.PullRequestId,
            Title = dto.Title ?? string.Empty,
            RepositoryId = repoId,
            RepositoryName = repoName,
            ProjectName = projectName,
            Status = string.IsNullOrWhiteSpace(dto.Status) ? string.Empty : dto.Status.Trim(),
            CreatedById = string.IsNullOrWhiteSpace(dto.CreatedBy?.Id) ? null : dto.CreatedBy.Id.Trim(),
            CreatedByDisplayName = ResolveDisplayName(dto.CreatedBy?.DisplayName, dto.CreatedBy?.UniqueName),
            CreatedByUniqueName = string.IsNullOrWhiteSpace(dto.CreatedBy?.UniqueName) ? null : dto.CreatedBy.UniqueName.Trim(),
            CreationDate = dto.CreationDate ?? DateTimeOffset.MinValue,
            WebUrl = BuildPullRequestWebUrl(normalizedOrgUrl, dto, projectName, repoName, repoId),
            SourceBranch = NormalizeBranchName(dto.SourceRefName),
            Reviewers = reviewers
        };
    }

    private static PullRequestThread MapThread(
        PullRequestThreadDto dto,
        int pullRequestId,
        string repositoryId)
    {
        var comments = dto.Comments is null || dto.Comments.Count == 0
            ? (IReadOnlyList<PullRequestComment>)[]
            : dto.Comments
                .Where(c => c is not null && c.Id > 0)
                .Select(c => new PullRequestComment
                {
                    Id = c!.Id,
                    ThreadId = dto.Id,
                    ParentCommentId = c.ParentCommentId ?? 0,
                    Content = c.Content ?? string.Empty,
                    CommentType = string.IsNullOrWhiteSpace(c.CommentType) ? "unknown" : c.CommentType.Trim(),
                    IsDeleted = c.IsDeleted,
                    AuthorId = string.IsNullOrWhiteSpace(c.Author?.Id) ? null : c.Author.Id.Trim(),
                    AuthorDisplayName = ResolveDisplayName(c.Author?.DisplayName, c.Author?.UniqueName),
                    AuthorUniqueName = string.IsNullOrWhiteSpace(c.Author?.UniqueName) ? null : c.Author.UniqueName.Trim(),
                    PublishedDate = c.PublishedDate ?? c.LastUpdatedDate ?? DateTimeOffset.MinValue,
                    LastUpdatedDate = c.LastUpdatedDate,
                    LastContentUpdatedDate = c.LastContentUpdatedDate
                })
                .ToArray();

        return new PullRequestThread
        {
            Id = dto.Id,
            PullRequestId = pullRequestId,
            RepositoryId = repositoryId,
            PublishedDate = dto.PublishedDate ?? dto.LastUpdatedDate ?? DateTimeOffset.MinValue,
            LastUpdatedDate = dto.LastUpdatedDate,
            Status = string.IsNullOrWhiteSpace(dto.Status) ? "unknown" : dto.Status.Trim(),
            IsDeleted = dto.IsDeleted,
            Comments = comments
        };
    }

    private static string BuildPullRequestWebUrl(
        string normalizedOrgUrl,
        PullRequestDto dto,
        string projectName,
        string repoName,
        string repoId)
    {
        if (!string.IsNullOrWhiteSpace(dto.Repository?.WebUrl))
        {
            return $"{dto.Repository.WebUrl.Trim().TrimEnd('/')}/pullrequest/{dto.PullRequestId}";
        }

        var repoSegment = !string.IsNullOrWhiteSpace(repoName) ? repoName : repoId;
        if (!string.IsNullOrWhiteSpace(repoSegment))
        {
            return string.IsNullOrWhiteSpace(projectName)
                ? $"{normalizedOrgUrl}/_git/{Uri.EscapeDataString(repoSegment)}/pullrequest/{dto.PullRequestId}"
                : $"{normalizedOrgUrl}/{Uri.EscapeDataString(projectName)}/_git/{Uri.EscapeDataString(repoSegment)}/pullrequest/{dto.PullRequestId}";
        }

        return dto.Url?.Trim() ?? string.Empty;
    }

    internal static string? NormalizeBranchName(string? refName)
    {
        if (string.IsNullOrWhiteSpace(refName))
        {
            return null;
        }

        var trimmed = refName.Trim();
        const string headsPrefix = "refs/heads/";
        if (trimmed.StartsWith(headsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[headsPrefix.Length..];
        }

        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string ResolveDisplayName(string? displayName, string? uniqueName)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            return displayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(uniqueName))
        {
            return uniqueName.Trim();
        }

        return "Unknown";
    }

    private static string CreateErrorSnippet(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var trimmed = body.Trim();
        return trimmed.Length <= 240 ? trimmed : $"{trimmed[..240]}...";
    }

    private sealed class PullRequestKeyComparer : IEqualityComparer<(string RepositoryId, int PullRequestId)>
    {
        public static readonly PullRequestKeyComparer Instance = new();

        public bool Equals((string RepositoryId, int PullRequestId) x, (string RepositoryId, int PullRequestId) y) =>
            x.PullRequestId == y.PullRequestId &&
            string.Equals(x.RepositoryId, y.RepositoryId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string RepositoryId, int PullRequestId) obj)
        {
            var hash = new HashCode();
            hash.Add(obj.RepositoryId, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.PullRequestId);
            return hash.ToHashCode();
        }
    }
}
