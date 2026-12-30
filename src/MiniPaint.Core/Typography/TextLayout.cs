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

    /// <summary>The bullet, on the first line of its paragraph.</summary>
    internal int FirstBullet { get; init; }
    internal int EndBullet { get; init; }

    /// <summary>Room left for the bullet, on every line of its paragraph.</summary>
    internal float Indent { get; init; }
}

/// <summary>
/// A <see cref="TextContent"/> set in lines: shaping, font fallback, wrapping, alignment, bullets, and where
/// the caret goes. Coordinates are relative to the anchor: the top-left corner of a text box, or the point
/// lines start from, center on or end at (by alignment) without wrapping.
/// </summary>
public sealed class TextLayout
{
    /// <summary>Tab stops, in multiples of the font size.</summary>
    private const float TabStop = 2;

    /// <summary>Text starts this far from its bullet's left side (in font sizes), or after a wide bullet and a gap.</summary>
    private const float BulletIndent = 1, BulletGap = 0.3f;

    /// <summary>French and English punctuation that must not start a line, even after a space.</summary>
    private const string NeverStartsLine = "!?:;,.»%)]}…";

    /// <summary>The text, then the bullets to draw (each with a space, for readers of a PDF).</summary>
    private readonly string _text;

    /// <summary>What holds for the whole text; the other values are in the runs.</summary>
    private readonly TextStyle _style;

    private readonly List<StyledRun> _runs = new();
    private readonly List<SKFont> _fonts = new();
    private readonly List<Glyph> _glyphs = new();
    private readonly List<Cluster> _clusters = new();
    private readonly List<TextLine> _lines = new();

    /// <summary>Drawn at the cluster's X plus <paramref name="X"/>, the baseline plus <paramref name="Y"/>.</summary>
    private readonly record struct Glyph(ushort Id, float X, float Y, SKRect Bounds);

    /// <summary>The characters from <paramref name="Start"/> to the next run.</summary>
    private readonly record struct StyledRun(int Start, TextStyle Style, SKTypeface Typeface, LineMetrics Metrics);

    /// <param name="Height">Ascent, descent and the space the font wants before the next line.</param>
    private readonly record struct LineMetrics(float Ascent, float Descent, float Height)
    {
        /// <summary>Room for both.</summary>
        public LineMetrics With(LineMetrics other)
        {
            if (other == this) return this;
            float ascent = Math.Max(Ascent, other.Ascent);
            return new LineMetrics(ascent, Math.Max(Descent, other.Descent), ascent + Math.Max(Height - Ascent, other.Height - other.Ascent));
        }
    }

    /// <summary>Characters that act as one (a letter and its accent, a ligature): the caret steps over it whole or by parts.</summary>
    private struct Cluster
    {
        public int Start, Length;
        public int Run, Font, FirstGlyph, GlyphCount;
        public float Advance;
        public float X;
    }

    private TextLayout(TextContent content)
    {
        Content = content;
        _text = content.Text + string.Concat(content.Bullets.Select(DrawnBullet));
        _style = content.Style;
    }

    private static string DrawnBullet(string bullet) => bullet.Length == 0 ? "" : bullet + " ";

    public TextContent Content { get; }

    /// <summary>At least one line, even without text.</summary>
    public IReadOnlyList<TextLine> Lines => _lines;

    /// <summary>The text block: the box width (or the longest line) by the height of the lines.</summary>
    public SKRect Frame { get; private set; }

    /// <summary>What is actually drawn (can stick out of the frame: slanted or swash letters). Empty without visible text.</summary>
    public SKRect InkBounds { get; private set; }

    /// <summary>From one line to the next, in the style of the first character.</summary>
    public float LineHeight { get; private set; }

    public static TextLayout Create(TextContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var layout = new TextLayout(content.Sanitized());
        layout.Build();
        return layout;
    }

    // --- Building ---

