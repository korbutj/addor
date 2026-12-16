using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeRetargetResponseParserTests
{
    private static readonly MentionNotification SampleNotification = new()
    {
        Id = "pr-comment-101",
        SourceKind = NotificationSourceKind.PullRequest,
        ItemId = 42,
        SourceLabel = "PR",
        Title = "Fix token refresh race",
        Project = "Addor",
        AuthorDisplayName = "Jane Doe",
        Snippet = "Please add a lock around token refresh.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_git/addor/pullrequest/42",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero)
    };

    private static readonly IReadOnlyList<RepositoryMapping> SampleMappings =
    [
        new RepositoryMapping
        {
            Name = "Addor",
            LocalPath = @"C:\repos\addor",
            Description = "Windows Azure DevOps notification tray app"
        },
        new RepositoryMapping
        {
            Name = "AuthService",
            LocalPath = @"C:\repos\auth-service",
            Description = "OAuth and token refresh backend"
        }
    ];

    [Fact]
    public void Parse_ValidJsonWithThinkBlockAndCodeFence_MatchesRepoCaseInsensitively()
    {
        const string raw = """
            <think>AuthService handles token refresh, let's pick it.</think>
            ```json
            {"repository":"authservice","prompt":"Inspect token refresh locking in PR #42 and add synchronization.","reasoning":"PR mentions token refresh."}
            ```
            """;

        var result = ClaudeRetargetResponseParser.Parse(raw, SampleNotification, SampleMappings);

        Assert.True(result.UsedAi);
        Assert.Null(result.FallbackReason);
        Assert.Equal("AuthService", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\repos\auth-service", result.SuggestedLocalPath);
        Assert.Equal("Inspect token refresh locking in PR #42 and add synchronization.", result.SuggestedPrompt);
        Assert.Equal("PR mentions token refresh.", result.Reasoning);
    }

    [Fact]
    public void Parse_UnknownOrNullRepo_ReturnsNullRepoAndKeepsPrompt()
    {
        const string raw = """{"repository":"non-existent-repo","prompt":"Check PR #42.","reasoning":"Guess"}""";

        var result = ClaudeRetargetResponseParser.Parse(raw, SampleNotification, SampleMappings);

        Assert.True(result.UsedAi);
        Assert.Null(result.SuggestedRepositoryName);
        Assert.Null(result.SuggestedLocalPath);
        Assert.Equal("Check PR #42.", result.SuggestedPrompt);
    }

    [Fact]
    public void Parse_EmptyMappings_ReturnsNullRepoAndAiPrompt()
    {
        const string raw = """{"repository":null,"prompt":"Investigate PR #42.","reasoning":"No repos configured."}""";

        var result = ClaudeRetargetResponseParser.Parse(raw, SampleNotification, []);

        Assert.True(result.UsedAi);
        Assert.Null(result.SuggestedRepositoryName);
        Assert.Null(result.SuggestedLocalPath);
        Assert.Equal("Investigate PR #42.", result.SuggestedPrompt);
    }

    [Fact]
    public void Parse_MissingPromptInJson_FallsBackToDeterministicPrompt()
    {
        const string raw = """{"repository":"Addor","prompt":"   ","reasoning":"Matched project."}""";

        var result = ClaudeRetargetResponseParser.Parse(raw, SampleNotification, SampleMappings);

        Assert.True(result.UsedAi);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Contains("PR #42", result.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Contains("Fix token refresh race", result.SuggestedPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_InvalidJson_ReturnsDeterministicFallback()
    {
        var result = ClaudeRetargetResponseParser.Parse("not json at all", SampleNotification, SampleMappings);

        Assert.False(result.UsedAi);
        Assert.False(string.IsNullOrWhiteSpace(result.FallbackReason));
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\repos\addor", result.SuggestedLocalPath);
        Assert.Contains("PR #42", result.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Null(result.SuggestedModelLevel);
    }

    [Theory]
    [InlineData("low", RetargetModelLevel.Low)]
    [InlineData("LOW", RetargetModelLevel.Low)]
    [InlineData("luna", RetargetModelLevel.Low)]
    [InlineData("haiku", RetargetModelLevel.Low)]
    [InlineData("mid", RetargetModelLevel.Mid)]
    [InlineData("medium", RetargetModelLevel.Mid)]
    [InlineData("terra", RetargetModelLevel.Mid)]
    [InlineData("sonnet", RetargetModelLevel.Mid)]
    [InlineData("high", RetargetModelLevel.High)]
    [InlineData("sol", RetargetModelLevel.High)]
    [InlineData("opus", RetargetModelLevel.High)]
    public void Parse_ValidModelLevel_MapsToExpectedTier(string rawLevel, RetargetModelLevel expected)
    {
        var raw = $$"""{"repository":"Addor","prompt":"Check PR #42.","modelLevel":"{{rawLevel}}","reasoning":"Matched."}""";

        var result = ClaudeRetargetResponseParser.Parse(raw, SampleNotification, SampleMappings);

        Assert.True(result.UsedAi);
        Assert.Equal(expected, result.SuggestedModelLevel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ultra")]
    public void Parse_MissingOrUnknownModelLevel_LeavesSuggestedModelLevelNull(string? rawLevel)
    {
        var raw = rawLevel is null
            ? """{"repository":"Addor","prompt":"Check PR #42.","reasoning":"Matched."}"""
            : $$"""{"repository":"Addor","prompt":"Check PR #42.","modelLevel":"{{rawLevel}}","reasoning":"Matched."}""";

        var result = ClaudeRetargetResponseParser.Parse(raw, SampleNotification, SampleMappings);

        Assert.True(result.UsedAi);
        Assert.Null(result.SuggestedModelLevel);
    }

    [Fact]
    public void Parse_BatchWithMissingPromptOrInvalidJson_UsesBatchFallbackPrompt()
    {
        var second = SampleNotification with
        {
            Id = "pr-comment-102",
            AuthorDisplayName = "John Smith",
            Priority = NotificationPriority.P2,
            Snippet = "Also add XML docs.",
            DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_git/addor/pullrequest/42?comment=102"
        };
        IReadOnlyList<MentionNotification> batch = [SampleNotification, second];

        var missingPrompt = ClaudeRetargetResponseParser.Parse(
            """{"repository":"AuthService","prompt":" ","modelLevel":"mid","reasoning":"Batch match."}""",
            batch,
            SampleMappings);

        Assert.True(missingPrompt.UsedAi);
        Assert.Equal("AuthService", missingPrompt.SuggestedRepositoryName);
        Assert.Equal(RetargetModelLevel.Mid, missingPrompt.SuggestedModelLevel);
        Assert.Contains("2 items", missingPrompt.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Contains("1. Jane Doe:", missingPrompt.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Contains("2. [P2] John Smith:", missingPrompt.SuggestedPrompt, StringComparison.Ordinal);

        var invalidJson = ClaudeRetargetResponseParser.Parse("not-json", batch, SampleMappings);
        Assert.False(invalidJson.UsedAi);
        Assert.Equal("Addor", invalidJson.SuggestedRepositoryName);
        Assert.Contains("2 items", invalidJson.SuggestedPrompt, StringComparison.Ordinal);
    }
}
