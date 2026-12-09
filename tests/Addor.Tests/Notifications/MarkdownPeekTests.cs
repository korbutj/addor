using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Navigation;
using Addor.Core.Notifications;
using Addor.Notifications;
using Xunit;
using WpfRichTextBox = System.Windows.Controls.RichTextBox;

namespace Addor.Tests.Notifications;

public sealed class MarkdownPeekTests
{
    [Fact]
    public void Build_EmptyOrWhitespace_ReturnsEmptyDocument()
    {
        RunOnStaThread(() =>
        {
            Assert.Empty(MarkdownFlowDocumentBuilder.Build(null).Blocks);
            Assert.Empty(MarkdownFlowDocumentBuilder.Build(string.Empty).Blocks);
            Assert.Empty(MarkdownFlowDocumentBuilder.Build("   \r\n  ").Blocks);
        });
    }

    [Fact]
    public void Build_ParsesHeadingsParagraphsAndInlineFormatting()
    {
        RunOnStaThread(() =>
        {
            const string markdown =
                "# Heading One\n\n" +
                "Normal **bold** and *italic* and ***both*** and ~~strike~~ and `inline_code` plus foo_bar_baz and \\*escaped\\*.";

            var doc = MarkdownFlowDocumentBuilder.Build(markdown);
            Assert.Equal(2, doc.Blocks.Count);

            var heading = Assert.IsType<Paragraph>(doc.Blocks.FirstBlock);
            Assert.Equal(FontWeights.SemiBold, heading.FontWeight);
            Assert.Equal("Heading One", ExtractPlainText(heading));

            var body = Assert.IsType<Paragraph>(doc.Blocks.LastBlock);
            Assert.Contains(body.Inlines, i => i is Bold b && ExtractPlainText(b) == "bold");
            Assert.Contains(body.Inlines, i => i is Italic it && ExtractPlainText(it) == "italic");
            Assert.Contains(body.Inlines, i => i is Bold b && b.Inlines.FirstInline is Italic it && ExtractPlainText(it) == "both");
            Assert.Contains(body.Inlines, i => i is Span s && s.TextDecorations == TextDecorations.Strikethrough && ExtractPlainText(s) == "strike");
            Assert.Contains(body.Inlines, i => i is Span s && s.FontFamily.Source == "Consolas" && ExtractPlainText(s) == "inline_code");

            var fullBodyText = ExtractPlainText(body);
            Assert.Contains("foo_bar_baz", fullBodyText, StringComparison.Ordinal);
            Assert.Contains("*escaped*", fullBodyText, StringComparison.Ordinal);
            Assert.DoesNotContain(body.Inlines, i => i is Italic it && ExtractPlainText(it) == "bar");
        });
    }

    [Fact]
    public void Build_ParsesFencedCodeBlocksBlockquotesListsAndHorizontalRule()
    {
        RunOnStaThread(() =>
        {
            const string markdown =
                "> Quoted line\n\n" +
                "- [ ] Open task\n" +
                "- [x] Done task\n\n" +
                "1. First\n" +
                "2. Second\n\n" +
                "---\n\n" +
                "```csharp\n" +
                "var x = 42;\n" +
                "```";

            var doc = MarkdownFlowDocumentBuilder.Build(markdown);
            var blocks = doc.Blocks.ToList();
            Assert.Equal(5, blocks.Count);

            var quote = Assert.IsType<Section>(blocks[0]);
            Assert.Equal("Quoted line", ExtractPlainText(Assert.IsType<Paragraph>(quote.Blocks.FirstBlock)));

            var unordered = Assert.IsType<List>(blocks[1]);
            Assert.Equal(TextMarkerStyle.Disc, unordered.MarkerStyle);
            Assert.Equal(2, unordered.ListItems.Count);
            Assert.StartsWith("☐ ", ExtractPlainText(unordered.ListItems.FirstListItem.Blocks.FirstBlock), StringComparison.Ordinal);
            Assert.StartsWith("☑ ", ExtractPlainText(unordered.ListItems.LastListItem.Blocks.FirstBlock), StringComparison.Ordinal);

            var ordered = Assert.IsType<List>(blocks[2]);
            Assert.Equal(TextMarkerStyle.Decimal, ordered.MarkerStyle);
            Assert.Equal(2, ordered.ListItems.Count);

            Assert.IsType<BlockUIContainer>(blocks[3]);

            var codeBlock = Assert.IsType<Paragraph>(blocks[4]);
            Assert.Equal("Consolas", codeBlock.FontFamily.Source);
            Assert.Equal("var x = 42;", ExtractPlainText(codeBlock));
        });
    }