    private void Build()
    {
        int length = Content.Text.Length;
        int runStart = 0;
        foreach (var run in Content.AllRuns)
        {
            var typeface = FontCatalog.TypefaceFor(run.Style.FontFamily, run.Style.Face);
            _runs.Add(new StyledRun(runStart, run.Style, typeface, Measure(run.Style, typeface)));
            runStart += run.Length;
        }
        LineHeight = _runs[0].Metrics.Height * _style.LineSpacing;

        int bulletStart = length;
        for (int start = 0, paragraph = 0; ; paragraph++)
        {
            int end = _text.IndexOf('\n', start, length - start);
            if (end < 0) end = length;
            int main = MainRun(start, end);
            float size = _runs[main].Style.Size;

            int firstLine = _lines.Count;
            int firstBullet = _clusters.Count;
            float indent = 0;
            int bulletEnd = bulletStart + DrawnBullet(Content.BulletOf(paragraph)).Length;
            if (bulletEnd > bulletStart)
            {
                ShapeStyled(bulletStart, bulletEnd, main);
                float width = 0;
                for (int c = firstBullet; c < _clusters.Count - 1; c++) // without its space
                    width += _clusters[c].Advance;
                indent = Math.Max(size * BulletIndent, width + size * BulletGap);
            }
            bulletStart = bulletEnd;

            int firstCluster = _clusters.Count;
            for (int r = RunAt(start); r < _runs.Count && _runs[r].Start < end; r++)
                ShapeStyled(Math.Max(start, _runs[r].Start), Math.Min(end, RunEnd(r)), r);
            BreakLines(start, end, firstCluster, size * TabStop, indent);
            _lines[firstLine] = _lines[firstLine] with { FirstBullet = firstBullet, EndBullet = firstCluster };
            if (end == length) break;
            start = end + 1;
        }

        // Baselines are counted from the first of the lines of equal height, so they stay evenly spaced.
        int first = 0;
        var height = MetricsOf(_lines[0]);
        float firstBaseline = height.Ascent;
        for (int i = 0; i < _lines.Count; i++)
        {
            var metrics = MetricsOf(_lines[i]);
            if (metrics != height)
            {
                firstBaseline += ((i - first) * height.Height + metrics.Ascent - height.Ascent) * _style.LineSpacing;
                (first, height) = (i, metrics);
            }
            _lines[i] = PlaceLine(_lines[i], MathF.Round(firstBaseline + (i - first) * (height.Height * _style.LineSpacing)), metrics);
        }

        float left = Content.IsBox ? 0 : _lines.Min(l => l.X - l.Indent);
        float right = Content.IsBox ? Content.BoxWidth : _lines.Max(l => l.X + l.Width);
        Frame = new SKRect(left, _lines.Min(l => l.Top), right, _lines.Max(l => l.Bottom));
        InkBounds = MeasureInk();
    }

    private SKFont CreateFont(SKTypeface typeface, float size) => new(typeface, size)
    {
        Edging = _style.AntiAlias ? SKFontEdging.Antialias : SKFontEdging.Alias,
        Hinting = _style.AntiAlias ? SKFontHinting.None : SKFontHinting.Normal,
        Subpixel = _style.AntiAlias,
        LinearMetrics = _style.AntiAlias
    };

    private LineMetrics Measure(TextStyle style, SKTypeface typeface)
    {
        using var font = CreateFont(typeface, style.Size);
        var metrics = font.Metrics;
        return new LineMetrics(-metrics.Ascent, metrics.Descent, -metrics.Ascent + metrics.Descent + metrics.Leading);
    }

    private int AddFont(SKTypeface typeface, float size)
    {
        for (int i = 0; i < _fonts.Count; i++)
        {
            if (ReferenceEquals(_fonts[i].Typeface, typeface) && _fonts[i].Size == size) return i;
        }
        _fonts.Add(CreateFont(typeface, size));
        return _fonts.Count - 1;
    }

