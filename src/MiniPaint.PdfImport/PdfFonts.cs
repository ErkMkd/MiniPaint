using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.PdfImport;

/// <summary>A font of the PDF, and the one its text gets here.</summary>
internal sealed class PdfFont(PdfFontName name)
{
    public PdfFontName Name { get; } = name;

    /// <summary>The characters the PDF has of it. Null for one it neither draws nor lacks a width for.</summary>
    public Dictionary<char, GlyphOutline> Glyphs { get; } = new();

    /// <summary>Space added between two characters, in font sizes, each time it was seen.</summary>
    public Dictionary<(char Left, char Right), List<double>> Pairs { get; } = new();

    public double Ascent { get; set; }
    public double Descent { get; set; }
    public ushort Embedding { get; set; }

    /// <summary>The letters are in the PDF, and may be edited with.</summary>
    public bool IsEmbedded { get; set; }

    /// <summary>Text that shows is written in it.</summary>
    public bool IsUsed { get; set; }

    /// <summary>Set by <see cref="PdfFonts.Resolve"/>.</summary>
    public string Family { get; set; } = FontCatalog.DefaultFamily;
    public FontFace Face { get; set; } = name.Face;

    /// <summary>Width of a space in the font the text gets, in font sizes. For after <see cref="PdfFonts.Resolve"/>.</summary>
    public double SpaceWidth => _spaceWidth ??= (WidthOf("n n") - WidthOf("nn")) / 1000;
    private double? _spaceWidth;

    private double WidthOf(string text) =>
        TextLayout.Create(new TextContent(text, new TextStyle { FontFamily = Family, Size = 1000 }.WithFace(Face))).Lines[0].Width;

    /// <summary>The letters come from the PDF: the spaces between them are kept in the font itself.</summary>
    public bool IsBuilt { get; set; }
}

/// <summary>The fonts of a PDF: which are installed, and new ones made of the letters it has of the others.</summary>
internal sealed class PdfFonts
{
    private const double Units = FontFileBuilder.UnitsPerEm;

    private readonly Dictionary<string, PdfFont> _byName = new();
    private readonly Dictionary<IntPtr, PdfFont> _byHandle = new();
    private readonly Dictionary<(IntPtr, uint), (double Advance, bool IsDrawn)> _characters = new();

    public IEnumerable<PdfFont> Used => _byName.Values.Where(f => f.IsUsed);

    /// <summary>Handles only hold for the page they were read from.</summary>
    public void ForgetHandles()
    {
        _byHandle.Clear();
        _characters.Clear();
    }

    /// <summary>The parts of one font in several places of a PDF come together.</summary>
    public PdfFont Get(IntPtr handle)
    {
        if (_byHandle.TryGetValue(handle, out var font)) return font;
        var name = PdfFontName.Parse(Pdfium.BaseFontName(handle));
        if (!name.SaysWeight && Pdfium.FPDFFont_GetWeight(handle) is >= 600 and <= 950 and var weight)
            name = name with { Face = name.Face with { Weight = weight } };
        const int italicFlag = 1 << 6;
        if (!name.Face.Italic && (Pdfium.FPDFFont_GetFlags(handle) & italicFlag) != 0)
            name = name with { Face = name.Face with { Italic = true } };

        if (!_byName.TryGetValue(name.FullName, out font))
            _byName[name.FullName] = font = new PdfFont(name);
        if (Pdfium.FPDFFont_GetAscent(handle, 1, out float ascent) != 0 && ascent is > 0 and < 3)
            font.Ascent = Math.Max(font.Ascent, ascent);
        if (Pdfium.FPDFFont_GetDescent(handle, 1, out float descent) != 0 && descent is < 0 and > -3)
            font.Descent = Math.Max(font.Descent, -descent);
        if (Pdfium.FPDFFont_GetIsEmbedded(handle) == 1)
        {
            font.Embedding = EmbeddingOf(handle);
            font.IsEmbedded = AllowsEditing(font.Embedding);
        }
        return _byHandle[handle] = font;
    }

    /// <summary>Width of a character, in font sizes, and whether the PDF can draw it.</summary>
    /// <param name="shownWidth">
    /// Its width on the page, for when the font does not tell: a character can have several codes, some without a width.
    /// </param>
    public (double Advance, bool IsDrawn) Measure(IntPtr handle, uint character, double shownWidth)
    {
        if (_characters.TryGetValue((handle, character), out var known)) return known;
        var font = Get(handle);
        Pdfium.FPDFFont_GetGlyphWidth(handle, character, 1000, out float width);
        if (width <= 0) width = (float)(shownWidth * 1000);
        var outline = new GlyphOutline(width / 1000.0 * Units);
        var path = Pdfium.FPDFFont_GetGlyphPath(handle, character, 1);
        int count = path == 0 ? 0 : Pdfium.FPDFGlyphPath_CountGlyphSegments(path);
        var control = new List<(double X, double Y)>();
        for (int i = 0; i < count; i++)
        {
            var segment = Pdfium.FPDFGlyphPath_GetGlyphPathSegment(path, i);
            Pdfium.FPDFPathSegment_GetPoint(segment, out float emX, out float emY); // in font sizes
            double x = emX * Units, y = emY * Units;
            switch (Pdfium.FPDFPathSegment_GetType(segment))
            {
                case Pdfium.MoveTo: outline.MoveTo(x, y); break;
                case Pdfium.LineTo: outline.LineTo(x, y); break;
                case Pdfium.BezierTo:
                    control.Add((x, y));
                    if (control.Count < 3) break;
                    outline.CurveTo(control[0].X, control[0].Y, control[1].X, control[1].Y, x, y);
                    control.Clear();
                    break;
            }
        }
        bool isSpace = character <= char.MaxValue && char.IsWhiteSpace((char)character);
        bool isDrawn = isSpace || !outline.IsEmpty;
        if (character is > 32 and <= char.MaxValue && isDrawn || isSpace && width > 0)
        {
            if (!font.Glyphs.TryGetValue((char)character, out var other) || other.IsEmpty && !outline.IsEmpty)
                font.Glyphs[(char)character] = outline;
        }
        return _characters[(handle, character)] = (width / 1000.0, isDrawn);
    }

