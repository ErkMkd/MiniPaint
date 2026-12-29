using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace MiniPaint.Core.Typography;

/// <summary>
/// One line of a <see cref="TextLayout"/>. <paramref name="End"/> leaves out the line break;
/// <paramref name="Wrapped"/> = the paragraph goes on with the next line.
/// </summary>
public sealed record TextLine(int Start, int End, bool Wrapped, float X, float Width, float Baseline, float Top, float Bottom)
{
    internal int FirstCluster { get; init; }
    internal int EndCluster { get; init; }
}

/// <summary>
/// A <see cref="TextContent"/> set in lines: shaping, font fallback, wrapping, alignment, and where the
/// caret goes. Coordinates are relative to the anchor: the top-left corner of a text box, or the point
/// lines start from, center on or end at (by alignment) without wrapping.
/// </summary>
public sealed class TextLayout
{
    /// <summary>Tab stops, in multiples of the font size.</summary>
    private const float TabStop = 2;

    /// <summary>French and English punctuation that must not start a line, even after a space.</summary>
    private const string NeverStartsLine = "!?:;,.»%)]}…";

    private readonly string _text;
    private readonly TextStyle _style;
    private readonly List<SKFont> _fonts = new();
    private readonly List<Glyph> _glyphs = new();
    private readonly List<Cluster> _clusters = new();
    private readonly List<TextLine> _lines = new();

    /// <summary>Drawn at the cluster's X plus <paramref name="X"/>, the baseline plus <paramref name="Y"/>.</summary>
    private readonly record struct Glyph(ushort Id, float X, float Y, SKRect Bounds);

    /// <summary>Characters that act as one (a letter and its accent, a ligature): the caret steps over it whole or by parts.</summary>
    private struct Cluster
    {
        public int Start, Length;
        public int Font, FirstGlyph, GlyphCount;
        public float Advance;
        public float X;
    }

    private TextLayout(TextContent content)
    {
        Content = content;
        _text = content.Text;
        _style = content.Style;
    }

    public TextContent Content { get; }

    /// <summary>At least one line, even without text.</summary>
    public IReadOnlyList<TextLine> Lines => _lines;

    /// <summary>The text block: the box width (or the longest line) by the height of the lines.</summary>
    public SKRect Frame { get; private set; }

    /// <summary>What is actually drawn (can stick out of the frame: slanted or swash letters). Empty without visible text.</summary>
    public SKRect InkBounds { get; private set; }

    public float LineHeight { get; private set; }

    public static TextLayout Create(TextContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var layout = new TextLayout(content with { Style = content.Style.Sanitized() });
        layout.Build();
        return layout;
    }

    // --- Building ---

    private void Build()
    {
        var primary = FontCatalog.TypefaceFor(_style.FontFamily, _style.Face);
        AddFont(primary);
        var metrics = _fonts[0].Metrics;
        float ascent = -metrics.Ascent;
        float natural = ascent + metrics.Descent;
        LineHeight = (natural + metrics.Leading) * _style.LineSpacing;

        int start = 0;
        while (true)
        {
            int end = _text.IndexOf('\n', start);
            if (end < 0) end = _text.Length;
            int firstCluster = _clusters.Count;
            ShapeParagraph(start, end, primary);
            BreakLines(start, end, firstCluster);
            if (end == _text.Length) break;
            start = end + 1;
        }

        for (int i = 0; i < _lines.Count; i++)
            _lines[i] = PlaceLine(_lines[i], MathF.Round(ascent + i * LineHeight), ascent, metrics.Descent);

        float left = Content.IsBox ? 0 : _lines.Min(l => l.X);
        float right = Content.IsBox ? Content.BoxWidth : _lines.Max(l => l.X + l.Width);
        Frame = new SKRect(left, _lines[0].Top, right, _lines[^1].Bottom);
        InkBounds = MeasureInk();
    }

