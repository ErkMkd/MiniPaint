using System.Runtime.InteropServices;
using SkiaSharp;

namespace MiniPaint.Core.Typography;

/// <summary>
/// Fonts cut down to the glyphs a document uses, to embed in a PDF: a whole font can weigh megabytes.
/// Glyph numbers stay the same. Uses the subsetter of the HarfBuzz library that also shapes the text.
/// </summary>
internal static class FontSubset
{
    private const string Library = "libHarfBuzzSharp";

    // hb-subset.h
    private const uint RetainGlyphIds = 2;
    private const int DropTableTags = 3;

    /// <summary>Text is already shaped when it is drawn: its layout tables are of no use.</summary>
    private static readonly string[] DroppedTables = ["GSUB", "GPOS", "GDEF", "BASE", "JSTF", "kern", "DSIG", "meta", "PCLT", "LTSH", "VDMX", "hdmx"];

    /// <summary>Variable and color fonts are not embedded as they are: Skia turns their glyphs into drawings.</summary>
    private static readonly string[] KeptWhole = ["fvar", "COLR", "CBDT", "sbix", "SVG "];

    /// <summary>
    /// The smaller font, or null when the whole one must be used: the font does not allow it, or the
    /// result would not draw the same.
    /// </summary>
    public static SKTypeface? Create(SKTypeface typeface, IReadOnlyCollection<ushort> glyphs)
    {
        if (KeptWhole.Any(tag => typeface.TryGetTableData(Tag(tag), out var table) && table.Length > 0)) return null;
        if (!AllowsSubset(typeface)) return null;

        using var stream = typeface.OpenStream(out int index);
        if (stream is null || stream.Length <= 0) return null;
        var file = new byte[stream.Length];
        if (stream.Read(file, file.Length) != file.Length) return null;

        var data = Cut(file, (uint)index, glyphs);
        if (data is null || data.Length >= file.Length) return null;
        using var copy = SKData.CreateCopy(data);
        var subset = SKTypeface.FromData(copy);
        if (subset is not null && DrawsTheSame(typeface, subset, glyphs)) return subset;
        subset?.Dispose();
        return null;
    }

    /// <summary>The font's license bits (fsType): 0x0100 = embed whole only.</summary>
    private static bool AllowsSubset(SKTypeface typeface) =>
        typeface.TryGetTableData(Tag("OS/2"), out var os2) && os2.Length >= 10 && (os2[8] & 0x01) == 0;

    /// <summary>Bold or italic made up by Windows is not in the font file, for one.</summary>
    private static bool DrawsTheSame(SKTypeface whole, SKTypeface subset, IReadOnlyCollection<ushort> glyphs)
    {
        using var a = Plain(whole);
        using var b = Plain(subset);
        foreach (ushort glyph in glyphs)
        {
            if (Math.Abs(a.MeasureText([glyph]) - b.MeasureText([glyph])) > 0.01f) return false;
            using var pathA = a.GetGlyphPath(glyph);
            using var pathB = b.GetGlyphPath(glyph);
            if (pathA?.ToSvgPathData() != pathB?.ToSvgPathData()) return false;
        }
        return true;

        static SKFont Plain(SKTypeface typeface) =>
            new(typeface, 200) { Hinting = SKFontHinting.None, LinearMetrics = true, Subpixel = true };
    }

    private static unsafe byte[]? Cut(byte[] file, uint index, IReadOnlyCollection<ushort> glyphs)
    {
        fixed (byte* p = file)
        {
            IntPtr blob = 0, face = 0, input = 0, result = 0, output = 0;
            try
            {
                blob = hb_blob_create(p, (uint)file.Length, memoryMode: 1 /* read only */, 0, 0);
                face = hb_face_create(blob, index);
                input = hb_subset_input_create_or_fail();
                if (input == 0) return null;
                hb_subset_input_set_flags(input, RetainGlyphIds);
                var kept = hb_subset_input_glyph_set(input);
                foreach (ushort glyph in glyphs)
                    hb_set_add(kept, glyph);
                var dropped = hb_subset_input_set(input, DropTableTags);
                foreach (string tag in DroppedTables)
                    hb_set_add(dropped, Tag(tag));

                result = hb_subset_or_fail(face, input);
                if (result == 0) return null;
                output = hb_face_reference_blob(result);
                byte* data = hb_blob_get_data(output, out uint length);
                return data is null || length == 0 ? null : new ReadOnlySpan<byte>(data, (int)length).ToArray();
            }
            finally
            {
                if (output != 0) hb_blob_destroy(output);
                if (result != 0) hb_face_destroy(result);
                if (input != 0) hb_subset_input_destroy(input);
                if (face != 0) hb_face_destroy(face);
                if (blob != 0) hb_blob_destroy(blob);
            }
        }
    }

    private static uint Tag(string tag) => (uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]);

    [DllImport(Library)] private static extern unsafe IntPtr hb_blob_create(byte* data, uint length, int memoryMode, IntPtr userData, IntPtr destroy);
    [DllImport(Library)] private static extern unsafe byte* hb_blob_get_data(IntPtr blob, out uint length);
    [DllImport(Library)] private static extern void hb_blob_destroy(IntPtr blob);
    [DllImport(Library)] private static extern IntPtr hb_face_create(IntPtr blob, uint index);
    [DllImport(Library)] private static extern IntPtr hb_face_reference_blob(IntPtr face);
    [DllImport(Library)] private static extern void hb_face_destroy(IntPtr face);
    [DllImport(Library)] private static extern IntPtr hb_subset_input_create_or_fail();
    [DllImport(Library)] private static extern void hb_subset_input_set_flags(IntPtr input, uint flags);
    [DllImport(Library)] private static extern IntPtr hb_subset_input_glyph_set(IntPtr input);
    [DllImport(Library)] private static extern IntPtr hb_subset_input_set(IntPtr input, int which);
    [DllImport(Library)] private static extern void hb_subset_input_destroy(IntPtr input);
    [DllImport(Library)] private static extern IntPtr hb_subset_or_fail(IntPtr face, IntPtr input);
    [DllImport(Library)] private static extern void hb_set_add(IntPtr set, uint value);
}
