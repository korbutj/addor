using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Addor.Core.Auth;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.WorkItems;

/// <summary>
/// Azure DevOps REST client for querying <c>@RecentMentions</c> via WIQL and retrieving work item metadata in batches.
/// </summary>
public sealed class WorkItemApiClient : IWorkItemApiClient
{
    internal const string ApiVersion = "7.1";
    internal const string CommentsApiVersion = "7.1-preview.4";
    internal const int MaxBatchSize = 200;
    internal const int MaxCommentPages = 100;
    internal const string RecentMentionsWiql = "SELECT [System.Id] FROM WorkItems WHERE [System.Id] IN (@RecentMentions)";
    internal const string AssignedToMeWiql = "SELECT [System.Id] FROM WorkItems WHERE [System.AssignedTo] = @Me ORDER BY [System.ChangedDate] DESC";
    internal const int AssignedToMeTop = 200;
    private const string ContinuationTokenHeaderName = "x-ms-continuationtoken";

    internal static readonly string[] MetadataFields =
    [
        "System.Id",
        "System.Title",
        "System.WorkItemType",
        "System.TeamProject",
        "System.Rev",
        "System.AssignedTo",
        "System.ChangedBy",
        "System.ChangedDate",
        "System.State"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<WorkItemApiClient> _logger;

    public WorkItemApiClient(
        HttpClient httpClient,
        ILogger<WorkItemApiClient>? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? NullLogger<WorkItemApiClient>.Instance;
    }

    public async Task<IReadOnlyList<int>> QueryRecentMentionWorkItemIdsAsync(
        string organizationUrl,
        string? project,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var endpointUri = BuildWiqlUri(organizationUrl, project);
        var payload = new WiqlQueryRequest { Query = RecentMentionsWiql };

        var response = await PostJsonAsync<WiqlQueryRequest, WiqlQueryResponse>(
            endpointUri,
            payload,
            "WIQL recent mentions query",
            cancellationToken).ConfigureAwait(false);

        if (response?.WorkItems is null || response.WorkItems.Count == 0)
        {
            return [];
        }

        var distinctIds = new List<int>(response.WorkItems.Count);
        var seen = new HashSet<int>();
        foreach (var item in response.WorkItems)
        {
            if (item is not null && item.Id > 0 && seen.Add(item.Id))
            {
                distinctIds.Add(item.Id);
            }
        }

        _logger.LogDebug(
            "WIQL @RecentMentions returned {WorkItemCount} distinct work item ID(s) for {EndpointUri}.",
            distinctIds.Count,
            endpointUri);

        return distinctIds;
    }

    public async Task<IReadOnlyList<int>> QueryAssignedToMeWorkItemIdsAsync(
        string organizationUrl,
        string? project,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var endpointUri = BuildWiqlUri(organizationUrl, project, AssignedToMeTop);
        var payload = new WiqlQueryRequest { Query = AssignedToMeWiql };

        var response = await PostJsonAsync<WiqlQueryRequest, WiqlQueryResponse>(
            endpointUri,
            payload,
            "WIQL assigned-to-me query",
            cancellationToken).ConfigureAwait(false);

        if (response?.WorkItems is null || response.WorkItems.Count == 0)
        {
            return [];
        }

        var distinctIds = new List<int>(response.WorkItems.Count);
        var seen = new HashSet<int>();
        foreach (var item in response.WorkItems)
        {
            if (item is not null && item.Id > 0 && seen.Add(item.Id))
            {
                distinctIds.Add(item.Id);
            }
        }

        _logger.LogDebug(
            "WIQL @Me assigned-to-me returned {WorkItemCount} distinct work item ID(s) for {EndpointUri}.",
            distinctIds.Count,
            endpointUri);

        return distinctIds;
    }

    public async Task<IReadOnlyList<WorkItemMetadata>> GetWorkItemMetadataAsync(
        string organizationUrl,
        string? project,
        IEnumerable<int> workItemIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workItemIds);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);

        var orderedIds = new List<int>();
        var seen = new HashSet<int>();
        foreach (var id in workItemIds)
        {
            if (id > 0 && seen.Add(id))
            {
                orderedIds.Add(id);
            }
        }

        if (orderedIds.Count == 0)
        {
            return [];
        }

