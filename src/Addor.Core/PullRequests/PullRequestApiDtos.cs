using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Addor.Core.PullRequests;

internal sealed record PullRequestListResponse
{
    [JsonPropertyName("value")]
    public List<PullRequestDto>? Value { get; init; }

    [JsonPropertyName("count")]
    public int Count { get; init; }
}

internal sealed record PullRequestDto
{
    [JsonPropertyName("pullRequestId")]
    public int PullRequestId { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("status")]
    [JsonConverter(typeof(PullRequestStatusJsonConverter))]
    public string? Status { get; init; }

    [JsonPropertyName("creationDate")]
    public DateTimeOffset? CreationDate { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("sourceRefName")]
    public string? SourceRefName { get; init; }

    [JsonPropertyName("repository")]
    public PullRequestRepositoryDto? Repository { get; init; }

    [JsonPropertyName("createdBy")]
    public PullRequestIdentityDto? CreatedBy { get; init; }

    [JsonPropertyName("reviewers")]
    public List<PullRequestReviewerDto>? Reviewers { get; init; }
}

internal sealed record PullRequestRepositoryDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("webUrl")]
    public string? WebUrl { get; init; }

    [JsonPropertyName("project")]
    public PullRequestProjectDto? Project { get; init; }
}

internal sealed record PullRequestProjectDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

internal sealed record PullRequestIdentityDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("uniqueName")]
    public string? UniqueName { get; init; }
}

internal sealed record PullRequestReviewerDto
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("uniqueName")]
    public string? UniqueName { get; init; }

    [JsonPropertyName("vote")]
    public int Vote { get; init; }

    [JsonPropertyName("isRequired")]
    public bool IsRequired { get; init; }

    [JsonPropertyName("isContainer")]
    public bool IsContainer { get; init; }
}

internal sealed record PullRequestThreadListResponse
{
    [JsonPropertyName("value")]
    public List<PullRequestThreadDto>? Value { get; init; }

    [JsonPropertyName("count")]
    public int Count { get; init; }
}

internal sealed record PullRequestThreadDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("publishedDate")]
    public DateTimeOffset? PublishedDate { get; init; }

    [JsonPropertyName("lastUpdatedDate")]
    public DateTimeOffset? LastUpdatedDate { get; init; }

    [JsonPropertyName("status")]
    [JsonConverter(typeof(CommentThreadStatusJsonConverter))]
    public string? Status { get; init; }

    [JsonPropertyName("isDeleted")]
    public bool IsDeleted { get; init; }

    [JsonPropertyName("comments")]
    public List<PullRequestCommentDto>? Comments { get; init; }
}

internal sealed record PullRequestCommentDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("parentCommentId")]
    public int? ParentCommentId { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }

    [JsonPropertyName("publishedDate")]
    public DateTimeOffset? PublishedDate { get; init; }

    [JsonPropertyName("lastUpdatedDate")]
    public DateTimeOffset? LastUpdatedDate { get; init; }

    [JsonPropertyName("lastContentUpdatedDate")]
    public DateTimeOffset? LastContentUpdatedDate { get; init; }

    [JsonPropertyName("commentType")]
    [JsonConverter(typeof(CommentTypeJsonConverter))]
    public string? CommentType { get; init; }

    [JsonPropertyName("isDeleted")]
    public bool IsDeleted { get; init; }

    [JsonPropertyName("author")]
    public PullRequestIdentityDto? Author { get; init; }
}

internal abstract class StringOrIntEnumJsonConverter : JsonConverter<string?>
{
    protected abstract IReadOnlyDictionary<int, string> NumericMap { get; }

    protected abstract IReadOnlyDictionary<string, string> CanonicalStringMap { get; }

    public sealed override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;

            case JsonTokenType.String:
            {
                var raw = reader.GetString();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return null;
                }

                var trimmed = raw.Trim();
                if (CanonicalStringMap.TryGetValue(trimmed, out var canonical))
                {
                    return canonical;
                }

                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt) &&
                    NumericMap.TryGetValue(parsedInt, out var mappedFromIntString))
                {
                    return mappedFromIntString;
                }

                return trimmed;
            }

            case JsonTokenType.Number:
            {
                if (reader.TryGetInt32(out var value))
                {
                    return NumericMap.TryGetValue(value, out var mapped)
                        ? mapped
                        : value.ToString(CultureInfo.InvariantCulture);
                }

                throw new JsonException($"Expected an integer value for {typeToConvert.Name}.");
            }

            default:
                throw new JsonException($"Unexpected JSON token '{reader.TokenType}' when reading {typeToConvert.Name}.");
        }
    }

    public sealed override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}

internal sealed class CommentTypeJsonConverter : StringOrIntEnumJsonConverter
{
    private static readonly IReadOnlyDictionary<int, string> NumericValues = new Dictionary<int, string>
    {
        [0] = "unknown",
        [1] = "text",
        [2] = "codeChange",
        [3] = "system"
    };

    private static readonly IReadOnlyDictionary<string, string> StringValues =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unknown"] = "unknown",
            ["text"] = "text",
            ["codeChange"] = "codeChange",
            ["system"] = "system"
        };

    protected override IReadOnlyDictionary<int, string> NumericMap => NumericValues;

    protected override IReadOnlyDictionary<string, string> CanonicalStringMap => StringValues;
}

internal sealed class CommentThreadStatusJsonConverter : StringOrIntEnumJsonConverter
{
    private static readonly IReadOnlyDictionary<int, string> NumericValues = new Dictionary<int, string>
    {
        [0] = "unknown",
        [1] = "active",
        [2] = "fixed",
        [3] = "wontFix",
        [4] = "closed",
        [5] = "byDesign",
        [6] = "pending"
    };

    private static readonly IReadOnlyDictionary<string, string> StringValues =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unknown"] = "unknown",
            ["active"] = "active",
            ["fixed"] = "fixed",
            ["wontFix"] = "wontFix",
            ["closed"] = "closed",
            ["byDesign"] = "byDesign",
            ["pending"] = "pending"
        };

    protected override IReadOnlyDictionary<int, string> NumericMap => NumericValues;

    protected override IReadOnlyDictionary<string, string> CanonicalStringMap => StringValues;
}

internal sealed class PullRequestStatusJsonConverter : StringOrIntEnumJsonConverter
{
    private static readonly IReadOnlyDictionary<int, string> NumericValues = new Dictionary<int, string>
    {
        [0] = "notSet",
        [1] = "active",
        [2] = "abandoned",
        [3] = "completed",
        [4] = "all"
    };

    private static readonly IReadOnlyDictionary<string, string> StringValues =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["notSet"] = "notSet",
            ["active"] = "active",
            ["abandoned"] = "abandoned",
            ["completed"] = "completed",
            ["all"] = "all"
        };

    protected override IReadOnlyDictionary<int, string> NumericMap => NumericValues;

    protected override IReadOnlyDictionary<string, string> CanonicalStringMap => StringValues;
}
