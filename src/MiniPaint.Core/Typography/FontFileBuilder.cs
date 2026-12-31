using System.Buffers.Binary;
using System.Text;

namespace MiniPaint.Core.Typography;

/// <summary>
/// The outline of one character, in units of the font (y goes up). Contours are closed on their own.
/// </summary>
public sealed class GlyphOutline(double advance)
{
    private readonly List<List<(int X, int Y, bool OnCurve)>> _contours = [];
    private double _x, _y;

    public double Advance { get; } = advance;

    public bool IsEmpty => _contours.Count == 0;

    internal IReadOnlyList<List<(int X, int Y, bool OnCurve)>> Contours => _contours;

    public void MoveTo(double x, double y)
    {
        _contours.Add([]);
        Add(x, y, true);
    }

    public void LineTo(double x, double y) => Add(x, y, true);

    /// <summary>A cubic curve, stored as the quadratic ones that font files use.</summary>
    public void CurveTo(double x1, double y1, double x2, double y2, double x, double y)
    {
        const double tolerance = 0.5; // units: far below what can be seen
        double dx = x - 3 * x2 + 3 * x1 - _x, dy = y - 3 * y2 + 3 * y1 - _y;
        double error = Math.Sqrt(dx * dx + dy * dy) * Math.Sqrt(3) / 36;
        int parts = Math.Clamp((int)Math.Ceiling(Math.Cbrt(error / tolerance)), 1, 16);
        double x0 = _x, y0 = _y;
        for (int i = 0; i < parts; i++)
        {
            double from = (double)i / parts, to = (double)(i + 1) / parts;
            var (ax, ay) = At(from);
            var (bx, by) = At(to);
            var (tax, tay) = Slope(from);
            var (tbx, tby) = Slope(to);
            double h = (to - from) / 4;
            // Between the control points that keep the direction at each end.
            Add((ax + bx) / 2 + (tax - tbx) * h, (ay + by) / 2 + (tay - tby) * h, false);
            Add(bx, by, true);
        }

        (double, double) At(double t)
        {
            double s = 1 - t;
            double a = s * s * s, b = 3 * s * s * t, c = 3 * s * t * t, d = t * t * t;
            return (a * x0 + b * x1 + c * x2 + d * x, a * y0 + b * y1 + c * y2 + d * y);
        }

        (double, double) Slope(double t)
        {
            double s = 1 - t;
            double a = 3 * s * s, b = 6 * s * t, c = 3 * t * t;
            return (a * (x1 - x0) + b * (x2 - x1) + c * (x - x2), a * (y1 - y0) + b * (y2 - y1) + c * (y - y2));
        }
    }

    private void Add(double x, double y, bool onCurve)
    {
        if (_contours.Count == 0) _contours.Add([]);
        (_x, _y) = (x, y);
        _contours[^1].Add((ToUnit(x), ToUnit(y), onCurve));
    }

    internal static int ToUnit(double value) => (int)Math.Clamp(Math.Round(value), -16000, 16000);
}

/// <summary>
/// Writes a TrueType font file from outlines: the characters a document brings along, as a font that Windows,
/// HarfBuzz and PDF files accept like any other.
/// </summary>
public static class FontFileBuilder
{
    public const int UnitsPerEm = 2000;

