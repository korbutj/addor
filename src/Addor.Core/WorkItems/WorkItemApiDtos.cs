using System.Text.Json;
using System.Text.Json.Serialization;

namespace Addor.Core.WorkItems;

internal sealed record WiqlQueryRequest
{
    [JsonPropertyName("query")]
    public required string Query { get; init; }
}

internal sealed record WiqlQueryResponse
{
    [JsonPropertyName("workItems")]
    public List<WiqlWorkItemReferenceDto>? WorkItems { get; init; }
}

internal sealed record WiqlWorkItemReferenceDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }
}

internal sealed record WorkItemsBatchRequest
{
    [JsonPropertyName("ids")]
    public required IReadOnlyList<int> Ids { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyList<string> Fields { get; init; }

    [JsonPropertyName("errorPolicy")]
    public required string ErrorPolicy { get; init; }
}

internal sealed record WorkItemsBatchResponse
{
    [JsonPropertyName("count")]
    public int Count { get; init; }

    [JsonPropertyName("value")]
    public List<WorkItemDto>? Value { get; init; }
}

internal sealed record WorkItemDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("rev")]
    public int? Rev { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("fields")]
    public WorkItemFieldsDto? Fields { get; init; }

    [JsonPropertyName("_links")]
    public WorkItemLinksDto? Links { get; init; }
}

internal sealed record WorkItemFieldsDto
{
    [JsonPropertyName("System.Id")]
    public int? SystemId { get; init; }

    [JsonPropertyName("System.Rev")]
    public int? Rev { get; init; }

    [JsonPropertyName("System.Title")]
    public string? Title { get; init; }

    [JsonPropertyName("System.WorkItemType")]
    public string? WorkItemType { get; init; }

    [JsonPropertyName("System.TeamProject")]
    public string? TeamProject { get; init; }

    [JsonPropertyName("System.AssignedTo")]
    public JsonElement? AssignedTo { get; init; }

    [JsonPropertyName("System.ChangedBy")]
    public JsonElement? ChangedBy { get; init; }

    [JsonPropertyName("System.ChangedDate")]
    public DateTimeOffset? ChangedDate { get; init; }

    [JsonPropertyName("System.State")]
    public string? State { get; init; }
}

internal sealed record WorkItemLinksDto
{
    [JsonPropertyName("html")]
    public WorkItemLinkHrefDto? Html { get; init; }
}

internal sealed record WorkItemLinkHrefDto
{
    [JsonPropertyName("href")]
    public string? Href { get; init; }
}

internal sealed record WorkItemCommentsResponse
{
    [JsonPropertyName("totalCount")]
    public int TotalCount { get; init; }

    [JsonPropertyName("count")]
    public int Count { get; init; }

    [JsonPropertyName("comments")]
    public List<WorkItemCommentDto>? Comments { get; init; }

    [JsonPropertyName("continuationToken")]
    public string? ContinuationToken { get; init; }

    [JsonPropertyName("nextPage")]
    public string? NextPage { get; init; }
}

internal sealed record WorkItemCommentDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("workItemId")]
    public int? WorkItemId { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("renderedText")]
    public string? RenderedText { get; init; }

    [JsonPropertyName("createdBy")]
    public WorkItemCommentAuthorDto? CreatedBy { get; init; }

    [JsonPropertyName("createdDate")]
    public DateTimeOffset? CreatedDate { get; init; }

    [JsonPropertyName("modifiedDate")]
    public DateTimeOffset? ModifiedDate { get; init; }

    [JsonPropertyName("isDeleted")]
    public bool IsDeleted { get; init; }

    [JsonPropertyName("mentions")]
    public List<WorkItemCommentMentionDto>? Mentions { get; init; }
}

internal sealed record WorkItemCommentAuthorDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("uniqueName")]
    public string? UniqueName { get; init; }
}

internal sealed record WorkItemCommentMentionDto
{
    [JsonPropertyName("targetId")]
    public string? TargetId { get; init; }

    [JsonPropertyName("artifactId")]
    public string? ArtifactId { get; init; }

    [JsonPropertyName("artifactType")]
    public string? ArtifactType { get; init; }

    [JsonPropertyName("commentId")]
    public int? CommentId { get; init; }
}
