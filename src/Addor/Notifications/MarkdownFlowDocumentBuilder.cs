using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Navigation;
using WpfBorder = System.Windows.Controls.Border;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Addor.Notifications;

/// <summary>
/// Converts Markdown-formatted comment text into a themed WPF <see cref="FlowDocument"/>
/// suitable for read-only peek panels.
/// </summary>
internal static partial class MarkdownFlowDocumentBuilder
{
    private static readonly WpfFontFamily BodyFontFamily = new("Segoe UI");
    private static readonly WpfFontFamily CodeFontFamily = new("Consolas");

    private const double BaseFontSize = 12.0;
    private const double CodeFontSize = 11.5;

    internal static Action<Uri> LinkOpener { get; set; } = OpenExternalUri;

    public static FlowDocument Build(string? markdown)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = BodyFontFamily,
            FontSize = BaseFontSize,
            TextAlignment = TextAlignment.Left
        };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "BodyTextBrush");

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return document;
        }

        var normalized = markdown
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var lines = normalized.Split('\n');
        var blocks = ParseBlocks(lines, 0, lines.Length);
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (i == blocks.Count - 1)
            {
                TrimBottomMargin(block);
            }

            document.Blocks.Add(block);
        }

        return document;
    }

    private static List<Block> ParseBlocks(string[] lines, int start, int end)
    {
        var blocks = new List<Block>();
        var i = start;

        while (i < end)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            if (TryMatchFenceOpen(line, out var fenceChar, out var fenceLength))
            {
                i = ParseFencedCodeBlock(lines, i + 1, end, fenceChar, fenceLength, blocks);
                continue;
            }

            if (IsHorizontalRule(line))
            {
                blocks.Add(CreateHorizontalRule());
                i++;
                continue;
            }

            if (TryParseHeading(line, out var headingLevel, out var headingText))
            {
                blocks.Add(CreateHeadingParagraph(headingLevel, headingText));
                i++;
                continue;
            }

            if (IsBlockquoteLine(line))
            {
                i = ParseBlockquote(lines, i, end, blocks);
                continue;
            }

            if (TryParseUnorderedListItem(line, out _))
            {
                i = ParseUnorderedList(lines, i, end, blocks);
                continue;
            }

            if (TryParseOrderedListItem(line, out _))
            {
                i = ParseOrderedList(lines, i, end, blocks);
                continue;
            }

            i = ParseParagraph(lines, i, end, blocks);
        }

        return blocks;
    }

    private static int ParseFencedCodeBlock(
        string[] lines,
        int start,
        int end,
        char fenceChar,
        int fenceLength,
        List<Block> blocks)
    {
        var sb = new StringBuilder();
        var i = start;

        while (i < end)
        {
            var line = lines[i];
            if (IsFenceClose(line, fenceChar, fenceLength))
            {
                i++;
                break;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
            i++;
        }

        var paragraph = new Paragraph
        {
            FontFamily = CodeFontFamily,
            FontSize = CodeFontSize,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 2, 0, 6),
            BorderThickness = new Thickness(1)
        };
        paragraph.SetResourceReference(Block.BackgroundProperty, "SurfaceElevatedBrush");
        paragraph.SetResourceReference(Block.BorderBrushProperty, "CardBorderBrush");
        paragraph.SetResourceReference(TextElement.ForegroundProperty, "PrimaryTextBrush");

        var codeText = sb.Length > 0 ? sb.ToString() : " ";
        paragraph.Inlines.Add(new Run(codeText));
        blocks.Add(paragraph);

        return i;
    }

    private static int ParseBlockquote(string[] lines, int start, int end, List<Block> blocks)
    {
        var innerLines = new List<string>();
        var i = start;

        while (i < end && IsBlockquoteLine(lines[i]))
        {
            innerLines.Add(StripBlockquotePrefix(lines[i]));
            i++;
        }

        var section = new Section
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(8, 2, 0, 2),
            Margin = new Thickness(0, 2, 0, 6)
        };
        section.SetResourceReference(Block.BorderBrushProperty, "AccentBrush");
        section.SetResourceReference(TextElement.ForegroundProperty, "MutedTextBrush");

        var innerArray = innerLines.ToArray();
        var innerBlocks = ParseBlocks(innerArray, 0, innerArray.Length);
        for (var j = 0; j < innerBlocks.Count; j++)
        {
            if (j == innerBlocks.Count - 1)
            {
                TrimBottomMargin(innerBlocks[j]);
            }

            section.Blocks.Add(innerBlocks[j]);
        }

        if (section.Blocks.Count > 0)
        {
            blocks.Add(section);
        }

        return i;
    }

    private static int ParseUnorderedList(string[] lines, int start, int end, List<Block> blocks)
    {
        var list = new List
        {
            MarkerStyle = TextMarkerStyle.Disc,
            Margin = new Thickness(0, 2, 0, 6),
            Padding = new Thickness(18, 0, 0, 0)
        };

        var i = start;
        while (i < end && TryParseUnorderedListItem(lines[i], out var itemText))
        {
            var itemParagraph = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 2),
                LineHeight = 17
            };

            if (TryParseTaskListPrefix(itemText, out var isChecked, out var remainingText))
            {
                var checkboxRun = new Run(isChecked ? "☑ " : "☐ ")
                {
                    FontWeight = FontWeights.SemiBold
                };
                checkboxRun.SetResourceReference(
                    TextElement.ForegroundProperty,
                    isChecked ? "AccentTextBrush" : "MutedTextBrush");
                itemParagraph.Inlines.Add(checkboxRun);
                AppendInlines(itemParagraph.Inlines, remainingText);
            }
            else
            {
                AppendInlines(itemParagraph.Inlines, itemText);
            }

            list.ListItems.Add(new ListItem(itemParagraph));
            i++;
        }

        blocks.Add(list);
        return i;
    }

    private static int ParseOrderedList(string[] lines, int start, int end, List<Block> blocks)
    {
        var list = new List
        {
            MarkerStyle = TextMarkerStyle.Decimal,
            Margin = new Thickness(0, 2, 0, 6),
            Padding = new Thickness(22, 0, 0, 0)
        };

        var i = start;
        while (i < end && TryParseOrderedListItem(lines[i], out var itemText))
        {
            var itemParagraph = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 2),
                LineHeight = 17
            };
            AppendInlines(itemParagraph.Inlines, itemText);
            list.ListItems.Add(new ListItem(itemParagraph));
            i++;
        }

        blocks.Add(list);
        return i;
    }

    private static int ParseParagraph(string[] lines, int start, int end, List<Block> blocks)
    {
        var paragraphLines = new List<string>();
        var i = start;

        while (i < end)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || StartsBlockElement(line))
            {
                break;
            }

            paragraphLines.Add(line);
            i++;
        }

        if (paragraphLines.Count == 0)
        {
            return i;
        }

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 6),
            LineHeight = 17
        };

        for (var j = 0; j < paragraphLines.Count; j++)
        {
            if (j > 0)
            {
                paragraph.Inlines.Add(new LineBreak());
            }

            var lineText = paragraphLines[j];
            if (lineText.EndsWith("  ", StringComparison.Ordinal))
            {
                lineText = lineText.TrimEnd();
            }
            else if (lineText.EndsWith('\\') && lineText.Length > 1)
            {
                lineText = lineText[..^1];
            }

            AppendInlines(paragraph.Inlines, lineText);
        }

        blocks.Add(paragraph);
        return i;
    }

    private static Paragraph CreateHeadingParagraph(int level, string text)
    {
        var fontSize = level switch
        {
            1 => 15.5,
            2 => 14.0,
            3 => 13.0,
            4 => 12.5,
            _ => 12.0
        };

        var paragraph = new Paragraph
        {
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 4),
            LineHeight = fontSize + 5
        };
        paragraph.SetResourceReference(TextElement.ForegroundProperty, "HeadingTextBrush");
        AppendInlines(paragraph.Inlines, text);
        return paragraph;
    }

    private static BlockUIContainer CreateHorizontalRule()
    {
        var border = new WpfBorder
        {
            Height = 1,
            HorizontalAlignment = WpfHorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 6),
            SnapsToDevicePixels = true
        };
        border.SetResourceReference(WpfBorder.BackgroundProperty, "DividerBrush");
        return new BlockUIContainer(border);
    }

    private static void AppendInlines(InlineCollection inlines, string text, bool allowLinks = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var index = 0;
        var plainStart = 0;

        while (index < text.Length)
        {
            var ch = text[index];

            // Backslash escape: \* \_ \` \[ \\
            if (ch == '\\' && index + 1 < text.Length && IsEscapablePunctuation(text[index + 1]))
            {
                FlushPlainRun(inlines, text, plainStart, index);
                inlines.Add(new Run(text[index + 1].ToString()));
                index += 2;
                plainStart = index;
                continue;
            }

            // Inline code: `code`
            if (ch == '`')
            {
                var closeIdx = FindClosingBacktick(text, index + 1);
                if (closeIdx > index + 1)
                {
                    FlushPlainRun(inlines, text, plainStart, index);
                    var codeContent = text[(index + 1)..closeIdx];
                    inlines.Add(CreateInlineCodeSpan(codeContent));
                    index = closeIdx + 1;
                    plainStart = index;
                    continue;
                }
            }

            // Markdown link: [label](url)
            if (allowLinks && ch == '[' && TryParseMarkdownLink(text, index, out var linkLabel, out var linkUrl, out var linkEnd))
            {
                FlushPlainRun(inlines, text, plainStart, index);
                inlines.Add(CreateHyperlinkOrPlain(linkLabel, linkUrl, parseLabelInlines: true));
                index = linkEnd;
                plainStart = index;
                continue;
            }

            // Bare autolink: http://... or https://...
            if (allowLinks &&
                (ch == 'h' || ch == 'H') &&
                IsWordBoundaryBefore(text, index) &&
                TryParseBareUrl(text, index, out var bareUrl, out var urlEnd))
            {
                FlushPlainRun(inlines, text, plainStart, index);
                inlines.Add(CreateHyperlinkOrPlain(bareUrl, bareUrl, parseLabelInlines: false));
                index = urlEnd;
                plainStart = index;
                continue;
            }

            // Strikethrough: ~~text~~
            if (ch == '~' &&
                index + 1 < text.Length &&
                text[index + 1] == '~' &&
                TryFindClosingDelimiter(text, index + 2, "~~", requireWordBoundary: false, out var strikeClose))
            {
                FlushPlainRun(inlines, text, plainStart, index);
                var span = new Span
                {
                    TextDecorations = TextDecorations.Strikethrough
                };
                AppendInlines(span.Inlines, text[(index + 2)..strikeClose], allowLinks);
                inlines.Add(span);
                index = strikeClose + 2;
                plainStart = index;
                continue;
            }

            // Bold + Italic: ***text*** or ___text___
            if ((ch == '*' || ch == '_') &&
                index + 2 < text.Length &&
                text[index + 1] == ch &&
                text[index + 2] == ch)
            {
                var delim = new string(ch, 3);
                if (TryFindClosingDelimiter(text, index + 3, delim, requireWordBoundary: ch == '_', out var closeIdx))
                {
                    FlushPlainRun(inlines, text, plainStart, index);
                    var bold = new Bold();
                    var italic = new Italic();
                    AppendInlines(italic.Inlines, text[(index + 3)..closeIdx], allowLinks);
                    bold.Inlines.Add(italic);
                    inlines.Add(bold);
                    index = closeIdx + 3;
                    plainStart = index;
                    continue;
                }
            }

            // Bold: **text** or __text__
            if ((ch == '*' || ch == '_') &&
                index + 1 < text.Length &&
                text[index + 1] == ch)
            {
                var delim = new string(ch, 2);
                var requireBoundary = ch == '_';
                if ((!requireBoundary || IsWordBoundaryBefore(text, index)) &&
                    TryFindClosingDelimiter(text, index + 2, delim, requireBoundary, out var closeIdx))
                {
                    FlushPlainRun(inlines, text, plainStart, index);
                    var bold = new Bold();
                    AppendInlines(bold.Inlines, text[(index + 2)..closeIdx], allowLinks);
                    inlines.Add(bold);
                    index = closeIdx + 2;
                    plainStart = index;
                    continue;
                }
            }

            // Italic: *text* or _text_
            if (ch == '*' || ch == '_')
            {
                var delim = ch.ToString();
                var requireBoundary = ch == '_';
                if ((!requireBoundary || IsWordBoundaryBefore(text, index)) &&
                    TryFindClosingDelimiter(text, index + 1, delim, requireBoundary, out var closeIdx))
                {
                    FlushPlainRun(inlines, text, plainStart, index);
                    var italic = new Italic();
                    AppendInlines(italic.Inlines, text[(index + 1)..closeIdx], allowLinks);
                    inlines.Add(italic);
                    index = closeIdx + 1;
                    plainStart = index;
                    continue;
                }
            }

            index++;
        }

        FlushPlainRun(inlines, text, plainStart, text.Length);
    }

    private static void FlushPlainRun(InlineCollection inlines, string text, int start, int end)
    {
        if (end > start)
        {
            inlines.Add(new Run(text[start..end]));
        }
    }

    private static Span CreateInlineCodeSpan(string code)
    {
        var span = new Span(new Run(code))
        {
            FontFamily = CodeFontFamily,
            FontSize = CodeFontSize
        };
        span.SetResourceReference(TextElement.BackgroundProperty, "SurfaceElevatedBrush");
        span.SetResourceReference(TextElement.ForegroundProperty, "PrimaryTextBrush");
        return span;
    }

    private static Inline CreateHyperlinkOrPlain(string label, string url, bool parseLabelInlines)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new Run(label);
        }

        var hyperlink = new Hyperlink
        {
            NavigateUri = uri,
            ToolTip = uri.AbsoluteUri
        };
        hyperlink.SetResourceReference(TextElement.ForegroundProperty, "AccentTextBrush");
        hyperlink.RequestNavigate += OnHyperlinkRequestNavigate;
        if (parseLabelInlines)
        {
            AppendInlines(hyperlink.Inlines, label, allowLinks: false);
        }
        else
        {
            hyperlink.Inlines.Add(new Run(label));
        }

        return hyperlink;
    }

    private static void OnHyperlinkRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (e.Uri is not null &&
            (e.Uri.Scheme == Uri.UriSchemeHttp || e.Uri.Scheme == Uri.UriSchemeHttps))
        {
            LinkOpener(e.Uri);
        }
    }

    private static void OpenExternalUri(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch failures when opening comment links.
        }
    }

    private static bool StartsBlockElement(string line) =>
        TryMatchFenceOpen(line, out _, out _) ||
        IsHorizontalRule(line) ||
        TryParseHeading(line, out _, out _) ||
        IsBlockquoteLine(line) ||
        TryParseUnorderedListItem(line, out _) ||
        TryParseOrderedListItem(line, out _);

    private static bool TryMatchFenceOpen(string line, out char fenceChar, out int fenceLength)
    {
        fenceChar = '\0';
        fenceLength = 0;
        var trimmed = line.TrimStart();
        if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
        {
            return false;
        }

        var ch = trimmed[0];
        var count = 0;
        while (count < trimmed.Length && trimmed[count] == ch)
        {
            count++;
        }

        if (count < 3)
        {
            return false;
        }

        // Backtick info strings cannot contain backticks.
        if (ch == '`' && trimmed[count..].Contains('`', StringComparison.Ordinal))
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = count;
        return true;
    }

    private static bool IsFenceClose(string line, char fenceChar, int minLength)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < minLength)
        {
            return false;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] != fenceChar)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHorizontalRule(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < 3)
        {
            return false;
        }

        char? ruleChar = null;
        var count = 0;
        foreach (var ch in trimmed)
        {
            if (ch == ' ' || ch == '\t')
            {
                continue;
            }

            if (ch is not ('-' or '*' or '_'))
            {
                return false;
            }

            ruleChar ??= ch;
            if (ch != ruleChar)
            {
                return false;
            }

            count++;
        }

        return count >= 3;
    }

    private static bool TryParseHeading(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        var trimmed = line.TrimStart();
        var count = 0;
        while (count < trimmed.Length && count < 6 && trimmed[count] == '#')
        {
            count++;
        }

        if (count == 0 || count >= trimmed.Length || trimmed[count] != ' ')
        {
            return false;
        }

        level = count;
        text = trimmed[(count + 1)..].Trim().TrimEnd('#').TrimEnd();
        return text.Length > 0;
    }

    private static bool IsBlockquoteLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith('>');
    }

    private static string StripBlockquotePrefix(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length <= 1)
        {
            return string.Empty;
        }

        return trimmed[1] == ' ' ? trimmed[2..] : trimmed[1..];
    }

    private static bool TryParseUnorderedListItem(string line, out string itemText)
    {
        itemText = string.Empty;
        var trimmed = line.TrimStart();
        if (trimmed.Length < 2)
        {
            return false;
        }

        if ((trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+') && trimmed[1] == ' ')
        {
            itemText = trimmed[2..].TrimStart();
            return true;
        }

        return false;
    }

    private static bool TryParseTaskListPrefix(string itemText, out bool isChecked, out string remainingText)
    {
        isChecked = false;
        remainingText = itemText;

        if (itemText.StartsWith("[ ] ", StringComparison.Ordinal))
        {
            isChecked = false;
            remainingText = itemText[4..];
            return true;
        }

        if (itemText.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase))
        {
            isChecked = true;
            remainingText = itemText[4..];
            return true;
        }

        return false;
    }

    private static bool TryParseOrderedListItem(string line, out string itemText)
    {
        itemText = string.Empty;
        var match = OrderedListRegex().Match(line);
        if (!match.Success)
        {
            return false;
        }

        itemText = match.Groups[1].Value;
        return true;
    }

    private static int FindClosingBacktick(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '`')
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryParseMarkdownLink(
        string text,
        int start,
        out string label,
        out string url,
        out int end)
    {
        label = string.Empty;
        url = string.Empty;
        end = start;

        var closeBracket = text.IndexOf(']', start + 1);
        if (closeBracket <= start + 1 || closeBracket + 1 >= text.Length || text[closeBracket + 1] != '(')
        {
            return false;
        }

        var closeParen = text.IndexOf(')', closeBracket + 2);
        if (closeParen <= closeBracket + 2)
        {
            return false;
        }

        label = text[(start + 1)..closeBracket];
        url = text[(closeBracket + 2)..closeParen].Trim();
        end = closeParen + 1;
        return url.Length > 0;
    }

    private static bool TryParseBareUrl(string text, int start, out string url, out int end)
    {
        url = string.Empty;
        end = start;

        var slice = text[start..];
        if (!slice.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !slice.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var i = start;
        while (i < text.Length && !char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        // Trim trailing sentence punctuation such as '.', ',', ';', ')', ']'
        while (i > start && text[i - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']')
        {
            i--;
        }

        url = text[start..i];
        end = i;
        return url.Length > "https://".Length;
    }

    private static bool TryFindClosingDelimiter(
        string text,
        int searchStart,
        string delimiter,
        bool requireWordBoundary,
        out int closeIndex)
    {
        closeIndex = -1;
        var pos = searchStart;

        while (pos < text.Length)
        {
            var candidate = text.IndexOf(delimiter, pos, StringComparison.Ordinal);
            if (candidate < 0 || candidate == searchStart)
            {
                if (candidate == searchStart)
                {
                    pos = candidate + 1;
                    continue;
                }

                return false;
            }

            if (text[candidate - 1] == '\\')
            {
                pos = candidate + 1;
                continue;
            }

            if (char.IsWhiteSpace(text[candidate - 1]))
            {
                pos = candidate + 1;
                continue;
            }

            if (requireWordBoundary && !IsWordBoundaryAfter(text, candidate + delimiter.Length))
            {
                pos = candidate + 1;
                continue;
            }

            closeIndex = candidate;
            return true;
        }

        return false;
    }

    private static bool IsWordBoundaryBefore(string text, int index) =>
        index == 0 || !char.IsLetterOrDigit(text[index - 1]);

    private static bool IsWordBoundaryAfter(string text, int indexAfter) =>
        indexAfter >= text.Length || !char.IsLetterOrDigit(text[indexAfter]);

    private static bool IsEscapablePunctuation(char ch) =>
        ch is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '#' or '+' or '-' or '.' or '!' or '~' or '>';

    private static void TrimBottomMargin(Block block)
    {
        var margin = block.Margin;
        if (margin.Bottom > 0)
        {
            block.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);
        }
    }

    [GeneratedRegex(@"^\s*\d+\.\s+(.*)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OrderedListRegex();
}
