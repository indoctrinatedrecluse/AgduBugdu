using System;
using AgduBugdu.Core.Ai;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgduBugdu.App.Helpers;

/// <summary>
/// Renders inline Markdown formatting (**bold**, *italic*, `code`, [label](url)) into Avalonia
/// TextBlock / SelectableTextBlock Inlines with zero external dependencies.
/// </summary>
public static class AiMarkdownTextHelper
{
    private static readonly FontFamily CodeFont = new("Cascadia Code, Consolas, Courier New, monospace");
    private static readonly IBrush InlineCodeBrush = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush LinkBrush = new SolidColorBrush(Color.Parse("#A78BFA"));

    public static readonly AttachedProperty<string?> MarkdownTextProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>(
            "MarkdownText",
            typeof(AiMarkdownTextHelper));

    static AiMarkdownTextHelper()
    {
        MarkdownTextProperty.Changed.AddClassHandler<TextBlock>((tb, args) =>
        {
            ApplyMarkdownInlines(tb, args.NewValue as string);
        });
    }

    public static string? GetMarkdownText(TextBlock element) => element.GetValue(MarkdownTextProperty);
    public static void SetMarkdownText(TextBlock element, string? value) => element.SetValue(MarkdownTextProperty, value);

    private static void ApplyMarkdownInlines(TextBlock textBlock, string? text)
    {
        if (textBlock.Inlines == null)
        {
            textBlock.Text = text ?? string.Empty;
            return;
        }

        textBlock.Inlines.Clear();
        if (string.IsNullOrEmpty(text))
            return;

        var segments = AiMarkdownParser.ParseInlineSegments(text);
        if (segments.Count == 0)
        {
            textBlock.Inlines.Add(new Run(text));
            return;
        }

        foreach (var seg in segments)
        {
            switch (seg.Kind)
            {
                case AiInlineRunKind.Bold:
                    textBlock.Inlines.Add(new Run(seg.Text) { FontWeight = FontWeight.Bold });
                    break;
                case AiInlineRunKind.Italic:
                    textBlock.Inlines.Add(new Run(seg.Text) { FontStyle = FontStyle.Italic });
                    break;
                case AiInlineRunKind.InlineCode:
                    textBlock.Inlines.Add(new Run(seg.Text)
                    {
                        FontFamily = CodeFont,
                        Foreground = InlineCodeBrush
                    });
                    break;
                case AiInlineRunKind.Link:
                    textBlock.Inlines.Add(new Run(seg.Text)
                    {
                        Foreground = LinkBrush,
                        TextDecorations = TextDecorations.Underline
                    });
                    break;
                default:
                    textBlock.Inlines.Add(new Run(seg.Text));
                    break;
            }
        }
    }
}