    private int AddFont(SKTypeface typeface)
    {
        for (int i = 0; i < _fonts.Count; i++)
        {
            if (ReferenceEquals(_fonts[i].Typeface, typeface)) return i;
        }
        _fonts.Add(new SKFont(typeface, _style.Size)
        {
            Edging = _style.AntiAlias ? SKFontEdging.Antialias : SKFontEdging.Alias,
            Hinting = _style.AntiAlias ? SKFontHinting.None : SKFontHinting.Normal,
            Subpixel = _style.AntiAlias,
            LinearMetrics = _style.AntiAlias
        });
        return _fonts.Count - 1;
    }

    /// <summary>Split a paragraph by font (the chosen one, or a fallback for characters it lacks) and shape each part.</summary>
    private void ShapeParagraph(int start, int end, SKTypeface primary)
    {
        int runStart = start;
        var runFont = primary;
        for (int i = start; i < end;)
        {
            var status = Rune.DecodeFromUtf16(_text.AsSpan(i, end - i), out var rune, out int length);
            var font = status == System.Buffers.OperationStatus.Done
                ? PickFont(rune, i + length < end ? _text[i + length] : '\0', primary, runFont)
                : runFont;
            if (!ReferenceEquals(font, runFont))
            {
                ShapeRun(runStart, i, runFont);
                runStart = i;
                runFont = font;
            }
            i += length;
        }
        ShapeRun(runStart, end, runFont);
    }

