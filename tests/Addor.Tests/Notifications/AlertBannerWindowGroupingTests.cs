using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Addor.Core.Notifications;
using Addor.Core.Themes;
using Addor.Notifications;
using Addor.Themes;
using Xunit;
using WpfButton = System.Windows.Controls.Button;
using WpfRichTextBox = System.Windows.Controls.RichTextBox;

namespace Addor.Tests.Notifications;

public sealed class AlertBannerWindowGroupingTests
{
    [Fact]
    public void SingleNotification_HidesGroupedNavigationBar()
    {
        RunOnStaThread(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var mention = CreateViewModel("pr:1:c1", "Alice", "Please review", "# First", now);
            var vm = new AlertBannerViewModel(mention, now);
            var window = new AlertBannerWindow(vm);

            try
            {
                window.Show();
                window.UpdateLayout();

                var navBar = Assert.IsType<Grid>(window.FindName("GroupedNavigationBar"));
                Assert.Equal(Visibility.Collapsed, navBar.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GroupedNotification_ShowsNavigationControls_SwitchesCommentsAndUpdatesMarkdownPeek()
    {
        RunOnStaThread(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var c1 = CreateViewModel("pr:42:c1", "Alice", "First snippet", "# First Comment\n\nCheck **alpha**.", now.AddMinutes(-5));
            var c2 = CreateViewModel("pr:42:c2", "Bob", "Second snippet", "## Second Comment\n\nCheck `beta`.", now.AddMinutes(-1));

            var vm = new AlertBannerViewModel([c1, c2], now);
            var window = new AlertBannerWindow(vm);

            try
            {
                window.Show();
                window.UpdateLayout();

                var navBar = Assert.IsType<Grid>(window.FindName("GroupedNavigationBar"));
                var positionText = Assert.IsType<TextBlock>(window.FindName("CommentPositionText"));
                var prevButton = Assert.IsType<WpfButton>(window.FindName("PreviousCommentButton"));
                var nextButton = Assert.IsType<WpfButton>(window.FindName("NextCommentButton"));
                var peekViewer = Assert.IsType<WpfRichTextBox>(window.FindName("PeekMarkdownViewer"));

                Assert.Equal(Visibility.Visible, navBar.Visibility);
                Assert.Equal("1 / 2", positionText.Text);
                Assert.False(prevButton.IsEnabled);
                Assert.True(nextButton.IsEnabled);

                vm.TogglePeek();
                window.UpdateLayout();
                Assert.Contains("First Comment", ExtractPlainText(peekViewer.Document.Blocks.FirstBlock), StringComparison.Ordinal);

                // Click Next via RoutedEventArgs
                nextButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                window.UpdateLayout();

                Assert.Equal("2 / 2", positionText.Text);
                Assert.True(prevButton.IsEnabled);
                Assert.False(nextButton.IsEnabled);
                Assert.Equal("Bob", vm.AuthorDisplayName);
                Assert.Equal("Second snippet", vm.PreviewText);
                Assert.Contains("Second Comment", ExtractPlainText(peekViewer.Document.Blocks.FirstBlock), StringComparison.Ordinal);

                // Click Prev via RoutedEventArgs
                prevButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                window.UpdateLayout();

                Assert.Equal("1 / 2", positionText.Text);
                Assert.False(prevButton.IsEnabled);
                Assert.True(nextButton.IsEnabled);
                Assert.Equal("Alice", vm.AuthorDisplayName);
                Assert.Contains("First Comment", ExtractPlainText(peekViewer.Document.Blocks.FirstBlock), StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(EffectiveTheme.Dark)]
    [InlineData(EffectiveTheme.Light)]
    public void GroupedNotification_RendersCleanlyWithDarkAndLightThemes(EffectiveTheme theme)
    {
        RunOnStaThread(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var c1 = CreateViewModel("pr:42:c1", "Alice", "First snippet", "# First", now);
            var c2 = CreateViewModel("pr:42:c2", "Bob", "Second snippet", "# Second", now);

            var vm = new AlertBannerViewModel([c1, c2], now);
            var window = new AlertBannerWindow(vm);
            window.Resources.MergedDictionaries.Add(WpfThemeApplicator.LoadThemeDictionary(theme));

            try
            {
                window.Show();
                window.UpdateLayout();

                var navBar = Assert.IsType<Grid>(window.FindName("GroupedNavigationBar"));
                Assert.Equal(Visibility.Visible, navBar.Visibility);
                Assert.True(window.ActualHeight > 0);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static MentionNotificationViewModel CreateViewModel(
        string id,
        string author,
        string snippet,
        string fullMessage,
        DateTimeOffset mentionedAtUtc) =>
        MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = id,
            SourceKind = NotificationSourceKind.PullRequest,
            ItemId = 42,
            SourceLabel = "Pull Request",
            Title = "Grouped PR Window Test",
            Project = "proj",
            AuthorDisplayName = author,
            Snippet = snippet,
            FullMessage = fullMessage,
            DeepLinkUrl = $"https://dev.azure.com/org/proj/_git/repo/pullrequest/42?comment={id}",
            MentionedAtUtc = mentionedAtUtc,
            ReceivedAtUtc = mentionedAtUtc
        });

    private static string ExtractPlainText(TextElement element) => element switch
    {
        Run run => run.Text,
        Span span => string.Concat(span.Inlines.Select(ExtractPlainText)),
        Paragraph paragraph => string.Concat(paragraph.Inlines.Select(ExtractPlainText)),
        _ => string.Empty
    };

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
