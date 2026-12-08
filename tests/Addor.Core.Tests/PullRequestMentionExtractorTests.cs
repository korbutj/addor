using Addor.Core.PullRequests;
using Xunit;

namespace Addor.Core.Tests;

public sealed class PullRequestMentionExtractorTests
{
    private static readonly Guid CurrentUserId = Guid.Parse("a1b2c3d4-e5f6-4789-abcd-ef0123456789");
    private static readonly Guid OtherUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid ThirdUserId = Guid.Parse("99999999-8888-7777-6666-555555555555");

    private readonly PullRequestMentionExtractor _extractor = new();

    [Theory]
    [InlineData("Please take a look @<a1b2c3d4-e5f6-4789-abcd-ef0123456789>")]
    [InlineData("Please take a look @<A1B2C3D4-E5F6-4789-ABCD-EF0123456789>")]
    [InlineData("Please take a look @<A1b2C3d4-e5F6-4789-AbCd-ef0123456789>")]
    [InlineData("Please take a look @<a1b2c3d4e5f64789abcdef0123456789>")]
    [InlineData("Please take a look @<A1B2C3D4E5F64789ABCDEF0123456789>")]
    [InlineData("Please take a look @&lt;a1b2c3d4-e5f6-4789-abcd-ef0123456789&gt;")]
    [InlineData("Please take a look @&lt;A1B2C3D4E5F64789ABCDEF0123456789&gt;")]
    public void ContainsUserMention_MatchesMarkdownAndHtmlEncodedGuidFormats(string content)
    {
        Assert.True(_extractor.ContainsUserMention(content, CurrentUserId));
    }