    [Fact]
    public void Build_ParsesHttpAndHttpsLinksAndRejectsUnsafeSchemes()
    {
        RunOnStaThread(() =>
        {
            const string markdown =
                "See [PR Link](https://dev.azure.com/org/proj/_git/repo/pullrequest/1) or http://example.com/docs. " +
                "Ignore [Bad](javascript:alert(1)).";

            var doc = MarkdownFlowDocumentBuilder.Build(markdown);
            var paragraph = Assert.IsType<Paragraph>(doc.Blocks.FirstBlock);
            var links = paragraph.Inlines.OfType<Hyperlink>().ToList();

            Assert.Equal(2, links.Count);
            Assert.Equal("PR Link", ExtractPlainText(links[0]));
            Assert.Equal("https://dev.azure.com/org/proj/_git/repo/pullrequest/1", links[0].NavigateUri.AbsoluteUri);
            Assert.Equal("http://example.com/docs", links[1].NavigateUri.AbsoluteUri);
            Assert.Contains("Bad", ExtractPlainText(paragraph), StringComparison.Ordinal);

            var openedUris = new List<Uri>();
            var originalOpener = MarkdownFlowDocumentBuilder.LinkOpener;
            try
            {
                MarkdownFlowDocumentBuilder.LinkOpener = uri => openedUris.Add(uri);
                links[0].RaiseEvent(new RequestNavigateEventArgs(links[0].NavigateUri, null));
                Assert.Single(openedUris);
                Assert.Equal(links[0].NavigateUri, openedUris[0]);
            }
            finally
            {
                MarkdownFlowDocumentBuilder.LinkOpener = originalOpener;
            }
        });
    }

    [Fact]
    public void MarkdownBehavior_UpdatesRichTextBoxDocument_AndAlertBannerWindowUsesMarkdownPeek()
    {
        RunOnStaThread(() =>
        {
            var rtb = new WpfRichTextBox();
            MarkdownBehavior.SetMarkdown(rtb, "## Title\n\n- item 1\n- item 2");
            Assert.Equal(2, rtb.Document.Blocks.Count);

            var now = DateTimeOffset.UtcNow;
            var mention = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
            {
                Id = "pr:repo:1:thread:2:comment:3",
                SourceKind = NotificationSourceKind.PullRequest,
                ItemId = 1,
                SourceLabel = "PR #1",
                Title = "Test PR",
                Project = "proj",
                AuthorDisplayName = "Alice",
                Snippet = "Please review",
                FullMessage = "# Review\n\nPlease check **this** and `that`.",
                DeepLinkUrl = "https://dev.azure.com/org/proj/_git/repo/pullrequest/1",
                MentionedAtUtc = now,
                ReceivedAtUtc = now
            });

            var vm = new AlertBannerViewModel(mention, now);
            var window = new AlertBannerWindow(vm);
            try
            {
                vm.TogglePeek();
                window.Show();
                window.UpdateLayout();

                var viewer = Assert.IsType<WpfRichTextBox>(window.FindName("PeekMarkdownViewer"));
                Assert.True(viewer.IsReadOnly);
                Assert.True(viewer.IsDocumentEnabled);
                Assert.Equal(2, viewer.Document.Blocks.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void FormatFullMessage_PreservesLongMessagesWithoutDefaultTruncation_AndFullMessageWindowRenders()
    {
        var longBody = string.Join("\n\n", Enumerable.Range(1, 120).Select(i => $"Paragraph {i}: " + new string('a', 60)));
        Assert.True(longBody.Length > 6000);

        var formatted = Addor.Core.WorkItems.HtmlSnippetFormatter.FormatFullMessage(longBody);
        Assert.Equal(longBody, formatted);

        RunOnStaThread(() =>
        {
            var opened = false;
            var vm = new FullMessageViewModel(
                "Pull Request",
                "PR #42",
                "Large PR comment",
                "Bob",
                formatted,
                () => opened = true);

            var window = new FullMessageWindow(vm);
            try
            {
                window.Show();
                window.UpdateLayout();

                Assert.Equal("PR #42 — Full Message", window.Title);
                var viewer = Assert.IsType<WpfRichTextBox>(window.FindName("FullMarkdownViewer"));
                Assert.True(viewer.IsReadOnly);
                Assert.True(viewer.IsDocumentEnabled);
                Assert.Equal(120, viewer.Document.Blocks.Count);

                vm.OpenInBrowser();
                Assert.True(opened);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static string ExtractPlainText(TextElement element)
    {
        return element switch
        {
            Run run => run.Text,
            Span span => string.Concat(span.Inlines.Select(ExtractPlainText)),
            Paragraph paragraph => string.Concat(paragraph.Inlines.Select(ExtractPlainText)),
            _ => string.Empty
        };
    }

    private static string ExtractPlainText(Block block) =>
        block is Paragraph p ? string.Concat(p.Inlines.Select(ExtractPlainText)) : string.Empty;

    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }
}
