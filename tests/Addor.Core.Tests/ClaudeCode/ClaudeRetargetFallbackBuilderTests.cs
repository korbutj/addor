using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeRetargetFallbackBuilderTests
{
    private static readonly IReadOnlyList<RepositoryMapping> SampleMappings =
    [
        new RepositoryMapping
        {
            Name = "Addor",
            LocalPath = @"C:\repos\addor",
            Description = "Tray app"
        }
    ];

    [Fact]
    public void BuildPrompt_SingleItemBatch_DelegatesToSingleItemFormat()
    {
        var item = CreateNotification("c1", "Alice", NotificationPriority.P2, "Fix typo in README", "https://dev.azure.com/org/Addor/_git/addor/pullrequest/42?comment=1");

        var singlePrompt = ClaudeRetargetFallbackBuilder.BuildPrompt(item);
        var batchPrompt = ClaudeRetargetFallbackBuilder.BuildPrompt([item]);

        Assert.Equal(singlePrompt, batchPrompt);
    }

    [Fact]
    public void BuildPrompt_MultiItemBatch_FormatsNumberedChecklistWithPriorityLabelsAndUrls()
    {
        var items = new[]
        {
            CreateNotification("c1", "Alice", NotificationPriority.P2, "Fix null check in TokenCache.", "https://dev.azure.com/org/Addor/_git/addor/pullrequest/42?comment=1"),
            CreateNotification("c2", "Bob", NotificationPriority.Unknown, "Rename helper to RefreshAsync.", "https://dev.azure.com/org/Addor/_git/addor/pullrequest/42?comment=2", useSnippetOnly: true),
            CreateNotification("c3", "Carol", NotificationPriority.P1, "Add unit test for expiry.", "")
        };

        var prompt = ClaudeRetargetFallbackBuilder.BuildPrompt(items);

        Assert.Contains("3 items", prompt, StringComparison.Ordinal);
        Assert.Contains("PR #42: Refactor token cache", prompt, StringComparison.Ordinal);
        Assert.Contains("Project: Addor", prompt, StringComparison.Ordinal);
        Assert.Contains("1. [P2] Alice: Fix null check in TokenCache.", prompt, StringComparison.Ordinal);
        Assert.Contains("   URL: https://dev.azure.com/org/Addor/_git/addor/pullrequest/42?comment=1", prompt, StringComparison.Ordinal);
        Assert.Contains("2. Bob: Rename helper to RefreshAsync.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("[Unknown]", prompt, StringComparison.Ordinal);
        Assert.Contains("   URL: https://dev.azure.com/org/Addor/_git/addor/pullrequest/42?comment=2", prompt, StringComparison.Ordinal);
        Assert.Contains("3. [P1] Carol: Add unit test for expiry.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFallback_MultiItemBatch_MatchesProjectAndReturnsFallbackSuggestion()
    {
        var items = new[]
        {
            CreateNotification("c1", "Alice", NotificationPriority.P2, "First comment", "https://example.test/1", project: ""),
            CreateNotification("c2", "Bob", NotificationPriority.P3, "Second comment", "https://example.test/2", project: "Addor")
        };

        var result = ClaudeRetargetFallbackBuilder.BuildFallback(items, SampleMappings, "AI disabled");

        Assert.False(result.UsedAi);
        Assert.Equal("AI disabled", result.FallbackReason);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\repos\addor", result.SuggestedLocalPath);
        Assert.Null(result.SuggestedModelLevel);
        Assert.Contains("1. [P2] Alice: First comment", result.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Contains("2. [P3] Bob: Second comment", result.SuggestedPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPromptAndFallback_EmptyBatch_ThrowArgumentException()
    {
        Assert.Throws<ArgumentException>(() => ClaudeRetargetFallbackBuilder.BuildPrompt(Array.Empty<MentionNotification>()));
        Assert.Throws<ArgumentException>(() => ClaudeRetargetFallbackBuilder.BuildFallback(
            Array.Empty<MentionNotification>(),
            SampleMappings,
            "reason"));
    }

    private static MentionNotification CreateNotification(
        string id,
        string author,
        NotificationPriority priority,
        string text,
        string url,
        string project = "Addor",
        bool useSnippetOnly = false) => new()
        {
            Id = id,
            SourceKind = NotificationSourceKind.PullRequest,
            ItemId = 42,
            SourceLabel = "PR",
            Title = "Refactor token cache",
            Project = project,
            AuthorDisplayName = author,
            Priority = priority,
            Snippet = text,
            FullMessage = useSnippetOnly ? null : text,
            DeepLinkUrl = url,
            MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero)
        };
}
