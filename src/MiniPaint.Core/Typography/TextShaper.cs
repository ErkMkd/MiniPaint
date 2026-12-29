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
/// </summary>
internal static class TextShaper
{
    /// <summary>Fonts kept ready (their layout tables stay in memory): enough for a screen of the font viewer.</summary>
    private const int CacheSize = 48;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<SKTypeface, LinkedListNode<Entry>> Cache = new();
    private static readonly LinkedList<Entry> Recent = new();

    // Spaced-out letters must stay separate letters.
    private static readonly Feature[] NoLigatures = [Off("liga"), Off("clig")];

    private sealed record Entry(SKTypeface Typeface, Face Face, Font Font);

    public static ShapedGlyph[] Shape(SKTypeface typeface, ReadOnlySpan<char> text, bool ligatures)
    {
        if (text.IsEmpty) return [];
        lock (Gate)
        {
            var font = FontFor(typeface);
            using var buffer = new HarfBuzzBuffer();
            buffer.AddUtf16(text);
            buffer.GuessSegmentProperties();
            buffer.Direction = Direction.LeftToRight;
            font.Shape(buffer, ligatures ? [] : NoLigatures);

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
}
