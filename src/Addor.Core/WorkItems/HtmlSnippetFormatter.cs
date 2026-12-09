using System.Net;
using System.Text.RegularExpressions;

namespace Addor.Core.WorkItems;

/// <summary>
/// Converts HTML-formatted Azure DevOps comment bodies into normalized, bounded plain-text snippets
/// and multiline plain-text messages.
/// </summary>
public static partial class HtmlSnippetFormatter
{
    public const int DefaultMaxSnippetLength = 200;
    public const int DefaultMaxFullMessageLength = int.MaxValue;

    /// <summary>
    /// Strips HTML tags, decodes HTML entities, collapses whitespace, and truncates to <paramref name="maxLength"/>.
    /// </summary>
    public static string FormatSnippet(string? htmlOrText, int maxLength = DefaultMaxSnippetLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);

        if (string.IsNullOrWhiteSpace(htmlOrText))
        {
            return string.Empty;
        }

        var withoutScriptsAndStyles = ScriptAndStyleRegex().Replace(htmlOrText, " ");
        var withBlockSpacing = BlockBreakTagRegex().Replace(withoutScriptsAndStyles, " ");
        var withoutTags = HtmlTagRegex().Replace(withBlockSpacing, string.Empty);
        var decoded = WebUtility.HtmlDecode(withoutTags);
        var normalized = WhitespaceRegex().Replace(decoded, " ").Trim();

        return Truncate(normalized, maxLength);
    }

    /// <summary>
    /// Strips HTML tags and script/style blocks, preserves paragraph and line breaks, normalizes
    /// horizontal whitespace per line, collapses excessive blank lines, and truncates to <paramref name="maxLength"/>.
    /// </summary>
    public static string FormatFullMessage(string? htmlOrText, int maxLength = DefaultMaxFullMessageLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);

        if (string.IsNullOrWhiteSpace(htmlOrText))
        {
            return string.Empty;
        }

        var withoutScriptsAndStyles = ScriptAndStyleRegex().Replace(htmlOrText, " ");
        var withParagraphBreaks = ParagraphBreakTagRegex().Replace(withoutScriptsAndStyles, "\n\n");
        var withLineBreaks = LineBreakTagRegex().Replace(withParagraphBreaks, "\n");
        var withoutTags = HtmlTagRegex().Replace(withLineBreaks, string.Empty);
        var decoded = WebUtility.HtmlDecode(withoutTags);

        var unifiedNewlines = decoded
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var lines = unifiedNewlines.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = HorizontalWhitespaceRegex().Replace(lines[i], " ").Trim();
        }

        var joined = string.Join('\n', lines);
        var normalized = MultipleNewlinesRegex().Replace(joined, "\n\n").Trim();

        return Truncate(normalized, maxLength);
    }

    private static string Truncate(string normalized, int maxLength)
    {
        if (normalized.Length == 0 || normalized.Length <= maxLength)
        {
            return normalized;
        }

        if (maxLength <= 3)
        {
            return normalized[..maxLength];
        }

        var truncated = normalized[..(maxLength - 3)].TrimEnd();
        return $"{truncated}...";
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScriptAndStyleRegex();

    [GeneratedRegex(@"(?:<br\s*/?>|</(?:p|div|li|tr|h[1-6]|blockquote)>)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BlockBreakTagRegex();

    [GeneratedRegex(@"</(?:p|h[1-6]|blockquote|pre)\s*>(?:[^\S\n]*\r?\n)?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ParagraphBreakTagRegex();

    [GeneratedRegex(@"(?:<br\b[^>]*/?>|</(?:div|li|tr)\s*>)(?:[^\S\n]*\r?\n)?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LineBreakTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[\s\u00A0]+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[^\S\n]+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HorizontalWhitespaceRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MultipleNewlinesRegex();
}
