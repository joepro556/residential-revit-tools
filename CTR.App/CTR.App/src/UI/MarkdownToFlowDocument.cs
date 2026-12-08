// =============================================================================
// CTR.App — Minimal Markdown → FlowDocument Renderer
// =============================================================================
// Renders the subset of Markdown that the Family Templates instruction
// sidecars use into a WPF FlowDocument for display in a
// FlowDocumentScrollViewer. Deliberately tiny — no NuGet dependency — and
// covers exactly:
//
//   # / ## / ###  headings
//   1. 2. 3.       ordered list items
//   - * +          bullet list items
//   blank line     paragraph break
//   **bold**       inline bold
//   *italic*       inline italic
//
// Anything fancier (tables, links, code fences) renders as plain text — good
// enough for short how-to instructions, and authors get a predictable result.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;

namespace CTR.App.UI;

public static class MarkdownToFlowDocument
{
    private static readonly Regex OrderedItem = new(@"^\s*\d+\.\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex BulletItem  = new(@"^\s*[-*+]\s+(.*)$",  RegexOptions.Compiled);
    private static readonly Regex Heading     = new(@"^(#{1,3})\s+(.*)$",  RegexOptions.Compiled);
    private static readonly Regex InlineSpan  = new(@"(\*\*.+?\*\*|\*.+?\*)", RegexOptions.Compiled);

    /// <summary>
    /// Render <paramref name="markdown"/> into a FlowDocument. A null/empty
    /// input yields an empty document — caller decides whether to show a
    /// placeholder.
    /// </summary>
    public static FlowDocument Render(string? markdown)
    {
        var doc = new FlowDocument
        {
            FontFamily   = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize     = 12,
            PagePadding  = new Thickness(8),
        };
        if (string.IsNullOrWhiteSpace(markdown)) return doc;

        // Normalise line endings, then walk line-by-line. Consecutive list
        // items of the same kind collect into one List block; consecutive
        // non-blank non-list lines collect into one paragraph.
        string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        List?              currentList     = null;
        bool               currentOrdered  = false;
        List<string>?      paragraphLines  = null;

        void FlushParagraph()
        {
            if (paragraphLines is { Count: > 0 })
            {
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
                AppendInline(p.Inlines, string.Join(" ", paragraphLines));
                doc.Blocks.Add(p);
            }
            paragraphLines = null;
        }

        void FlushList()
        {
            if (currentList is { ListItems.Count: > 0 })
                doc.Blocks.Add(currentList);
            currentList = null;
        }

        foreach (var raw in lines)
        {
            string line = raw.TrimEnd();

            if (line.Length == 0)
            {
                FlushParagraph();
                FlushList();
                continue;
            }

            var hMatch = Heading.Match(line);
            if (hMatch.Success)
            {
                FlushParagraph();
                FlushList();
                int level = hMatch.Groups[1].Value.Length;
                var h = new Paragraph
                {
                    FontWeight = FontWeights.Bold,
                    FontSize   = level == 1 ? 14 : level == 2 ? 13 : 12,
                    Margin     = new Thickness(0, level == 1 ? 0 : 8, 0, 4),
                };
                AppendInline(h.Inlines, hMatch.Groups[2].Value);
                doc.Blocks.Add(h);
                continue;
            }

            var oMatch = OrderedItem.Match(line);
            var bMatch = BulletItem.Match(line);
            if (oMatch.Success || bMatch.Success)
            {
                FlushParagraph();
                bool ordered = oMatch.Success;
                string text  = (ordered ? oMatch : bMatch).Groups[1].Value;

                // Start a fresh list when the marker kind changes.
                if (currentList == null || currentOrdered != ordered)
                {
                    FlushList();
                    currentList = new List
                    {
                        MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Margin      = new Thickness(0, 0, 0, 6),
                        Padding     = new Thickness(0),
                        MarkerOffset = 4,
                    };
                    currentOrdered = ordered;
                }

                var itemPara = new Paragraph { Margin = new Thickness(0, 0, 0, 2) };
                AppendInline(itemPara.Inlines, text);
                currentList.ListItems.Add(new ListItem(itemPara));
                continue;
            }

            // Plain text line — accumulate into the current paragraph.
            FlushList();
            paragraphLines ??= new List<string>();
            paragraphLines.Add(line.Trim());
        }

        FlushParagraph();
        FlushList();
        return doc;
    }

    /// <summary>
    /// Append <paramref name="text"/> to <paramref name="inlines"/>, turning
    /// **bold** and *italic* spans into Bold / Italic runs.
    /// </summary>
    private static void AppendInline(InlineCollection inlines, string text)
    {
        int last = 0;
        foreach (Match m in InlineSpan.Matches(text))
        {
            if (m.Index > last)
                inlines.Add(new Run(text.Substring(last, m.Index - last)));

            string span = m.Value;
            if (span.StartsWith("**", StringComparison.Ordinal) && span.Length >= 4)
                inlines.Add(new Bold(new Run(span[2..^2])));
            else if (span.Length >= 2)
                inlines.Add(new Italic(new Run(span[1..^1])));

            last = m.Index + m.Length;
        }
        if (last < text.Length)
            inlines.Add(new Run(text.Substring(last)));
    }
}