    /// <param name="glyphs">By character (one UTF-16 unit each).</param>
    /// <param name="kerning">Added between two characters, in units.</param>
    /// <param name="ascent">Above the baseline, in units.</param>
    /// <param name="descent">Below the baseline, in units (positive).</param>
    /// <param name="embedding">The license bits of the original font (fsType).</param>
    public static byte[] Build(
        string family, FontFace face, IReadOnlyDictionary<char, GlyphOutline> glyphs,
        IReadOnlyDictionary<(char Left, char Right), int> kerning, double ascent, double descent, ushort embedding = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        ArgumentNullException.ThrowIfNull(face);
        ArgumentNullException.ThrowIfNull(glyphs);
        ArgumentNullException.ThrowIfNull(kerning);

        var characters = glyphs.Keys.Order().ToList();
        var outlines = new List<GlyphOutline> { Unknown() };
        outlines.AddRange(characters.Select(c => glyphs[c]));
        var index = characters.Select((c, i) => (c, i)).ToDictionary(p => p.c, p => (ushort)(p.i + 1));

        var glyf = new Writer();
        var loca = new Writer();
        var hmtx = new Writer();
        int xMin = 0, yMin = 0, xMax = 0, yMax = 0, maxPoints = 0, maxContours = 0, maxAdvance = 0;
        foreach (var outline in outlines)
        {
            loca.U32((uint)glyf.Length);
            var contours = outline.Contours.Where(c => c.Count > 2).ToList();
            int left = 0;
            if (contours.Count > 0)
            {
                var points = contours.SelectMany(c => c).ToList();
                left = points.Min(p => p.X);
                int bottom = points.Min(p => p.Y), right = points.Max(p => p.X), top = points.Max(p => p.Y);
                (xMin, yMin, xMax, yMax) = (Math.Min(xMin, left), Math.Min(yMin, bottom), Math.Max(xMax, right), Math.Max(yMax, top));
                maxPoints = Math.Max(maxPoints, points.Count);
                maxContours = Math.Max(maxContours, contours.Count);
                glyf.I16(contours.Count).I16(left).I16(bottom).I16(right).I16(top);
                int end = -1;
                foreach (var contour in contours)
                    glyf.U16(end += contour.Count);
                glyf.U16(0); // no instructions
                foreach (var point in points)
                    glyf.U8(point.OnCurve ? 1 : 0);
                int previous = 0;
                foreach (var point in points)
                {
                    glyf.I16(point.X - previous);
                    previous = point.X;
                }
                previous = 0;
                foreach (var point in points)
                {
                    glyf.I16(point.Y - previous);
                    previous = point.Y;
                }
                glyf.Pad();
            }
            int advance = Math.Max(0, GlyphOutline.ToUnit(outline.Advance));
            maxAdvance = Math.Max(maxAdvance, advance);
            hmtx.U16(advance).I16(left);
        }
        loca.U32((uint)glyf.Length);

        int up = Math.Max(1, GlyphOutline.ToUnit(ascent)), down = Math.Max(0, GlyphOutline.ToUnit(descent));
        bool bold = face.Weight >= 700;
        int style = (bold ? 1 : 0) | (face.Italic ? 2 : 0);
        const long created = 3_800_000_000; // seconds since 1904: always the same, so the same letters give the same file

        var head = new Writer().U32(0x00010000).U32(0x00010000).U32(0).U32(0x5F0F3CF5).U16(0x000B).U16(UnitsPerEm)
            .U32(0).U32((uint)created).U32(0).U32((uint)created)
            .I16(xMin).I16(yMin).I16(xMax).I16(yMax).U16(style).U16(8).I16(2).I16(1).I16(0);
        var hhea = new Writer().U32(0x00010000).I16(up).I16(-down).I16(0).U16(maxAdvance).I16(xMin).I16(0).I16(xMax)
            .I16(1).I16(0).I16(0).I16(0).I16(0).I16(0).I16(0).I16(0).U16(outlines.Count);
        var maxp = new Writer().U32(0x00010000).U16(outlines.Count).U16(maxPoints).U16(maxContours)
            .U16(0).U16(0).U16(2).U16(0).U16(0).U16(0).U16(0).U16(0).U16(0).U16(0).U16(0);
        var post = new Writer().U32(0x00030000).U32(0).I16(-150).I16(100).U32(0).U32(0).U32(0).U32(0).U32(0);

        int selection = (face.Italic ? 1 : 0) | (bold ? 0x20 : 0) | (style == 0 ? 0x40 : 0);
        var os2 = new Writer().U16(4).I16(characters.Count > 0 ? (int)glyphs.Values.Average(g => g.Advance) : 0)
            .U16(face.Weight).U16(face.Width).U16(embedding)
            .I16(1300).I16(1200).I16(0).I16(300).I16(1300).I16(1200).I16(0).I16(700).I16(100).I16(600).I16(0)
            .Bytes([2, 0, 0, 0, 0, 0, 0, 0, 0, 0]) // PANOSE: a text font, nothing more is known
            .U32(1 | 2).U32(0).U32(0).U32(0).Bytes("MPNT"u8).U16(selection)
            .U16(characters.Count > 0 ? characters[0] : 0).U16(characters.Count > 0 ? characters[^1] : 0)
            .I16(up).I16(-down).I16(0).U16(up).U16(down).U32(1).U32(0)
            .I16(TopOf('x')).I16(TopOf('H')).U16(0).U16(32).U16(2);

        var tables = new List<(string Tag, byte[] Data)>
        {
            ("OS/2", os2.ToArray()),
            ("cmap", CharacterMap(characters, index)),
            ("glyf", glyf.ToArray()),
            ("head", head.ToArray()),
            ("hhea", hhea.ToArray()),
            ("hmtx", hmtx.ToArray())
        };
        if (Kerning(kerning, index) is { } kern)
            tables.Add(("kern", kern));
        tables.Add(("loca", loca.ToArray()));
        tables.Add(("maxp", maxp.ToArray()));
        tables.Add(("name", Names(family, face)));
        tables.Add(("post", post.ToArray()));
        return Assemble(tables);

        int TopOf(char c) => glyphs.TryGetValue(c, out var g) && !g.IsEmpty
            ? Math.Max(0, g.Contours.SelectMany(p => p).Max(p => p.Y))
            : 0;
    }

    /// <summary>What shows for a character the font lacks: an empty frame.</summary>
    private static GlyphOutline Unknown()
    {
        var box = new GlyphOutline(1000);
        box.MoveTo(100, 0);
        box.LineTo(100, 1400);
        box.LineTo(900, 1400);
        box.LineTo(900, 0);
        box.MoveTo(200, 100);
        box.LineTo(800, 100);
        box.LineTo(800, 1300);
        box.LineTo(200, 1300);
        return box;
    }

