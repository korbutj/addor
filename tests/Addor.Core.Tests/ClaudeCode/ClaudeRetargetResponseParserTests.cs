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
    }
}
