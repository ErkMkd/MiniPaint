using System.Text;
using MiniPaint.Core.Typography;

namespace MiniPaint.PdfImport;

/// <summary>Direction and stretch of a text: takes a place in its lines, in pixels, to the document.</summary>
internal readonly record struct TextFrame(TextMatrix Matrix)
{
    public bool IsLike(TextFrame other) =>
        Math.Abs(Matrix.A - other.Matrix.A) < 0.002 && Math.Abs(Matrix.B - other.Matrix.B) < 0.002 &&
        Math.Abs(Matrix.C - other.Matrix.C) < 0.002 && Math.Abs(Matrix.D - other.Matrix.D) < 0.002;
}

/// <summary>A character where the PDF puts it. Lengths are in document pixels, along its line.</summary>
/// <param name="Advance">Its own width.</param>
/// <param name="U">Where it starts on the line.</param>
/// <param name="V">The baseline.</param>
/// <param name="Order">Its place in the drawing order of the page.</param>
internal sealed record PdfChar(string Text, PdfFont Font, double Size, TextColor Color, TextFrame Frame, double U, double V, double Advance, int Order)
{
    /// <summary>Letter spacing of its text, then what is needed to keep the next character in its place.</summary>
    public double Spacing { get; set; }

    public bool IsSpace => string.IsNullOrWhiteSpace(Text);
    public double End => U + Advance + Spacing;
}

/// <summary>A text layer to be.</summary>
internal sealed record PdfTextBlock(TextContent Content, double X, double Y, TextMatrix Matrix, int Order);

/// <summary>
/// Puts the scattered characters of a PDF back together: into lines, then into texts of several lines. A line
/// joins a text only when the text then draws it where the PDF has it.
/// </summary>
internal static class PdfText
{
    /// <summary>Largest gap inside a line, in font sizes: past it, it is another column.</summary>
    private const double LargestGap = 0.7;

    private const double SmallestLineStep = 0.7, LargestLineStep = 1.9;

    /// <param name="objects">The text objects, each one a string of characters in one style.</param>
    /// <param name="tolerance">How far a line may land from its place, in pixels.</param>
    public static List<PdfTextBlock> Assemble(IEnumerable<List<PdfChar>> objects, double tolerance)
    {
        var lines = new List<List<PdfChar>>();
        foreach (var item in objects)
        {
            foreach (var c in WithAllSpaces(item))
                AddToLine(lines, c);
        }
        foreach (var line in lines)
        {
            while (line.Count > 0 && line[^1].IsSpace) line.RemoveAt(line.Count - 1);
        }
        lines.RemoveAll(l => l.Count == 0);
        foreach (var line in lines)
            SettleSpacing(line);

        var texts = new List<List<List<PdfChar>>>();
        var blocks = new List<PdfTextBlock>();
        foreach (var line in lines.OrderBy(l => l[0].V).ThenBy(l => l[0].U))
        {
            int best = -1;
            PdfTextBlock? joined = null;
            for (int i = 0; i < texts.Count; i++)
            {
                if (!CanFollow(texts[i][^1], line) || (best >= 0 && texts[i][^1][0].V <= texts[best][^1][0].V)) continue;
                if (Lay([.. texts[i], line], tolerance) is not { } block) continue;
                (best, joined) = (i, block);
            }
            if (joined is not null)
            {
                texts[best].Add(line);
                blocks[best] = joined;
            }
            else if (Lay([line], tolerance) is { } alone)
            {
                texts.Add([line]);
                blocks.Add(alone);
            }
        }
        return blocks;
    }

    /// <summary>
    /// Strings that go on with one another. Many programs, browsers first, write a line in pieces of a few
    /// letters: alone, a piece tells nothing of the letter spacing nor of the kerning.
    /// </summary>
    public static List<List<PdfChar>> JoinStrings(IEnumerable<List<PdfChar>> strings)
    {
        var joined = new List<List<PdfChar>>();
        foreach (var item in strings.Where(s => s.Count > 0))
        {
            if (joined.Count > 0 && GoesOn(joined[^1][^1], item[0])) joined[^1].AddRange(item);
            else joined.Add([.. item]);
        }
        return joined;

        static bool GoesOn(PdfChar last, PdfChar next) =>
            ReferenceEquals(last.Font, next.Font) && Math.Abs(last.Size - next.Size) < 0.01 && last.Frame.IsLike(next.Frame) &&
            Math.Abs(last.V - next.V) < 0.02 * last.Size && next.U > last.U &&
            next.U - last.U - last.Advance < 2 * LargestGap * last.Size; // a space, spaced out
    }