    /// <summary>The run a character is in.</summary>
    private int RunAt(int index)
    {
        int run = _runs.Count - 1;
        while (run > 0 && _runs[run].Start > index) run--;
        return run;
    }

    private int RunEnd(int run) => run + 1 < _runs.Count ? _runs[run + 1].Start : Content.Text.Length;

    /// <summary>
    /// A run in the style most of a paragraph has. Its bullet and tab stops follow that one, so a list lines
    /// up even when some of its entries start with a bold word.
    /// </summary>
    private int MainRun(int start, int end)
    {
        if (start == end) return RunAt(Content.StyledByCaret(start));
        int first = RunAt(start), last = RunAt(end - 1);
        if (first == last) return first;

        var lengths = new Dictionary<TextStyle, int>();
        int main = first;
        for (int r = first; r <= last; r++)
        {
            var style = _runs[r].Style;
            lengths[style] = lengths.GetValueOrDefault(style) + Math.Min(end, RunEnd(r)) - Math.Max(start, _runs[r].Start);
            if (lengths[style] > lengths[_runs[main].Style]) main = r;
        }
        return main;
    }

    /// <summary>Split characters of one style by font (the chosen one, or a fallback for characters it lacks) and shape each part.</summary>
    private void ShapeStyled(int start, int end, int run)
    {
        var primary = _runs[run].Typeface;
        int partStart = start;
        var partFont = primary;
        for (int i = start; i < end;)
        {
            var status = Rune.DecodeFromUtf16(_text.AsSpan(i, end - i), out var rune, out int length);
            var font = status == System.Buffers.OperationStatus.Done
                ? PickFont(rune, i + length < end ? _text[i + length] : '\0', _runs[run].Style.Face, primary, partFont)
                : partFont;
            if (!ReferenceEquals(font, partFont))
            {
                ShapePart(partStart, i, partFont, run);
                partStart = i;
                partFont = font;
            }
            i += length;
        }
        ShapePart(partStart, end, partFont, run);
    }