        var endpointUri = BuildWorkItemsBatchUri(normalizedOrgUrl, project);
        var results = new List<WorkItemMetadata>(orderedIds.Count);

        foreach (var chunk in orderedIds.Chunk(MaxBatchSize))
        {
            var payload = new WorkItemsBatchRequest
            {
                Ids = chunk,
                Fields = MetadataFields,
                ErrorPolicy = "Omit"
            };

            var batchResponse = await PostJsonAsync<WorkItemsBatchRequest, WorkItemsBatchResponse>(
                endpointUri,
                payload,
                "work items batch metadata",
                cancellationToken).ConfigureAwait(false);

            if (batchResponse?.Value is null || batchResponse.Value.Count == 0)
            {
                continue;
            }

            foreach (var item in batchResponse.Value)
            {
                if (item is null)
                {
                    continue;
                }

                var id = item.Id > 0 ? item.Id : item.Fields?.SystemId ?? 0;
                if (id <= 0)
                {
                    continue;
                }

                var teamProject = item.Fields?.TeamProject ?? project?.Trim() ?? string.Empty;
                var htmlUrl = !string.IsNullOrWhiteSpace(item.Links?.Html?.Href)
                    ? item.Links.Html.Href.Trim()
                    : BuildFallbackWorkItemHtmlUrl(normalizedOrgUrl, teamProject, id);

                var assignedTo = ParseIdentityField(item.Fields?.AssignedTo);
                var changedBy = ParseIdentityField(item.Fields?.ChangedBy);
                var rev = item.Fields?.Rev ?? item.Rev;

                results.Add(new WorkItemMetadata
                {
                    Id = id,
                    Title = item.Fields?.Title ?? string.Empty,
                    WorkItemType = item.Fields?.WorkItemType ?? string.Empty,
                    TeamProject = teamProject,
                    HtmlUrl = htmlUrl,
                    Rev = rev is > 0 ? rev : null,
                    AssignedToId = assignedTo.Id,
                    AssignedToDisplayName = assignedTo.DisplayName,
                    AssignedToUniqueName = assignedTo.UniqueName,
                    ChangedById = changedBy.Id,
                    ChangedByDisplayName = changedBy.DisplayName,
                    ChangedByUniqueName = changedBy.UniqueName,
                    ChangedDate = item.Fields?.ChangedDate,
                    State = string.IsNullOrWhiteSpace(item.Fields?.State) ? null : item.Fields.State.Trim()
                });
            }
        }

        _logger.LogDebug(
            "Fetched metadata for {MetadataCount} of {RequestedCount} work item ID(s) from {EndpointUri}.",
            results.Count,
            orderedIds.Count,
            endpointUri);