    /// <summary>
    /// The letter spacing of a string, from the gaps between its letters, noting what is left of each gap as
    /// the kerning of the font.
    /// </summary>
    public static void MeasureSpacing(List<PdfChar> item)
    {
        var gaps = new List<double>();
        for (int i = 0; i + 1 < item.Count; i++)
        {
            if (!item[i].IsSpace && !item[i + 1].IsSpace && Gap(item[i], item[i + 1]) is var gap && Math.Abs(gap) < 2)
                gaps.Add(gap);
        }
        double spacing = PdfFonts.Median(gaps);
        // Kerning alone can tighten most pairs of a short text ("06 78 04") by about 0.02.
        if (gaps.Count < 2 || Math.Abs(spacing) < (gaps.Count < 8 ? 0.04 : 0.015) || gaps.Count(g => Math.Abs(g - spacing) < 0.05) < gaps.Count * 0.6)
            spacing = 0;
        for (int i = 0; i < item.Count; i++)
            item[i].Spacing = spacing * item[i].Size;

        for (int i = 0; i + 1 < item.Count; i++)
        {
            double kerning = Gap(item[i], item[i + 1]) - spacing;
            bool isSpace = item[i].IsSpace || item[i + 1].IsSpace;
            if (item[i + 1].U <= item[i].U || Math.Abs(kerning) > (isSpace ? 0.06 : 0.15)) continue;
            var pair = (item[i].Text[0], item[i + 1].Text[0]);
            if (!item[i].Font.Pairs.TryGetValue(pair, out var seen))
                item[i].Font.Pairs[pair] = seen = [];
            seen.Add(kerning);
        }

        static double Gap(PdfChar left, PdfChar right) => (right.U - left.U - left.Advance) / left.Size;
    }

    /// <summary>PDFium gives one space for several: they show as a gap of so many spaces.</summary>
    private static IEnumerable<PdfChar> WithAllSpaces(List<PdfChar> item)
    {
        for (int i = 0; i < item.Count; i++)
        {
            var c = item[i];
            yield return c;
            if (!c.IsSpace || i + 1 == item.Count || c.Advance <= 0) continue;
            double step = c.Advance + c.Spacing;
            double missing = (item[i + 1].U - c.End) / step;
            int count = (int)Math.Round(missing);
            if (count is < 1 or > 80 || Math.Abs(missing - count) > 0.1 + 0.02 * count) continue;
            for (int k = 1; k <= count; k++)
                yield return c with { U = c.U + k * step };
        }
    }