    private static SKTypeface PickFont(Rune rune, char next, FontFace face, SKTypeface primary, SKTypeface current)
    {
        const char textVariation = '\uFE0E', colorVariation = '\uFE0F';
        // Joiners, variation selectors and combining marks belong to the character before them.
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return current;
        bool color = next == colorVariation || (rune.Value >= 0x1F000 && next != textVariation);
        if (FontCatalog.HasGlyph(primary, rune.Value) && next != colorVariation) return primary;
        if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)) return primary;
        return FontCatalog.FallbackFor(rune.Value, color, face) ?? primary;
    }

    private void ShapePart(int start, int end, SKTypeface typeface, int run)
    {
        if (end <= start) return;
        var style = _runs[run].Style;
        int fontIndex = AddFont(typeface, style.Size);
        var font = _fonts[fontIndex];
        float unit = style.Size / typeface.UnitsPerEm;

        var shaped = TextShaper.Shape(typeface, _text.AsSpan(start, end - start), ligatures: style.LetterSpacing == 0);
        var ids = new ushort[shaped.Length];
        for (int i = 0; i < ids.Length; i++)
            ids[i] = shaped[i].Glyph;
        var widths = new float[ids.Length];
        var bounds = new SKRect[ids.Length];
        font.GetGlyphWidths((ReadOnlySpan<ushort>)ids, widths, bounds, null);

        for (int g = 0; g < shaped.Length;)
        {
            int clusterStart = shaped[g].Cluster;
            var cluster = new Cluster { Start = start + clusterStart, Run = run, Font = fontIndex, FirstGlyph = _glyphs.Count };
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
            cluster.Advance = pen + style.LetterSpacing;
            _clusters.Add(cluster);
        }
    }

    /// <summary>Cut a paragraph into lines that fit the box: at spaces and hyphens, inside a word only when it is longer than a line.</summary>
    private void BreakLines(int start, int end, int firstCluster, float tabStop, float indent)
    {
        int count = _clusters.Count;
        float limit = Content.IsBox ? Content.BoxWidth - indent + 0.01f : float.PositiveInfinity;
        int lineStart = firstCluster;
        int lastBreak = -1;
        float x = 0;
        for (int c = firstCluster; c < count; c++)
        {
            var cluster = _clusters[c];
            if (_text[cluster.Start] == '\t')
            {
                cluster.Advance = (MathF.Floor(x / tabStop + 0.001f) + 1) * tabStop - x;
                _clusters[c] = cluster;
            }

            if (c > lineStart && !IsBreakingSpace(cluster) && x + cluster.Advance - LetterSpacing(cluster) > limit)
            {
                int cut = lastBreak > lineStart ? lastBreak : c;
                AddLine(lineStart, cut, _clusters[lineStart].Start, _clusters[cut].Start, wrapped: true, indent);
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
        AddLine(lineStart, count, lineStart < count ? _clusters[lineStart].Start : start, end, wrapped: false, indent);
    }

    private void AddLine(int firstCluster, int endCluster, int start, int end, bool wrapped, float indent) =>
        _lines.Add(new TextLine(start, end, wrapped, 0, 0, 0, 0, 0) { FirstCluster = firstCluster, EndCluster = endCluster, Indent = indent });

    private float LetterSpacing(in Cluster cluster) => _runs[cluster.Run].Style.LetterSpacing;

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

    /// <summary>The end of a line without the spaces it finishes with.</summary>
    private int VisibleEnd(TextLine line)
    {
        int end = line.EndCluster;
        while (end > line.FirstCluster && IsBreakingSpace(_clusters[end - 1]))
            end--;
        return end;
    }

    /// <summary>Room for the tallest characters of a line; without any, for the ones that would be typed there.</summary>
    private LineMetrics MetricsOf(TextLine line)
    {
        int end = VisibleEnd(line);
        int run = line.EndBullet > line.FirstBullet ? _clusters[line.FirstBullet].Run
            : line.EndCluster > line.FirstCluster ? _clusters[line.FirstCluster].Run
            : RunAt(Content.StyledByCaret(line.Start));
        var tallest = _runs[run].Metrics;
        for (int c = line.FirstCluster; c < end; c++)
        {
            if (_clusters[c].Run == run) continue;
            run = _clusters[c].Run;
            tallest = tallest.With(_runs[run].Metrics);
        }
        return tallest;
    }

    private TextLine PlaceLine(TextLine line, float baseline, LineMetrics metrics)
    {
        int visibleEnd = VisibleEnd(line);
        float width = 0;
        int spaces = 0;
        for (int c = line.FirstCluster; c < visibleEnd; c++)
        {
            width += _clusters[c].Advance;
            if (IsBreakingSpace(_clusters[c])) spaces++;
        }
        if (visibleEnd > line.FirstCluster)
            width -= LetterSpacing(_clusters[visibleEnd - 1]);

        float boxWidth = Content.BoxWidth - line.Indent;
        float stretch = 0;
        if (_style.Align == TextAlign.Justify && Content.IsBox && line.Wrapped && spaces > 0)
        {
            stretch = Math.Max(0, boxWidth - width) / spaces;
            width += stretch * spaces;
        }

        float room = Content.IsBox ? boxWidth - width : -width - line.Indent;
        float x = line.Indent + _style.Align switch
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

        pen = x - line.Indent;
        for (int c = line.FirstBullet; c < line.EndBullet; c++)
        {
            var cluster = _clusters[c];
            cluster.X = pen;
            pen += cluster.Advance;
            _clusters[c] = cluster;
        }
        return line with
        {
            X = x, Width = width, Baseline = baseline,
            Top = baseline - metrics.Ascent, Bottom = baseline + metrics.Descent
        };
    }

    private SKRect MeasureInk()
    {
        var ink = SKRect.Empty;
        foreach (var line in _lines)
        {
            Add(line.FirstBullet, line.EndBullet, line.Baseline);
            Add(line.FirstCluster, line.EndCluster, line.Baseline);
        }
        return ink;

        void Add(int firstCluster, int endCluster, float baseline)
        {
            for (int c = firstCluster; c < endCluster; c++)
            {
                var cluster = _clusters[c];
                for (int g = cluster.FirstGlyph; g < cluster.FirstGlyph + cluster.GlyphCount; g++)
                {
                    var glyph = _glyphs[g];
                    if (glyph.Bounds.Width <= 0 || glyph.Bounds.Height <= 0) continue;
                    var box = glyph.Bounds;
                    box.Offset(cluster.X + glyph.X, baseline + glyph.Y);
                    ink = ink.IsEmpty ? box : SKRect.Union(ink, box);
                }
            }
        }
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
        using var paint = new SKPaint { IsAntialias = _style.AntiAlias };
        using var builder = new SKTextBlobBuilder();
        var ids = new List<ushort>();
        var points = new List<SKPoint>();
        var utf8 = new List<byte>();
        var characters = new List<uint>(); // per glyph: where its characters start in utf8
        TextColor? color = null; // of what waits in the builder
        foreach (var line in _lines)
        {
            Add(line.FirstBullet, line.EndBullet, line.Baseline);
            Add(line.FirstCluster, line.EndCluster, line.Baseline);
        }
        DrawBuilt();

        void Add(int firstCluster, int endCluster, float baseline)
        {
            for (int c = firstCluster; c < endCluster; c++)
            {
                var cluster = _clusters[c];
                int offset = utf8.Count;
                for (int g = cluster.FirstGlyph; g < cluster.FirstGlyph + cluster.GlyphCount; g++)
                {
                    ids.Add(_glyphs[g].Id);
                    points.Add(new SKPoint(cluster.X + _glyphs[g].X, baseline + _glyphs[g].Y));
                    characters.Add((uint)offset);
                }
                if (cluster.GlyphCount > 0)
                {
                    var text = _text.AsSpan(cluster.Start, cluster.Length);
                    CollectionsMarshal.SetCount(utf8, offset + Encoding.UTF8.GetByteCount(text));
                    Encoding.UTF8.GetBytes(text, CollectionsMarshal.AsSpan(utf8)[offset..]);
                }
                var ownColor = _runs[cluster.Run].Style.Color;
                if (ids.Count > 0 && (c + 1 == endCluster || _clusters[c + 1].Font != cluster.Font ||
                                      _runs[_clusters[c + 1].Run].Style.Color != ownColor))
                {
                    if (color != ownColor) DrawBuilt();
                    color = ownColor;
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
                }
            }
        }

        void DrawBuilt()
        {
            if (color is not { } c) return;
            using var blob = builder.Build();
            paint.Color = new SKColor(c.R, c.G, c.B, c.A);
            if (blob is not null)
                canvas.DrawText(blob, 0, 0, paint);
        }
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

    /// <summary>Where the caret stands before character <paramref name="index"/>, as tall as what would be typed there.</summary>
    /// <param name="style">Style chosen for the next characters; null = the one of the text there.</param>
    public (float X, float Top, float Bottom) CaretAt(int index, TextStyle? style = null)
    {
        var line = _lines[LineAt(index)];
        var metrics = style is null
            ? _runs[RunAt(Content.StyledByCaret(index))].Metrics
            : Measure(style, FontCatalog.TypefaceFor(style.FontFamily, style.Face));
        return (CaretX(line, index), line.Baseline - metrics.Ascent, line.Baseline + metrics.Descent);
    }

    /// <summary>The last caret position on a line (before the space it wraps at).</summary>
    public int CaretEnd(TextLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Wrapped && line.End > line.Start ? PreviousPosition(Content.Text, line.End) : line.End;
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
        for (int index = line.Start; ; index = NextPosition(Content.Text, index))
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
            if (!line.Wrapped && end > line.End) right += _runs[RunAt(line.End)].Style.Size * 0.25f;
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