        return results;
    }

    public async Task<IReadOnlyList<WorkItemComment>> GetWorkItemCommentsAsync(
        string organizationUrl,
        string project,
        int workItemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workItemId);
        cancellationToken.ThrowIfCancellationRequested();

        var comments = new List<WorkItemComment>();
        var seenCommentIds = new HashSet<int>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? continuationToken = null;

        for (var pageIndex = 0; pageIndex < MaxCommentPages; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var endpointUri = BuildWorkItemCommentsUri(organizationUrl, project, workItemId, continuationToken);
            var (page, headerToken) = await SendJsonAsync<WorkItemCommentsResponse>(
                () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, endpointUri);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    request.Headers.TryAddWithoutValidation("X-TFS-FedAuthRedirect", "Suppress");
                    return request;
                },
                $"work item {workItemId} comments retrieval",
                cancellationToken).ConfigureAwait(false);

            if (page?.Comments is not null)
            {
                foreach (var dto in page.Comments)
                {
                    if (dto is null || dto.Id <= 0 || !seenCommentIds.Add(dto.Id))
                    {
                        continue;
                    }

                    comments.Add(MapComment(dto, workItemId));
                }
            }

            var nextToken = !string.IsNullOrWhiteSpace(page?.ContinuationToken)
                ? page.ContinuationToken.Trim()
                : headerToken;

            if (string.IsNullOrWhiteSpace(nextToken))
            {
                break;
            }

            if (!seenTokens.Add(nextToken))
            {
                _logger.LogWarning(
                    "Work item {WorkItemId} comments pagination repeated continuation token; stopping early after {PageCount} page(s).",
                    workItemId,
                    pageIndex + 1);
                break;
            }

            if (pageIndex == MaxCommentPages - 1)
            {
                _logger.LogWarning(
                    "Work item {WorkItemId} comments pagination reached max page limit ({MaxCommentPages}); stopping early.",
                    workItemId,
                    MaxCommentPages);
                break;
            }

            continuationToken = nextToken;
        }

        _logger.LogDebug(
            "Fetched {CommentCount} comment(s) for work item {WorkItemId} in project {Project}.",
            comments.Count,
            workItemId,
            project.Trim());

        return comments;
    }

    internal static Uri BuildWiqlUri(string organizationUrl, string? project, int? top = null)
    {
        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
        var topQuery = top is > 0 ? $"&$top={top.Value}" : string.Empty;
        return string.IsNullOrWhiteSpace(project)
            ? new Uri($"{normalizedOrgUrl}/_apis/wit/wiql?api-version={ApiVersion}{topQuery}", UriKind.Absolute)
            : new Uri($"{normalizedOrgUrl}/{Uri.EscapeDataString(project.Trim())}/_apis/wit/wiql?api-version={ApiVersion}{topQuery}", UriKind.Absolute);
    }

    internal static Uri BuildWorkItemsBatchUri(string organizationUrl, string? project)
    {
        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
        return string.IsNullOrWhiteSpace(project)
            ? new Uri($"{normalizedOrgUrl}/_apis/wit/workitemsbatch?api-version={ApiVersion}", UriKind.Absolute)
            : new Uri($"{normalizedOrgUrl}/{Uri.EscapeDataString(project.Trim())}/_apis/wit/workitemsbatch?api-version={ApiVersion}", UriKind.Absolute);
    }

    internal static string BuildFallbackWorkItemHtmlUrl(string normalizedOrgUrl, string? teamProject, int workItemId)
    {
        return string.IsNullOrWhiteSpace(teamProject)
            ? $"{normalizedOrgUrl}/_workitems/edit/{workItemId}"
            : $"{normalizedOrgUrl}/{Uri.EscapeDataString(teamProject.Trim())}/_workitems/edit/{workItemId}";
    }

    internal static Uri BuildWorkItemCommentsUri(
        string organizationUrl,
        string project,
        int workItemId,
        string? continuationToken = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workItemId);

        var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
        var escapedProject = Uri.EscapeDataString(project.Trim());
        var baseUrl = $"{normalizedOrgUrl}/{escapedProject}/_apis/wit/workitems/{workItemId}/comments?api-version={CommentsApiVersion}";

        if (!string.IsNullOrWhiteSpace(continuationToken))
        {
            baseUrl = $"{baseUrl}&continuationToken={Uri.EscapeDataString(continuationToken.Trim())}";
        }

        return new Uri(baseUrl, UriKind.Absolute);
    }

    private static WorkItemComment MapComment(WorkItemCommentDto dto, int fallbackWorkItemId)
    {
        var displayName = !string.IsNullOrWhiteSpace(dto.CreatedBy?.DisplayName)
            ? dto.CreatedBy.DisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(dto.CreatedBy?.UniqueName)
                ? dto.CreatedBy.UniqueName.Trim()
                : "Unknown");

        var mentions = dto.Mentions is null || dto.Mentions.Count == 0
            ? (IReadOnlyList<WorkItemCommentMention>)[]
            : dto.Mentions
                .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.TargetId))
                .Select(m => new WorkItemCommentMention
                {
                    TargetId = m!.TargetId!.Trim(),
                    ArtifactId = string.IsNullOrWhiteSpace(m.ArtifactId) ? null : m.ArtifactId.Trim(),
                    ArtifactType = string.IsNullOrWhiteSpace(m.ArtifactType) ? null : m.ArtifactType.Trim(),
                    CommentId = m.CommentId
                })
                .ToArray();

        return new WorkItemComment
        {
            Id = dto.Id,
            WorkItemId = dto.WorkItemId is > 0 ? dto.WorkItemId.Value : fallbackWorkItemId,
            Text = !string.IsNullOrEmpty(dto.Text) ? dto.Text : dto.RenderedText ?? string.Empty,
            AuthorId = string.IsNullOrWhiteSpace(dto.CreatedBy?.Id) ? null : dto.CreatedBy.Id.Trim(),
            AuthorDisplayName = displayName,
            AuthorUniqueName = string.IsNullOrWhiteSpace(dto.CreatedBy?.UniqueName) ? null : dto.CreatedBy.UniqueName.Trim(),
            CreatedAt = dto.CreatedDate ?? dto.ModifiedDate ?? DateTimeOffset.MinValue,
            ModifiedAt = dto.ModifiedDate,
            IsDeleted = dto.IsDeleted,
            Mentions = mentions
        };
    }

    private async Task<TResponse?> PostJsonAsync<TRequest, TResponse>(
        Uri endpointUri,
        TRequest payload,
        string operationName,
        CancellationToken cancellationToken)
    {
        var jsonPayload = JsonSerializer.Serialize(payload, JsonOptions);

        var (response, _) = await SendJsonAsync<TResponse>(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
                {
                    Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
                };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.TryAddWithoutValidation("X-TFS-FedAuthRedirect", "Suppress");
                return request;
            },
            operationName,
            cancellationToken).ConfigureAwait(false);

        return response;
    }

    private async Task<(TResponse? Payload, string? ContinuationToken)> SendJsonAsync<TResponse>(
        Func<HttpRequestMessage> requestFactory,
        string operationName,
        CancellationToken cancellationToken)
    {
        using var request = requestFactory();
        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        var body = response.Content is null
            ? string.Empty
            : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var statusCode = response.StatusCode;
        var numericStatus = (int)statusCode;

        if (statusCode == HttpStatusCode.NonAuthoritativeInformation || numericStatus is >= 300 and < 400)
        {
            throw new HttpRequestException(
                $"Azure DevOps {operationName} returned HTTP {numericStatus} ({statusCode}), indicating an authentication redirect or sign-in prompt.",
                inner: null,
                statusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            var snippet = CreateErrorSnippet(body);
            var message = string.IsNullOrEmpty(snippet)
                ? $"Azure DevOps {operationName} failed with HTTP {numericStatus} ({response.ReasonPhrase ?? statusCode.ToString()})."
                : $"Azure DevOps {operationName} failed with HTTP {numericStatus} ({response.ReasonPhrase ?? statusCode.ToString()}): {snippet}";

            throw new HttpRequestException(message, inner: null, statusCode);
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

        string? headerContinuationToken = null;
        if (response.Headers.TryGetValues(ContinuationTokenHeaderName, out var tokenValues))
        {
            headerContinuationToken = tokenValues.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return (default, headerContinuationToken);
        }

        var deserialized = JsonSerializer.Deserialize<TResponse>(body, JsonOptions);
        return (deserialized, headerContinuationToken);
    }

    private static (string? Id, string? DisplayName, string? UniqueName) ParseIdentityField(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return (null, null, null);
        }

        var value = element.Value;
        if (value.ValueKind == JsonValueKind.String)
        {
            var raw = value.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return (null, null, null);
            }

            // Handle legacy "Display Name <unique@domain>" string format.
            var ltIndex = raw.LastIndexOf('<');
            var gtIndex = raw.LastIndexOf('>');
            if (ltIndex >= 0 && gtIndex > ltIndex)
            {
                var displayName = raw[..ltIndex].Trim();
                var uniqueName = raw[(ltIndex + 1)..gtIndex].Trim();
                return (
                    null,
                    string.IsNullOrWhiteSpace(displayName) ? null : displayName,
                    string.IsNullOrWhiteSpace(uniqueName) ? null : uniqueName);
            }

            return (null, raw, null);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return (null, null, null);
        }

        string? id = null;
        string? displayNameVal = null;
        string? uniqueNameVal = null;

        foreach (var prop in value.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var str = prop.Value.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(str))
            {
                continue;
            }

            if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                id = str;
            }
            else if (prop.Name.Equals("displayName", StringComparison.OrdinalIgnoreCase))
            {
                displayNameVal = str;
            }
            else if (prop.Name.Equals("uniqueName", StringComparison.OrdinalIgnoreCase))
            {
                uniqueNameVal = str;
            }
        }

        return (id, displayNameVal, uniqueNameVal);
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
}