    private SKTypeface PickFont(Rune rune, char next, SKTypeface primary, SKTypeface current)
    {
        const char textVariation = '\uFE0E', colorVariation = '\uFE0F';
        // Joiners, variation selectors and combining marks belong to the character before them.
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return current;
        bool color = next == colorVariation || (rune.Value >= 0x1F000 && next != textVariation);
        if (FontCatalog.HasGlyph(primary, rune.Value) && next != colorVariation) return primary;
        if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)) return primary;
        return FontCatalog.FallbackFor(rune.Value, color, _style.Face) ?? primary;
    }

    private void ShapeRun(int start, int end, SKTypeface typeface)
    {
        if (end <= start) return;
        int fontIndex = AddFont(typeface);
        var font = _fonts[fontIndex];
        float unit = _style.Size / typeface.UnitsPerEm;

        var shaped = TextShaper.Shape(typeface, _text.AsSpan(start, end - start), ligatures: _style.LetterSpacing == 0);
        var ids = new ushort[shaped.Length];
        for (int i = 0; i < ids.Length; i++)
            ids[i] = shaped[i].Glyph;
        var widths = new float[ids.Length];
        var bounds = new SKRect[ids.Length];
        font.GetGlyphWidths((ReadOnlySpan<ushort>)ids, widths, bounds, null);

        for (int g = 0; g < shaped.Length;)
        {
            int clusterStart = shaped[g].Cluster;
            var cluster = new Cluster { Start = start + clusterStart, Font = fontIndex, FirstGlyph = _glyphs.Count };
            bool isTab = _text[cluster.Start] == '\t';
            float pen = 0;
            for (; g < shaped.Length && shaped[g].Cluster == clusterStart; g++)
            {
                if (!isTab)
                    _glyphs.Add(new Glyph(ids[g], pen + shaped[g].OffsetX * unit, -shaped[g].OffsetY * unit, bounds[g]));
                pen += widths[g] + shaped[g].Kerning * unit;
            }
            cluster.Length = (g < shaped.Length ? shaped[g].Cluster : end - start) - clusterStart;
            cluster.GlyphCount = _glyphs.Count - cluster.FirstGlyph;
            cluster.Advance = pen + _style.LetterSpacing;
            _clusters.Add(cluster);
        }
    }

    /// <summary>Cut a paragraph into lines that fit the box: at spaces and hyphens, inside a word only when it is longer than a line.</summary>
    private void BreakLines(int start, int end, int firstCluster)
    {
        int count = _clusters.Count;
        float limit = Content.IsBox ? Content.BoxWidth + 0.01f : float.PositiveInfinity;
        int lineStart = firstCluster;
        int lastBreak = -1;
        float x = 0;
        for (int c = firstCluster; c < count; c++)
        {
            var cluster = _clusters[c];
            if (_text[cluster.Start] == '\t')
            {
                float stop = _style.Size * TabStop;
                cluster.Advance = (MathF.Floor(x / stop + 0.001f) + 1) * stop - x;
                _clusters[c] = cluster;
            }

            if (c > lineStart && !IsBreakingSpace(cluster) && x + cluster.Advance - _style.LetterSpacing > limit)
            {
                int cut = lastBreak > lineStart ? lastBreak : c;
                AddLine(lineStart, cut, _clusters[lineStart].Start, _clusters[cut].Start, wrapped: true);
                lineStart = cut;
                lastBreak = -1;
                x = 0;
                for (int i = cut; i < c; i++)
                    x += _clusters[i].Advance;
            }

            x += cluster.Advance;
            if (CanBreakAfter(cluster, end))
                lastBreak = c + 1;
        }
        AddLine(lineStart, count, lineStart < count ? _clusters[lineStart].Start : start, end, wrapped: false);
    }

    private void AddLine(int firstCluster, int endCluster, int start, int end, bool wrapped) =>
        _lines.Add(new TextLine(start, end, wrapped, 0, 0, 0, 0, 0) { FirstCluster = firstCluster, EndCluster = endCluster });

    private bool IsBreakingSpace(in Cluster cluster) => IsBreakingSpace(_text[cluster.Start]);

    private static bool IsBreakingSpace(char c) =>
        char.IsWhiteSpace(c) && c is not ('\u00A0' or '\u202F' or '\u2007'); // no-break spaces

    private bool CanBreakAfter(in Cluster cluster, int paragraphEnd)
    {
        int next = cluster.Start + cluster.Length;
        char last = _text[next - 1];
        if (IsBreakingSpace(last))
        {
            while (next < paragraphEnd && IsBreakingSpace(_text[next])) next++;
            return next >= paragraphEnd || !NeverStartsLine.Contains(_text[next]);
        }
        return last is '-' or '–' or '—' && next < paragraphEnd && char.IsLetter(_text[next]);
    }

    private TextLine PlaceLine(TextLine line, float baseline, float ascent, float descent)
    {
        int visibleEnd = line.EndCluster;
        while (visibleEnd > line.FirstCluster && IsBreakingSpace(_clusters[visibleEnd - 1]))
            visibleEnd--;
        float width = 0;
        int spaces = 0;
        for (int c = line.FirstCluster; c < visibleEnd; c++)
        {
            width += _clusters[c].Advance;
            if (IsBreakingSpace(_clusters[c])) spaces++;
        }
        if (visibleEnd > line.FirstCluster)
            width -= _style.LetterSpacing;

        float stretch = 0;
        if (_style.Align == TextAlign.Justify && Content.IsBox && line.Wrapped && spaces > 0)
        {
            stretch = Math.Max(0, Content.BoxWidth - width) / spaces;
            width += stretch * spaces;
        }

        float room = Content.IsBox ? Content.BoxWidth - width : -width;
        float x = _style.Align switch
        {
            TextAlign.Center => room / 2,
            TextAlign.Right => room,
            _ => 0
        };

        float pen = x;
        for (int c = line.FirstCluster; c < line.EndCluster; c++)
        {
            var cluster = _clusters[c];
            if (c < visibleEnd && IsBreakingSpace(cluster))
                cluster.Advance += stretch;
            cluster.X = pen;
            pen += cluster.Advance;
            _clusters[c] = cluster;
        }
        return line with { X = x, Width = width, Baseline = baseline, Top = baseline - ascent, Bottom = baseline + descent };
    }

    private SKRect MeasureInk()
    {
        var ink = SKRect.Empty;
        foreach (var line in _lines)
        {
            for (int c = line.FirstCluster; c < line.EndCluster; c++)
            {
                var cluster = _clusters[c];
                for (int g = cluster.FirstGlyph; g < cluster.FirstGlyph + cluster.GlyphCount; g++)
                {
                    var glyph = _glyphs[g];
                    if (glyph.Bounds.Width <= 0 || glyph.Bounds.Height <= 0) continue;
                    var box = glyph.Bounds;
                    box.Offset(cluster.X + glyph.X, line.Baseline + glyph.Y);
                    ink = ink.IsEmpty ? box : SKRect.Union(ink, box);
                }
            }
        }
        return ink;
    }

    // --- Drawing ---

    /// <summary>
    /// Draw the text with its anchor at the origin. The characters go along with the glyphs: a PDF
    /// canvas writes them, so the text can be searched and copied (ligatures and accents included).
    /// </summary>
    public void Draw(SKCanvas canvas) => Draw(canvas, replacements: null);

    /// <param name="replacements">Fonts to draw with instead (same glyph numbers), for a PDF.</param>
    internal void Draw(SKCanvas canvas, IReadOnlyDictionary<SKTypeface, SKTypeface>? replacements)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        var color = _style.Color;
        using var paint = new SKPaint { Color = new SKColor(color.R, color.G, color.B, color.A), IsAntialias = _style.AntiAlias };
        using var builder = new SKTextBlobBuilder();
        var ids = new List<ushort>();
        var points = new List<SKPoint>();
        var utf8 = new List<byte>();
        var characters = new List<uint>(); // per glyph: where its characters start in utf8
        bool any = false;
        foreach (var line in _lines)
        {
            for (int c = line.FirstCluster; c < line.EndCluster; c++)
            {
                var cluster = _clusters[c];
                int offset = utf8.Count;
                for (int g = cluster.FirstGlyph; g < cluster.FirstGlyph + cluster.GlyphCount; g++)
                {
                    ids.Add(_glyphs[g].Id);
                    points.Add(new SKPoint(cluster.X + _glyphs[g].X, line.Baseline + _glyphs[g].Y));
                    characters.Add((uint)offset);
                }
                if (cluster.GlyphCount > 0)
                {
                    var text = _text.AsSpan(cluster.Start, cluster.Length);
                    CollectionsMarshal.SetCount(utf8, offset + Encoding.UTF8.GetByteCount(text));
                    Encoding.UTF8.GetBytes(text, CollectionsMarshal.AsSpan(utf8)[offset..]);
                }
                if (ids.Count > 0 && (c + 1 == line.EndCluster || _clusters[c + 1].Font != cluster.Font))
                {
                    var font = _fonts[cluster.Font];
                    using var replaced = replacements is not null && replacements.TryGetValue(font.Typeface, out var other)
                        ? new SKFont(other, font.Size) { Edging = font.Edging, Hinting = font.Hinting, Subpixel = font.Subpixel, LinearMetrics = font.LinearMetrics }
                        : null;
                    var run = builder.AllocatePositionedTextRun(replaced ?? font, ids.Count, utf8.Count, null);
                    CollectionsMarshal.AsSpan(ids).CopyTo(run.Glyphs);
                    CollectionsMarshal.AsSpan(points).CopyTo(run.Positions);
                    CollectionsMarshal.AsSpan(utf8).CopyTo(run.Text);
                    CollectionsMarshal.AsSpan(characters).CopyTo(run.Clusters);
                    ids.Clear();
                    points.Clear();
                    utf8.Clear();
                    characters.Clear();
                    any = true;
                }
            }
        }
        if (!any) return;
        using var blob = builder.Build();
        if (blob is not null)
            canvas.DrawText(blob, 0, 0, paint);
    }

    /// <summary>Add the glyphs drawn, by font.</summary>
    internal void CollectGlyphs(Dictionary<SKTypeface, HashSet<ushort>> used)
    {
        foreach (var cluster in _clusters)
        {
            var typeface = _fonts[cluster.Font].Typeface;
            if (!used.TryGetValue(typeface, out var glyphs))
                used[typeface] = glyphs = [];
            for (int g = cluster.FirstGlyph; g < cluster.FirstGlyph + cluster.GlyphCount; g++)
                glyphs.Add(_glyphs[g].Id);
        }
    }

    // --- Caret ---

    /// <summary>The line the caret is on at a character index (a wrap position belongs to the next line).</summary>
    public int LineAt(int index)
    {
        for (int i = _lines.Count - 1; i > 0; i--)
        {
            if (index >= _lines[i].Start) return i;
        }
        return 0;
    }

    /// <summary>Where the caret stands before character <paramref name="index"/>.</summary>
    public (float X, float Top, float Bottom) CaretAt(int index)
    {
        var line = _lines[LineAt(index)];
        return (CaretX(line, index), line.Top, line.Bottom);
    }

    /// <summary>The last caret position on a line (before the space it wraps at).</summary>
    public int CaretEnd(TextLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Wrapped && line.End > line.Start ? PreviousPosition(_text, line.End) : line.End;
    }

    private float CaretX(TextLine line, int index)
    {
        float x = line.X;
        for (int c = line.FirstCluster; c < line.EndCluster; c++)
        {
            var cluster = _clusters[c];
            if (index <= cluster.Start) return cluster.X;
            x = cluster.X + cluster.Advance;
            if (index < cluster.Start + cluster.Length)
                return cluster.X + cluster.Advance * (index - cluster.Start) / cluster.Length;
        }
        return x;
    }

    /// <summary>The caret position closest to a point.</summary>
    public int HitTest(double x, double y)
    {
        int i = 0;
        while (i < _lines.Count - 1 && y >= _lines[i + 1].Top) i++;
        return HitTestLine(i, x);
    }

    public int HitTestLine(int lineIndex, double x)
    {
        var line = _lines[Math.Clamp(lineIndex, 0, _lines.Count - 1)];
        int last = CaretEnd(line);
        int best = line.Start;
        double bestDistance = double.PositiveInfinity;
        for (int index = line.Start; ; index = NextPosition(_text, index))
        {
            double distance = Math.Abs(CaretX(line, index) - x);
            if (distance < bestDistance) (best, bestDistance) = (index, distance);
            if (index >= last) return best;
        }
    }

    /// <summary>One rectangle per line touched by a range of characters.</summary>
    public IEnumerable<SKRect> RangeRects(int start, int end)
    {
        if (end <= start) yield break;
        foreach (var line in _lines)
        {
            if (line.Start > end || line.End < start || (line.Start == end && line.Start > start)) continue;
            float left = CaretX(line, Math.Max(start, line.Start));
            float right = CaretX(line, Math.Min(end, line.End));
            // A selected line break shows as a small mark at the end of the line.
            if (!line.Wrapped && end > line.End) right += _style.Size * 0.25f;
            if (right > left)
                yield return new SKRect(left, line.Top, right, line.Bottom);
        }
    }

    /// <summary>The next caret position: past a whole character as seen (accents, emoji included).</summary>
    public static int NextPosition(string text, int index) =>
        index >= text.Length ? text.Length : index + StringInfo.GetNextTextElementLength(text, index);

    public static int PreviousPosition(string text, int index)
    {
        if (index <= 0) return 0;
        // Text elements are only defined going forward: walk from the start of the line.
        int position = text.LastIndexOf('\n', index - 1) + 1;
        if (position == index) return index - 1;
        while (true)
        {
            int next = NextPosition(text, position);
            if (next >= index) return position;
            position = next;
        }
    }
}