    /// <summary>Format 4: one segment per run of characters whose glyphs follow each other.</summary>
    private static byte[] CharacterMap(List<char> characters, Dictionary<char, ushort> index)
    {
        var segments = new List<(int Start, int End, int Delta)>();
        foreach (char c in characters.Where(c => c != '\uFFFF'))
        {
            if (segments.Count > 0 && segments[^1].End == c - 1)
                segments[^1] = segments[^1] with { End = c };
            else
                segments.Add((c, c, index[c] - c));
        }
        segments.Add((0xFFFF, 0xFFFF, 1));

        int count = segments.Count;
        var (range, selector, shift) = Search(count, 2);
        var map = new Writer().U16(0).U16(1).U16(3).U16(1).U32(12)
            .U16(4).U16(16 + 8 * count).U16(0).U16(count * 2).U16(range).U16(selector).U16(shift);
        foreach (var s in segments) map.U16(s.End);
        map.U16(0);
        foreach (var s in segments) map.U16(s.Start);
        foreach (var s in segments) map.U16(s.Delta & 0xFFFF);
        foreach (var _ in segments) map.U16(0);
        return map.ToArray();
    }

    private static byte[]? Kerning(IReadOnlyDictionary<(char Left, char Right), int> kerning, Dictionary<char, ushort> index)
    {
        const int mostPairs = 10_000; // the table counts its bytes on 16 bits
        var pairs = kerning
            .Where(k => k.Value != 0 && index.ContainsKey(k.Key.Left) && index.ContainsKey(k.Key.Right))
            .Select(k => (Left: index[k.Key.Left], Right: index[k.Key.Right], k.Value))
            .Take(mostPairs)
            .OrderBy(k => k.Left).ThenBy(k => k.Right)
            .ToList();
        if (pairs.Count == 0) return null;
        var (range, selector, shift) = Search(pairs.Count, 6);
        var table = new Writer().U16(0).U16(1)
            .U16(0).U16(14 + 6 * pairs.Count).U16(1).U16(pairs.Count).U16(range).U16(selector).U16(shift);
        foreach (var (left, right, value) in pairs)
            table.U16(left).U16(right).I16(Math.Clamp(value, -UnitsPerEm, UnitsPerEm));
        return table.ToArray();
    }

    private static byte[] Names(string family, FontFace face)
    {
        string full = $"{family} {face.Name}";
        string postScript = new([.. $"{family}-{face.Name}".Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')]);
        (int Id, string Value)[] names =
        [
            (1, family), (2, face.Name), (3, "MiniPaint " + full), (4, full), (5, "Version 1.0"), (6, postScript)
        ];
        var header = new Writer().U16(0).U16(names.Length).U16(6 + 12 * names.Length);
        var text = new Writer();
        foreach (var (id, value) in names)
        {
            var bytes = Encoding.BigEndianUnicode.GetBytes(value);
            header.U16(3).U16(1).U16(0x409).U16(id).U16(bytes.Length).U16(text.Length);
            text.Bytes(bytes);
        }
        return header.Bytes(text.ToArray()).ToArray();
    }

    private static byte[] Assemble(List<(string Tag, byte[] Data)> tables)
    {
        var (range, selector, shift) = Search(tables.Count, 16);
        var directory = new Writer().U32(0x00010000).U16(tables.Count).U16(range).U16(selector).U16(shift);
        int offset = 12 + 16 * tables.Count;
        int headAt = 0;
        foreach (var (tag, data) in tables)
        {
            if (tag == "head") headAt = offset;
            directory.Bytes(Encoding.ASCII.GetBytes(tag)).U32(Checksum(data)).U32((uint)offset).U32((uint)data.Length);
            offset += (data.Length + 3) & ~3;
        }
        foreach (var (_, data) in tables)
            directory.Bytes(data).Pad();
        var file = directory.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(headAt + 8), unchecked(0xB1B0AFBA - Checksum(file)));
        return file;
    }

    /// <summary>The fields that help a binary search in a table.</summary>
    private static (int Range, int Selector, int Shift) Search(int count, int size)
    {
        int selector = (int)Math.Log2(count);
        int range = (1 << selector) * size;
        return (range, selector, count * size - range);
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i++)
            sum = unchecked(sum + ((uint)data[i] << (24 - 8 * (i % 4))));
        return sum;
    }

    /// <summary>Bytes in the order of font files: the high one first.</summary>
    private sealed class Writer
    {
        private readonly List<byte> _bytes = [];

        public int Length => _bytes.Count;
        public byte[] ToArray() => [.. _bytes];

        public Writer U8(int value) { _bytes.Add((byte)value); return this; }
        public Writer U16(int value) => U8(value >> 8).U8(value);
        public Writer I16(int value) => U16(Math.Clamp(value, short.MinValue, short.MaxValue));
        public Writer U32(uint value) => U16((int)(value >> 16)).U16((int)(value & 0xFFFF));
        public Writer Bytes(ReadOnlySpan<byte> value) { _bytes.AddRange(value); return this; }
        public Writer Pad() { while (_bytes.Count % 4 != 0) _bytes.Add(0); return this; }
    }
}