    private static void AddToLine(List<List<PdfChar>> lines, PdfChar c)
    {
        // Most often it goes on with the last line.
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var last = lines[i][^1];
            double size = Math.Max(last.Size, c.Size);
            if (!last.Frame.IsLike(c.Frame) || Math.Abs(last.V - c.V) > 0.02 * size) continue;
            double gap = c.U - last.End;
            if (gap < -0.25 * size || gap > LargestGap * size) continue;
            if (gap > 0.15 * size && !last.IsSpace && !c.IsSpace && last.Order != c.Order)
            {
                // Two strings apart: words, without the space that a reader sees.
                lines[i].Add(last with { Text = " ", U = last.End, Advance = last.Font.SpaceWidth * last.Size });
            }
            lines[i].Add(c);
            return;
        }
        lines.Add([c]);
    }

    /// <summary>Keep words in place: what a gap has more or less than the font gives goes into the spaces.</summary>
    private static void SettleSpacing(List<PdfChar> line)
    {
        double carried = 0;
        for (int i = 0; i + 1 < line.Count; i++)
        {
            var c = line[i];
            double extra = line[i + 1].U - c.End - KerningOf(c, line[i + 1]) * c.Size + carried;
            carried = 0;
            if (c.IsSpace)
            {
                if (Math.Abs(extra) > 0.02 * c.Size) c.Spacing += extra;
            }
            else if (line[i + 1].IsSpace && Math.Abs(extra) < 0.15 * c.Size)
            {
                carried = extra;
            }
            else if (Math.Abs(extra) > 0.15 * c.Size && line[i + 1].U > c.U)
            {
                c.Spacing += extra;
            }
        }
    }

    /// <summary>What the font made from the PDF adds between two characters, in font sizes.</summary>
    private static double KerningOf(PdfChar left, PdfChar right) =>
        left.Font.IsBuilt && ReferenceEquals(left.Font, right.Font) && left.Size == right.Size && left.Color == right.Color &&
        left.Font.Pairs.TryGetValue((left.Text[0], right.Text[0]), out var seen)
            ? PdfFonts.Median(seen)
            : 0;

    private static bool CanFollow(List<PdfChar> above, List<PdfChar> line)
    {
        double size = Math.Max(above.Max(c => c.Size), line.Max(c => c.Size));
        double step = line[0].V - above[0].V;
        return above[0].Frame.IsLike(line[0].Frame) && step >= SmallestLineStep * size && step <= LargestLineStep * size;
    }

    /// <summary>The lines as one text, or null when it would not look the same.</summary>
    private static PdfTextBlock? Lay(List<List<PdfChar>> lines, double tolerance)
    {
        if (AlignmentOf(lines, tolerance) is not { } align) return null;

        var text = new StringBuilder();
        var runs = new List<TextRun>();
        foreach (var line in lines)
        {
            if (text.Length > 0)
            {
                text.Append('\n');
                runs[^1] = runs[^1] with { Length = runs[^1].Length + 1 };
            }
            foreach (var c in line)
            {
                text.Append(c.Text);
                var style = new TextStyle
                {
                    FontFamily = c.Font.Family,
                    Size = (float)Math.Round(c.Size, 2),
                    Color = c.Color,
                    Align = align,
                    LetterSpacing = (float)Math.Round(c.Spacing, 2)
                }.WithFace(c.Font.Face);
                if (runs.Count > 0 && runs[^1].Style == style)
                    runs[^1] = runs[^1] with { Length = runs[^1].Length + c.Text.Length };
                else
                    runs.Add(new TextRun(c.Text.Length, style));
            }
        }

        var content = TextContent.Create(text.ToString(), runs[0].Style, runs, null, 0);
        var first = lines[0][0];
        if (lines.Count > 1)
        {
            // Baselines are drawn on whole pixels: measured ten times too large, the rounding does not count.
            const float large = 10;
            var measured = TextLayout.Create(WithLineSpacing(content, large)).Lines;
            double spacing = large * (lines[^1][0].V - first.V) / (measured[^1].Baseline - measured[0].Baseline);
            if (spacing is < 0.1 or > 10) return null;
            content = WithLineSpacing(content, (float)Math.Round(spacing, 4));
        }
        var layout = TextLayout.Create(content);
        for (int i = 1; i < lines.Count; i++)
        {
            double wanted = lines[i][0].V - first.V, drawn = layout.Lines[i].Baseline - layout.Lines[0].Baseline;
            if (Math.Abs(wanted - drawn) > tolerance) return null;
        }

        double u = align switch
        {
            TextAlign.Center => (first.U + VisibleEnd(lines[0])) / 2,
            TextAlign.Right => VisibleEnd(lines[0]),
            _ => first.U
        };
        var (x, y) = first.Frame.Matrix.Map(u, first.V - layout.Lines[0].Baseline);
        return new PdfTextBlock(content, x, y, first.Frame.Matrix, lines.Max(l => l.Max(c => c.Order)));
    }

    private static TextContent WithLineSpacing(TextContent content, float spacing) =>
        content.WithStyle(0, 0, s => s with { LineSpacing = spacing });

    private static TextAlign? AlignmentOf(List<List<PdfChar>> lines, double tolerance)
    {
        if (Same(l => l[0].U)) return TextAlign.Left;
        if (Same(l => (l[0].U + VisibleEnd(l)) / 2)) return TextAlign.Center;
        if (Same(VisibleEnd)) return TextAlign.Right;
        return null;

        bool Same(Func<List<PdfChar>, double> place) => lines.TrueForAll(l => Math.Abs(place(l) - place(lines[0])) <= tolerance);
    }

    private static double VisibleEnd(List<PdfChar> line) => line[^1].U + line[^1].Advance;
}