    /// <summary>Choose a font for all that are used, and add the ones made of the letters of the PDF to the catalog.</summary>
    public void Resolve()
    {
        foreach (var font in Used)
        {
            if (font.Name.InstalledFamily() is not { } family) continue;
            var face = FontCatalog.ClosestFace(family, font.Name.Face);
            if (font.IsEmbedded && !Matches(font, family, face)) continue;
            (font.Family, font.Face) = (family, face);
        }

        var built = Used.Where(f => f.Family == FontCatalog.DefaultFamily && f.Name.InstalledFamily() != f.Family)
            .Where(f => f.IsEmbedded && f.Glyphs.Values.Any(g => !g.IsEmpty)).ToList();
        var files = new List<EmbeddedFont>();
        foreach (var family in built.GroupBy(f => f.Name.Family))
        {
            // Same line height for all styles, so a bold word does not move the lines.
            double ascent = family.Max(f => f.Ascent), descent = family.Max(f => f.Descent);
            if (ascent + descent < 0.5) (ascent, descent) = (0.95, 0.25);
            foreach (var face in family.GroupBy(f => f.Name.Face))
            {
                var glyphs = new Dictionary<char, GlyphOutline>();
                foreach (var (c, outline) in face.SelectMany(f => f.Glyphs))
                {
                    if (!glyphs.TryGetValue(c, out var other) || other.IsEmpty) glyphs[c] = outline;
                }
                var pairs = face.SelectMany(f => f.Pairs).GroupBy(p => p.Key)
                    .ToDictionary(g => g.Key, g => (int)Math.Round(Median(g.SelectMany(p => p.Value)) * Units));
                files.Add(new EmbeddedFont(family.Key, face.Key, FontFileBuilder.Build(
                    family.Key, face.Key, glyphs, pairs, ascent * Units, descent * Units, face.First().Embedding)));
            }
        }
        var names = FontCatalog.AddEmbedded(files);
        foreach (var font in built)
        {
            string name = names[font.Name.Family];
            if (!FontCatalog.IsEmbedded(name)) continue; // the file was refused: the default font is used
            (font.Family, font.Face, font.IsBuilt) = (name, font.Name.Face, true);
        }
    }

    /// <summary>
    /// The installed font has all the characters, with the same widths: another version, or another font of the
    /// same name, would move the text.
    /// </summary>
    private static bool Matches(PdfFont font, string family, FontFace face)
    {
        string text = string.Concat(font.Glyphs.Keys);
        if (FontCatalog.MissingCharacters(family, face, text).Length > 0) return false;
        double difference = 0;
        int count = 0;
        foreach (var (c, outline) in font.Glyphs)
        {
            if (char.IsWhiteSpace(c)) continue;
            var layout = TextLayout.Create(new TextContent(c.ToString(), new TextStyle { FontFamily = family, Size = 1000 }.WithFace(face)));
            difference += Math.Abs(layout.Lines[0].Width / 1000 - outline.Advance / Units);
            count++;
        }
        return count == 0 || difference / count < 0.02;
    }

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
    }

    /// <summary>The license bits in the font file (fsType); 0 when the PDF left them out.</summary>
    private static unsafe ushort EmbeddingOf(IntPtr handle)
    {
        if (Pdfium.FPDFFont_GetFontData(handle, null, 0, out nuint length) == 0 || length is 0 or > 100_000_000) return 0;
        var data = new byte[length];
        fixed (byte* p = data)
        {
            if (Pdfium.FPDFFont_GetFontData(handle, p, length, out _) == 0) return 0;
        }
        using var copy = SKData.CreateCopy(data);
        using var typeface = SKTypeface.FromData(copy);
        const uint os2 = 0x4F532F32;
        return typeface is not null && typeface.TryGetTableData(os2, out var table) && table.Length >= 10
            ? (ushort)(table[8] << 8 | table[9])
            : (ushort)0;
    }

    /// <summary>
    /// "Restricted" (2) and "preview and print" (4) fonts are only there to be looked at; "editable" is 8, no limit 0.
    /// The lowest bit is reserved: it says nothing.
    /// </summary>
    internal static bool AllowsEditing(ushort embedding) => (embedding & 0x000E) is var usage && (usage == 0 || (usage & 0x0008) != 0);
}
