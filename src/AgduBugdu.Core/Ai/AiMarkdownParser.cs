using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AgduBugdu.Core.Ai;

public abstract record AiMarkdownBlock;

public sealed record AiMarkdownHeadingBlock(int Level, string Text) : AiMarkdownBlock
{
    public double FontSize => Level switch
    {
        1 => 16.5,
        2 => 14.5,
        3 => 13.5,
        _ => 12.5
    };
}

public sealed record AiMarkdownParagraphBlock(string Text) : AiMarkdownBlock;

public sealed record AiMarkdownCodeBlock(string Language, string Code) : AiMarkdownBlock
{
    public string LanguageLabel => string.IsNullOrWhiteSpace(Language) ? "code" : Language;
}

public sealed record AiMarkdownQuoteBlock(string Text) : AiMarkdownBlock;

public sealed record AiMarkdownListBlock(string Bullet, string Text) : AiMarkdownBlock;

public sealed record AiMarkdownDividerBlock() : AiMarkdownBlock;

public enum AiInlineRunKind
{
    Normal,
    Bold,
    Italic,
    InlineCode,
    Link
}

public sealed record AiInlineSegment(AiInlineRunKind Kind, string Text);

/// <summary>
/// Incremental-friendly Markdown block + inline segment parser for AI assistant responses.
/// Safely handles unclosed fenced code blocks mid-stream and guards regex operations with timeouts.
/// </summary>
public static class AiMarkdownParser
{
    private static readonly Regex OrderedListRegex = new(
        @"^(\d+[\.\)])\s+(.*)$",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex HeadingRegex = new(
        @"^(#{1,6})\s+(.*)$",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex DividerRegex = new(
        @"^\s*(?:---+|\*\*\*+|___+)\s*$",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex InlineTokenRegex = new(
        @"(`[^`\r\n]+`|\*\*[^*\r\n]+?\*\*|\*[^*\r\n]+?\*|\[[^\]]+\]\([^)]+\))",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static List<AiMarkdownBlock> ParseBlocks(string? markdown)
    {
        var blocks = new List<AiMarkdownBlock>();
        if (string.IsNullOrEmpty(markdown))
            return blocks;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraphSb = new StringBuilder();
        var codeSb = new StringBuilder();
        bool inCodeFence = false;
        string codeLang = string.Empty;

        void FlushParagraph()
        {
            if (paragraphSb.Length == 0) return;
            string text = paragraphSb.ToString().Trim();
            paragraphSb.Clear();
            if (!string.IsNullOrEmpty(text))
            {
                blocks.Add(new AiMarkdownParagraphBlock(text));
            }
        }

        foreach (string rawLine in lines)
        {
            string trimmedStart = rawLine.TrimStart();

            if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeFence)
                {
                    FlushParagraph();
                    inCodeFence = true;
                    codeLang = trimmedStart.Substring(3).Trim();
                    codeSb.Clear();
                }
                else
                {
                    blocks.Add(new AiMarkdownCodeBlock(codeLang, codeSb.ToString().TrimEnd('\n')));
                    inCodeFence = false;
                    codeLang = string.Empty;
                    codeSb.Clear();
                }
                continue;
            }

            if (inCodeFence)
            {
                if (codeSb.Length > 0) codeSb.Append('\n');
                codeSb.Append(rawLine);
                continue;
            }

            if (string.IsNullOrWhiteSpace(rawLine))
            {
                FlushParagraph();
                continue;
            }

            if (SafeIsMatch(DividerRegex, rawLine))
            {
                FlushParagraph();
                blocks.Add(new AiMarkdownDividerBlock());
                continue;
            }

            var headingMatch = SafeMatch(HeadingRegex, trimmedStart);
            if (headingMatch.Success)
            {
                FlushParagraph();
                int level = headingMatch.Groups[1].Value.Length;
                string title = headingMatch.Groups[2].Value.Trim();
                blocks.Add(new AiMarkdownHeadingBlock(level, title));
                continue;
            }

            if (trimmedStart.StartsWith("> ", StringComparison.Ordinal) || trimmedStart == ">")
            {
                FlushParagraph();
                string quoteText = trimmedStart.Length > 1 ? trimmedStart.Substring(1).TrimStart() : string.Empty;
                blocks.Add(new AiMarkdownQuoteBlock(quoteText));
                continue;
            }

            if (trimmedStart.StartsWith("- ", StringComparison.Ordinal) ||
                trimmedStart.StartsWith("* ", StringComparison.Ordinal) ||
                trimmedStart.StartsWith("• ", StringComparison.Ordinal))
            {
                FlushParagraph();
                blocks.Add(new AiMarkdownListBlock("•", trimmedStart.Substring(2).Trim()));
                continue;
            }

            var orderedMatch = SafeMatch(OrderedListRegex, trimmedStart);
            if (orderedMatch.Success)
            {
                FlushParagraph();
                blocks.Add(new AiMarkdownListBlock(orderedMatch.Groups[1].Value, orderedMatch.Groups[2].Value.Trim()));
                continue;
            }

            if (paragraphSb.Length > 0) paragraphSb.Append(' ');
            paragraphSb.Append(rawLine.Trim());
        }

        // Handle unclosed fenced code block cleanly during streaming
        if (inCodeFence)
        {
            blocks.Add(new AiMarkdownCodeBlock(codeLang, codeSb.ToString().TrimEnd('\n')));
        }
        else
        {
            FlushParagraph();
        }

        return blocks;
    }

    public static List<AiInlineSegment> ParseInlineSegments(string? text)
    {
        var segments = new List<AiInlineSegment>();
        if (string.IsNullOrEmpty(text))
            return segments;

        try
        {
            int pos = 0;
            foreach (Match m in InlineTokenRegex.Matches(text))
            {
                if (m.Index > pos)
                {
                    segments.Add(new AiInlineSegment(AiInlineRunKind.Normal, text.Substring(pos, m.Index - pos)));
                }

                string tok = m.Value;
                if (tok.StartsWith("`", StringComparison.Ordinal) && tok.EndsWith("`", StringComparison.Ordinal) && tok.Length >= 2)
                {
                    segments.Add(new AiInlineSegment(AiInlineRunKind.InlineCode, tok[1..^1]));
                }
                else if (tok.StartsWith("**", StringComparison.Ordinal) && tok.EndsWith("**", StringComparison.Ordinal) && tok.Length >= 4)
                {
                    segments.Add(new AiInlineSegment(AiInlineRunKind.Bold, tok[2..^2]));
                }
                else if (tok.StartsWith("*", StringComparison.Ordinal) && tok.EndsWith("*", StringComparison.Ordinal) && tok.Length >= 2)
                {
                    segments.Add(new AiInlineSegment(AiInlineRunKind.Italic, tok[1..^1]));
                }
                else if (tok.StartsWith("[", StringComparison.Ordinal))
                {
                    int mid = tok.IndexOf("](", StringComparison.Ordinal);
                    string label = mid > 1 ? tok.Substring(1, mid - 1) : tok;
                    segments.Add(new AiInlineSegment(AiInlineRunKind.Link, label));
                }
                else
                {
                    segments.Add(new AiInlineSegment(AiInlineRunKind.Normal, tok));
                }

                pos = m.Index + m.Length;
            }

            if (pos < text.Length)
            {
                segments.Add(new AiInlineSegment(AiInlineRunKind.Normal, text.Substring(pos)));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            segments.Clear();
            segments.Add(new AiInlineSegment(AiInlineRunKind.Normal, text));
        }

        return segments;
    }

    private static Match SafeMatch(Regex regex, string input)
    {
        try { return regex.Match(input); }
        catch (RegexMatchTimeoutException) { return Match.Empty; }
    }

    private static bool SafeIsMatch(Regex regex, string input)
    {
        try { return regex.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
