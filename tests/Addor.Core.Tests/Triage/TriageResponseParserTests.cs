using Addor.Core.Notifications;
using Addor.Core.Triage;
using Xunit;

namespace Addor.Core.Tests.Triage;

public sealed class TriageResponseParserTests
{
    [Theory]
    [InlineData("AI", NotificationTriageCategory.Ai)]
    [InlineData("ai", NotificationTriageCategory.Ai)]
    [InlineData("Ai", NotificationTriageCategory.Ai)]
    [InlineData("aI", NotificationTriageCategory.Ai)]
    [InlineData("H00man", NotificationTriageCategory.H00man)]
    [InlineData("h00man", NotificationTriageCategory.H00man)]
    [InlineData("H00MAN", NotificationTriageCategory.H00man)]
    [InlineData("h00MAN", NotificationTriageCategory.H00man)]
    public void Parse_ExactLabels_AreCaseInsensitive(string input, NotificationTriageCategory expected)
    {
        var actual = TriageResponseParser.Parse(input);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("  AI  ", NotificationTriageCategory.Ai)]
    [InlineData("\t\r\nH00man\r\n\t", NotificationTriageCategory.H00man)]
    [InlineData("\"AI\"", NotificationTriageCategory.Ai)]
    [InlineData("'H00man'", NotificationTriageCategory.H00man)]
    [InlineData("`AI`", NotificationTriageCategory.Ai)]
    [InlineData("`H00man`", NotificationTriageCategory.H00man)]
    [InlineData("**AI**", NotificationTriageCategory.Ai)]
    [InlineData("__H00man__", NotificationTriageCategory.H00man)]
    [InlineData("AI.", NotificationTriageCategory.Ai)]
    [InlineData("H00man!", NotificationTriageCategory.H00man)]
    [InlineData("AI:", NotificationTriageCategory.Ai)]
    [InlineData("H00man,", NotificationTriageCategory.H00man)]
    [InlineData("AI;", NotificationTriageCategory.Ai)]
    [InlineData("  \"**AI**.\"  ", NotificationTriageCategory.Ai)]
    [InlineData("  `H00man!`  ", NotificationTriageCategory.H00man)]
    public void Parse_WrappersAndTrailingPunctuation_StripCleanly(string input, NotificationTriageCategory expected)
    {
        var actual = TriageResponseParser.Parse(input);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("<think>Simple formatting fix.</think>AI", NotificationTriageCategory.Ai)]
    [InlineData("<think>Needs product decision.</think>\nH00man", NotificationTriageCategory.H00man)]
    [InlineData("<think>\nLine 1 reasoning.\nLine 2 reasoning.\n</think>\r\n**AI**.", NotificationTriageCategory.Ai)]
    [InlineData("<THINK>Case insensitive tag.</THINK>\nH00man!", NotificationTriageCategory.H00man)]
    [InlineData("<think>First thought</think>\n<think>Second thought</think>\n`AI`", NotificationTriageCategory.Ai)]
    [InlineData("<think>Could be AI, actually needs human review.</think>\nH00man", NotificationTriageCategory.H00man)]
    [InlineData("<think>Thought it was H00man, wait no it is a typo fix so AI.</think>\nAI", NotificationTriageCategory.Ai)]
    public void Parse_ClosedThinkBlocks_StripBeforeParsing(string input, NotificationTriageCategory expected)
    {
        var actual = TriageResponseParser.Parse(input);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("<think>AI")]
    [InlineData("<think>\nStill thinking about AI")]
    [InlineData("<THINK attr=\"1\">AI")]
    public void Parse_UnclosedThinkBlock_ReturnsFallback(string input)
    {
        var defaultFallback = TriageResponseParser.Parse(input);
        var customFallback = TriageResponseParser.Parse(input, NotificationTriageCategory.Unknown);

        Assert.Equal(NotificationTriageCategory.H00man, defaultFallback);
        Assert.Equal(NotificationTriageCategory.Unknown, customFallback);
    }

    [Theory]
    [InlineData("Let me classify this carefully.\nAI", NotificationTriageCategory.Ai)]
    [InlineData("Classification result:\n**H00man**.", NotificationTriageCategory.H00man)]
    [InlineData("Short mechanical fix.\r\n\r\n`AI`\r\n", NotificationTriageCategory.Ai)]
    public void Parse_MultiLineWithUnambiguousFinalLine_SelectsFinalLine(string input, NotificationTriageCategory expected)
    {
        var actual = TriageResponseParser.Parse(input);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Could be AI or H00man\nAI")]
    [InlineData("Maybe H00man or maybe AI\nH00man")]
    [InlineData("AI or H00man")]
    [InlineData("First line mentions H00man.\nSecond line says AI.")]
    public void Parse_AmbiguousOutputMentioningBothLabelsOutsideThink_ReturnsFallback(string input)
    {
        var defaultFallback = TriageResponseParser.Parse(input);
        var customFallback = TriageResponseParser.Parse(input, NotificationTriageCategory.Unknown);

        Assert.Equal(NotificationTriageCategory.H00man, defaultFallback);
        Assert.Equal(NotificationTriageCategory.Unknown, customFallback);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    [InlineData("<think>AI</think>")]
    [InlineData("<think>AI</think>\n   \t  ")]
    [InlineData("Human")]
    [InlineData("Robot")]
    [InlineData("I think this should be handled by someone else.")]
    [InlineData("{\"category\": \"AI\"}")]
    [InlineData("Line 1\nUnknown category")]
    public void Parse_EmptyOrUnparseableOutput_ReturnsFallback(string? input)
    {
        var defaultFallback = TriageResponseParser.Parse(input);
        var aiFallback = TriageResponseParser.Parse(input, NotificationTriageCategory.Ai);
        var unknownFallback = TriageResponseParser.Parse(input, NotificationTriageCategory.Unknown);

        Assert.Equal(NotificationTriageCategory.H00man, defaultFallback);
        Assert.Equal(NotificationTriageCategory.Ai, aiFallback);
        Assert.Equal(NotificationTriageCategory.Unknown, unknownFallback);
    }
}
