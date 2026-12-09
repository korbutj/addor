using System.Windows;
using WpfRichTextBox = System.Windows.Controls.RichTextBox;

namespace Addor.Notifications;

/// <summary>
/// Attached behavior that renders Markdown text into a read-only WPF <see cref="WpfRichTextBox"/>.
/// </summary>
public static class MarkdownBehavior
{
    public static readonly DependencyProperty MarkdownProperty =
        DependencyProperty.RegisterAttached(
            "Markdown",
            typeof(string),
            typeof(MarkdownBehavior),
            new PropertyMetadata(null, OnMarkdownChanged));

    public static string? GetMarkdown(DependencyObject obj) =>
        (string?)obj.GetValue(MarkdownProperty);

    public static void SetMarkdown(DependencyObject obj, string? value) =>
        obj.SetValue(MarkdownProperty, value);

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not WpfRichTextBox richTextBox)
        {
            return;
        }

        richTextBox.Document = MarkdownFlowDocumentBuilder.Build(e.NewValue as string);
    }
}