    [Theory]
    [InlineData("""<div>Hi <a href="#" data-vss-mention="version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789">@Current User</a></div>""")]
    [InlineData("""<div>Hi <a href="#" data-vss-mention='version:2.0,A1B2C3D4-E5F6-4789-ABCD-EF0123456789'>@Current User</a></div>""")]
    [InlineData("""<a data-vss-mention="a1b2c3d4-e5f6-4789-abcd-ef0123456789">@User</a>""")]
    [InlineData("""<a data-vss-mention='a1b2c3d4e5f64789abcdef0123456789'>@User</a>""")]
    [InlineData("""<a DATA-VSS-MENTION="version:2.0,11111111-2222-3333-4444-555555555555,a1b2c3d4-e5f6-4789-abcd-ef0123456789">@Users</a>""")]
    public void ContainsUserMention_MatchesHtmlDataVssMentionAttributes(string content)
    {
        Assert.True(_extractor.ContainsUserMention(content, CurrentUserId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Plain text comment with email user@contoso.com and no mentions.")]
    [InlineData("Mentioning someone else @<11111111-2222-3333-4444-555555555555>")]
    [InlineData("""<a data-vss-mention="version:2.0,11111111-2222-3333-4444-555555555555">@Other</a>""")]
    [InlineData("Invalid guid @<not-a-valid-guid>")]
    [InlineData("""<a x-data-vss-mention="a1b2c3d4-e5f6-4789-abcd-ef0123456789">not a vss mention</a>""")]
    public void ContainsUserMention_ReturnsFalseForNonMatchingOrPlainContent(string? content)
    {
        Assert.False(_extractor.ContainsUserMention(content, CurrentUserId));
    }

    [Fact]
    public void ContainsUserMention_ReturnsFalseWhenCurrentUserIdIsEmpty()
    {
        Assert.False(_extractor.ContainsUserMention("@<00000000-0000-0000-0000-000000000000>", Guid.Empty));
    }

    [Fact]
    public void ExtractMentions_MultiMentionCommentAndDuplicateEntries_EmitsSingleMention()
    {
        var pr = CreatePullRequest();
        var publishedAt = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);

        var comment = new PullRequestComment
        {
            Id = 55,
            ThreadId = 12,
            Content = $"""
                <p>CC @&lt;{CurrentUserId:D}&gt;, @<{OtherUserId:D}>, and
                <a data-vss-mention="version:2.0,{CurrentUserId:B}">@Current</a></p>
                """,
            CommentType = "text",
            AuthorId = OtherUserId.ToString("D"),
            AuthorDisplayName = "  Grace Hopper  ",
            AuthorUniqueName = "  grace@contoso.com  ",
            PublishedDate = publishedAt
        };

        var thread = new PullRequestThread
        {
            Id = 12,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            Comments = [comment, comment]
        };

        var duplicateThread = new PullRequestThread
        {
            Id = 12,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            Comments = [comment]
        };

        var results = _extractor.ExtractMentions(
            pr,
            [thread, duplicateThread],
            CurrentUserId,
            "https://dev.azure.com/contoso/");

        var mention = Assert.Single(results);
        Assert.Equal("pr:repo-guid-1:42:thread:12:comment:55", mention.MentionKey);
        Assert.Equal(42, mention.PullRequestId);
        Assert.Equal("repo-guid-1", mention.RepositoryId);
        Assert.Equal("Core Service", mention.RepositoryName);
        Assert.Equal("Platform Team", mention.ProjectName);
        Assert.Equal("Fix race condition in poller", mention.PullRequestTitle);
        Assert.Equal(12, mention.ThreadId);
        Assert.Equal(55, mention.CommentId);
        Assert.Equal("Grace Hopper", mention.AuthorDisplayName);
        Assert.Equal("grace@contoso.com", mention.AuthorUniqueName);
        Assert.Equal(publishedAt, mention.CommentTimestamp);
        Assert.Equal("https://dev.azure.com/contoso/Platform%20Team/_git/Core%20Service/pullrequest/42?discussionId=12", mention.DeepLinkUrl);
        Assert.Equal("CC @mention, @mention, and @Current", mention.Snippet);
    }

    [Fact]
    public void ExtractMentions_ExcludesNonActionableAndFilteredComments()
    {
        var pr = CreatePullRequest();

        var threads = new PullRequestThread?[]
        {
            null,
            new PullRequestThread
            {
                Id = 0,
                PullRequestId = pr.PullRequestId,
                RepositoryId = pr.RepositoryId,
                Comments = [CreateTextComment(1, 0, OtherUserId, $"@<{CurrentUserId}>")]
            },
            new PullRequestThread
            {
                Id = 10,
                PullRequestId = pr.PullRequestId,
                RepositoryId = pr.RepositoryId,
                IsDeleted = true,
                Comments = [CreateTextComment(2, 10, OtherUserId, $"@<{CurrentUserId}>")]
            },
            new PullRequestThread
            {
                Id = 11,
                PullRequestId = pr.PullRequestId,
                RepositoryId = pr.RepositoryId,
                Comments =
                [
                    null!,
                    CreateTextComment(0, 11, OtherUserId, $"@<{CurrentUserId}>"),
                    CreateTextComment(3, 11, OtherUserId, $"@<{CurrentUserId}>") with { IsDeleted = true },
                    CreateTextComment(5, 11, OtherUserId, $"System @<{CurrentUserId}>") with { CommentType = "system" },
                    CreateTextComment(6, 11, OtherUserId, $"Code change @<{CurrentUserId}>") with { CommentType = "codeChange" },
                    CreateTextComment(7, 11, OtherUserId, $"Unknown @<{CurrentUserId}>") with { CommentType = "unknown" },
                    CreateTextComment(8, 11, OtherUserId, $"Empty type @<{CurrentUserId}>") with { CommentType = "" },
                    CreateTextComment(9, 11, OtherUserId, $"Other user @<{ThirdUserId}>"),
                    CreateTextComment(10, 11, OtherUserId, $"Valid mention @<{CurrentUserId}>") with { CommentType = "TEXT" }
                ]
            }
        };

        var results = _extractor.ExtractMentions(
            pr,
            threads!,
            CurrentUserId,
            "https://dev.azure.com/contoso");

        var mention = Assert.Single(results);
        Assert.Equal(10, mention.CommentId);
        Assert.Equal(11, mention.ThreadId);
    }

    [Fact]
    public void ExtractMentions_IncludesSelfMention()
    {
        var pr = CreatePullRequest();
        var thread = new PullRequestThread
        {
            Id = 20,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            Comments =
            [
                CreateTextComment(1, 20, CurrentUserId, $"Reminder for @<{CurrentUserId}>")
            ]
        };

        var included = _extractor.ExtractMentions(pr, [thread], CurrentUserId, "https://dev.azure.com/contoso");
        var mention = Assert.Single(included);
        Assert.Equal("Reminder for @mention", mention.Snippet);
    }

    [Fact]
    public void ExtractMentions_SanitizesHtmlDecodesEntitiesPreservesMarkdownMentionAndTruncates()
    {
        var pr = CreatePullRequest();
        var content = $"""
            <div>Hey @&lt;{CurrentUserId}&gt;, please check &amp; verify &quot;auth&quot;
            before merging.<br/>This trailing explanation is intentionally long to trigger truncation.</div>
            """;

        var thread = new PullRequestThread
        {
            Id = 3,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            Comments = [CreateTextComment(7, 3, OtherUserId, content)]
        };

        var fullResults = _extractor.ExtractMentions(
            pr,
            [thread],
            CurrentUserId,
            "https://dev.azure.com/contoso",
            maxSnippetLength: 200);

        var fullMention = Assert.Single(fullResults);
        Assert.Equal(
            "Hey @mention, please check & verify \"auth\" before merging. This trailing explanation is intentionally long to trigger truncation.",
            fullMention.Snippet);

        var truncatedResults = _extractor.ExtractMentions(
            pr,
            [thread],
            CurrentUserId,
            "https://dev.azure.com/contoso",
            maxSnippetLength: 45);

        var truncatedMention = Assert.Single(truncatedResults);
        Assert.EndsWith("...", truncatedMention.Snippet, StringComparison.Ordinal);
        Assert.True(truncatedMention.Snippet.Length <= 45);
        Assert.StartsWith("Hey @mention, please check & verify", truncatedMention.Snippet, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatPullRequestDeepLink_EscapesSpecialCharactersAndHandlesMissingProjectOrRepoName()
    {
        var prWithSpaces = new PullRequestInfo
        {
            PullRequestId = 108,
            RepositoryId = "repo-id-fallback",
            RepositoryName = "My Repo & Tools",
            ProjectName = "Team A / Alpha",
            Title = "Title"
        };

        var withDiscussion = PullRequestMentionExtractor.FormatPullRequestDeepLink(
            "contoso",
            prWithSpaces,
            discussionId: 99);

        Assert.Equal(
            "https://dev.azure.com/contoso/Team%20A%20%2F%20Alpha/_git/My%20Repo%20%26%20Tools/pullrequest/108?discussionId=99",
            withDiscussion);

        var withoutDiscussion = PullRequestMentionExtractor.FormatPullRequestDeepLink(
            "https://dev.azure.com/contoso/",
            prWithSpaces);

        Assert.Equal(
            "https://dev.azure.com/contoso/Team%20A%20%2F%20Alpha/_git/My%20Repo%20%26%20Tools/pullrequest/108",
            withoutDiscussion);

        var prWithoutProjectOrRepoName = new PullRequestInfo
        {
            PullRequestId = 7,
            RepositoryId = "repo guid/1",
            RepositoryName = "",
            ProjectName = ""
        };

        var fallbackUrl = PullRequestMentionExtractor.FormatPullRequestDeepLink(
            "https://dev.azure.com/contoso",
            prWithoutProjectOrRepoName,
            discussionId: 5);

        Assert.Equal(
            "https://dev.azure.com/contoso/_git/repo%20guid%2F1/pullrequest/7?discussionId=5",
            fallbackUrl);
    }

    [Fact]
    public void ExtractMentions_DefaultsAuthorDisplayNameToUnknownAndNormalizesTimestampFallback()
    {
        var pr = CreatePullRequest();
        var updatedAt = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);

        var thread = new PullRequestThread
        {
            Id = 4,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            Comments =
            [
                new PullRequestComment
                {
                    Id = 2,
                    ThreadId = 4,
                    Content = $"Ping @<{CurrentUserId}>",
                    CommentType = "text",
                    AuthorId = OtherUserId.ToString(),
                    AuthorDisplayName = "   ",
                    AuthorUniqueName = "  ",
                    PublishedDate = DateTimeOffset.MinValue,
                    LastUpdatedDate = updatedAt
                }
            ]
        };

        var results = _extractor.ExtractMentions(pr, [thread], CurrentUserId, "https://dev.azure.com/contoso");

        var mention = Assert.Single(results);
        Assert.Equal("Unknown", mention.AuthorDisplayName);
        Assert.Null(mention.AuthorUniqueName);
        Assert.Equal(updatedAt, mention.CommentTimestamp);
    }

    [Fact]
    public void FormatCommentFullMessage_AndExtractMentions_PreservesNewlinesAndSanitizesMarkdownMentions()
    {
        var pr = CreatePullRequest();
        var content = $"@<{CurrentUserId:D}>\r\n\r\nPlease review:\r\n- item 1\r\n- item 2 with @&lt;{OtherUserId:D}&gt;\r\n\r\n\r\nThanks &amp; regards!";

        var thread = new PullRequestThread
        {
            Id = 88,
            PullRequestId = pr.PullRequestId,
            RepositoryId = pr.RepositoryId,
            Comments = [CreateTextComment(15, 88, OtherUserId, content)]
        };

        var results = _extractor.ExtractMentions(pr, [thread], CurrentUserId, "https://dev.azure.com/contoso");
        var mention = Assert.Single(results);

        const string expectedFull = "@mention\n\nPlease review:\n- item 1\n- item 2 with @mention\n\nThanks & regards!";
        Assert.Equal(expectedFull, mention.FullMessage);
        Assert.Equal(expectedFull, PullRequestMentionExtractor.FormatCommentFullMessage(content));

        var truncated = PullRequestMentionExtractor.FormatCommentFullMessage(content, maxLength: 20);
        Assert.True(truncated.Length <= 20);
        Assert.EndsWith("...", truncated, StringComparison.Ordinal);

        Assert.Equal(string.Empty, PullRequestMentionExtractor.FormatCommentFullMessage("   "));
        Assert.Throws<ArgumentOutOfRangeException>(() => PullRequestMentionExtractor.FormatCommentFullMessage(content, 0));
    }

    [Fact]
    public void CreateMentionKey_FormatsDeterministicKeyAndValidatesArguments()
    {
        var key = PullRequestMention.CreateMentionKey("  repo-123  ", 42, 7, 9);
        Assert.Equal("pr:repo-123:42:thread:7:comment:9", key);

        Assert.ThrowsAny<ArgumentException>(() => PullRequestMention.CreateMentionKey(" ", 42, 7, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => PullRequestMention.CreateMentionKey("repo", 0, 7, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => PullRequestMention.CreateMentionKey("repo", 42, 0, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => PullRequestMention.CreateMentionKey("repo", 42, 7, -1));
    }

    private static PullRequestInfo CreatePullRequest() => new()
    {
        PullRequestId = 42,
        RepositoryId = "repo-guid-1",
        RepositoryName = "Core Service",
        ProjectName = "Platform Team",
        Title = "Fix race condition in poller"
    };

    private static PullRequestComment CreateTextComment(
        int id,
        int threadId,
        Guid authorId,
        string content) => new()
    {
        Id = id,
        ThreadId = threadId,
        Content = content,
        CommentType = "text",
        AuthorId = authorId.ToString("D"),
        AuthorDisplayName = "Reviewer",
        AuthorUniqueName = "reviewer@contoso.com",
        PublishedDate = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)
    };
}
