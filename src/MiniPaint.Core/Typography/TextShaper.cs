using System.Buffers;
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;
using HarfBuzzBuffer = HarfBuzzSharp.Buffer;

namespace MiniPaint.Core.Typography;

/// <param name="Glyph">Glyph index in the font.</param>
/// <param name="Cluster">Index, in the shaped text, of the first character this glyph stands for.</param>
/// <param name="Kerning">What the font adds to the glyph's own width here, in font units.</param>
internal readonly record struct ShapedGlyph(ushort Glyph, int Cluster, int Kerning, int OffsetX, int OffsetY);

/// <summary>
/// Turns characters into glyphs with HarfBuzz: kerning, ligatures, accents. Font units; left to right.
/// Latin letters keep one glyph each: in a PDF, simple readers find neither "finance" when its "fi" is one
/// glyph, nor "É" when it is an E and an accent. Only longer ligatures stay, as in fonts of icons typed by name.
/// </summary>
internal static class TextShaper
{
    /// <summary>Fonts kept ready (their layout tables stay in memory): enough for a screen of the font viewer.</summary>
    private const int CacheSize = 48;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<SKTypeface, LinkedListNode<Entry>> Cache = new();
    private static readonly LinkedList<Entry> Recent = new();

    private const int LongestLetterLigature = 3; // ffi

    private sealed record Entry(SKTypeface Typeface, Face Face, Font Font);

    /// <param name="ligatures">False for spaced-out letters: they must stay separate.</param>
    public static ShapedGlyph[] Shape(SKTypeface typeface, ReadOnlySpan<char> text, bool ligatures)
    {
        if (text.IsEmpty) return [];
        bool latin = !text.ContainsAnyExcept(PlainLatin);
        List<Feature> features = latin ? [Off("ccmp")] : [];
        if (!ligatures)
            features.AddRange([Off("liga"), Off("clig")]);
        var glyphs = Shape(typeface, text, features);
        if (!ligatures) return glyphs;

        int before = features.Count;
        SeparateLetters(glyphs, text, features);
        return features.Count > before ? Shape(typeface, text, features) : glyphs;
    }

    /// <summary>Text with nothing to combine: letters with their accents, digits, punctuation.</summary>
    private static readonly SearchValues<char> PlainLatin = SearchValues.Create(
        [.. Enumerable.Range(0, 0x250).Concat(Enumerable.Range(0x2010, 0x18)).Concat(Enumerable.Range(0x2030, 0x10))
            .Concat(Enumerable.Range(0x20A0, 0x20)).Append(0x2122).Select(c => (char)c)]);

    /// <summary>Turns ligatures off where they join a few letters, and only there.</summary>
    private static void SeparateLetters(ShapedGlyph[] glyphs, ReadOnlySpan<char> text, List<Feature> features)
    {
        for (int i = 0; i < glyphs.Length; i++)
        {
            int start = glyphs[i].Cluster;
            int length = (i + 1 < glyphs.Length ? glyphs[i + 1].Cluster : text.Length) - start;
            if (length is < 2 or > LongestLetterLigature) continue;
            bool letters = true;
            foreach (char c in text.Slice(start, length))
                letters &= c < 0x250 && char.IsLetter(c);
            if (letters)
                features.AddRange([Off("liga", start, start + length), Off("clig", start, start + length)]);
        }
    }

    private static ShapedGlyph[] Shape(SKTypeface typeface, ReadOnlySpan<char> text, List<Feature> features)
    {
        lock (Gate)
        {
            var font = FontFor(typeface);
            using var buffer = new HarfBuzzBuffer();
            buffer.AddUtf16(text);
            buffer.GuessSegmentProperties();
            buffer.Direction = Direction.LeftToRight;
            font.Shape(buffer, [.. features]);

            var infos = buffer.GetGlyphInfoSpan();
            var positions = buffer.GetGlyphPositionSpan();
            var glyphs = new ShapedGlyph[infos.Length];
            for (int i = 0; i < glyphs.Length; i++)
            {
                uint glyph = infos[i].Codepoint;
                glyphs[i] = new ShapedGlyph(
                    (ushort)glyph,
                    (int)infos[i].Cluster,
                    positions[i].XAdvance - font.GetHorizontalGlyphAdvance(glyph),
                    positions[i].XOffset,
                    positions[i].YOffset);
            }
            return glyphs;
        }
    }

    private static Font FontFor(SKTypeface typeface)
    {
        if (Cache.TryGetValue(typeface, out var node))
        {
            Recent.Remove(node);
            Recent.AddFirst(node);
            return node.Value.Font;
        }

        var face = new Face((_, tag) => TableOf(typeface, tag)!);
        var font = new Font(face);
        font.SetScale(typeface.UnitsPerEm, typeface.UnitsPerEm);
        font.SetFunctionsOpenType();
        Cache[typeface] = Recent.AddFirst(new Entry(typeface, face, font));

        if (Recent.Count > CacheSize)
        {
            var oldest = Recent.Last!.Value;
            Recent.RemoveLast();
            Cache.Remove(oldest.Typeface);
            oldest.Font.Dispose();
            oldest.Face.Dispose();
        }
        return font;
    }

    private static Blob? TableOf(SKTypeface typeface, Tag tag)
    {
        if (!typeface.TryGetTableData(tag, out var data) || data.Length == 0) return null;
        var memory = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, memory, data.Length);
        var blob = new Blob(memory, data.Length, MemoryMode.ReadOnly, () => Marshal.FreeHGlobal(memory));
        // The face takes the blob over and releases it; the managed wrapper must not release it again.
        GC.SuppressFinalize(blob);
        return blob;
    }

    private static Feature Off(string tag) => new(Tag.Parse(tag), 0);
    private static Feature Off(string tag, int start, int end) => new(Tag.Parse(tag), 0, (uint)start, (uint)end);
}
