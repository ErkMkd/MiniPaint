using System.Globalization;
using System.Text;
using MiniPaint.Core.Composition;
using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Project;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.PdfImport.Tests;

public sealed class PdfImportTests
{
    /// <summary>A page of 200 × 100 points drawn by Skia.</summary>
    private static byte[] Draw(Action<SKCanvas> draw, int pages = 1)
    {
        using var stream = new MemoryStream();
        using (var pdf = SKDocument.CreatePdf(stream))
        {
            for (int i = 0; i < pages; i++)
            {
                draw(pdf.BeginPage(200, 100));
                pdf.EndPage();
            }
            pdf.Close();
        }
        return stream.ToArray();
    }

    /// <summary>A PDF written by hand: a page of 200 × 100 points with Helvetica as /F.</summary>
    private static byte[] Write(string content, string page = "", string resources = "", string catalog = "", params string[] objects)
    {
        var parts = new List<string>
        {
            $"<</Type/Catalog/Pages 2 0 R {catalog}>>",
            "<</Type/Pages/Kids[3 0 R]/Count 1>>",
            $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 100]/Contents 4 0 R {page}/Resources<</Font<</F 5 0 R>> {resources}>>>>",
            $"<</Length {content.Length}>>stream\n{content}\nendstream",
            "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>"
        };
        parts.AddRange(objects);
        var file = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (int i = 0; i < parts.Count; i++)
        {
            offsets.Add(file.Length);
            file.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{parts[i]}\nendobj\n");
        }
        int xref = file.Length;
        file.Append(CultureInfo.InvariantCulture, $"xref\n0 {parts.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets) file.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        file.Append(CultureInfo.InvariantCulture, $"trailer<</Size {parts.Count + 1}/Root 1 0 R>>\nstartxref\n{xref}\n%%EOF");
        return Encoding.Latin1.GetBytes(file.ToString());
    }

    private static List<Layer> TextsOf(PdfImportResult result) => result.Pages[0].Layers.Where(l => l.IsText).ToList();

    private static List<string> StringsOf(PdfImportResult result) => TextsOf(result).Select(l => l.Text!.Content.Text).ToList();

    private static void DrawText(SKCanvas canvas, string text, float x, float y, float size, string family = "Arial", bool bold = false, SKColor? color = null)
    {
        using var typeface = SKTypeface.FromFamilyName(family, bold ? SKFontStyle.Bold : SKFontStyle.Normal);
        using var font = new SKFont(typeface, size) { LinearMetrics = true, Subpixel = true };
        using var paint = new SKPaint { Color = color ?? SKColors.Black };
        canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint);
    }

    /// <summary>The darkest place near a point of the page (in points) of the opened document.</summary>
    private static int Darkest(PaintDocument document, double x, double y, int around = 3)
    {
        using var image = CompositionEngine.Composite(document);
        int cx = (int)(x * document.Dpi / 72), cy = (int)(y * document.Dpi / 72), darkest = 255;
        for (int py = Math.Max(0, cy - around); py <= Math.Min(image.Height - 1, cy + around); py++)
            for (int px = Math.Max(0, cx - around); px <= Math.Min(image.Width - 1, cx + around); px++)
                darkest = Math.Min(darkest, image.PixelsReadOnly[image.Offset(px, py)]);
        return darkest;
    }

    [Fact]
    public void Page_HasItsSizeOnPaper_AWhiteBackground_AndIsSaved()
    {
        var result = PdfImporter.Load(Draw(c => DrawText(c, "Hello", 20, 40, 12)), "cv");
        var page = Assert.Single(result.Pages);
        Assert.Equal(("cv", 833, 417, 300.0, false), (page.Name, page.Width, page.Height, Math.Round(page.Dpi, 6), page.IsDirty));
        Assert.Null(page.ProjectPath);
        Assert.Equal("Background", page.Layers[0].Name);
        Assert.Equal(255, page.Layers[0].Pixels.PixelsReadOnly[0]);
        Assert.Equal(1, result.Texts);
    }

    [Fact]
    public void Lines_BecomeOneText_WithItsStyles_WhereTheyWere()
    {
        var result = PdfImporter.Load(Draw(c =>
        {
            DrawText(c, "Developer", 20, 30, 12, bold: true, color: new SKColor(200, 0, 0));
            DrawText(c, "Company", 20, 44.4f, 12);
            DrawText(c, "Since 2020", 20, 58.8f, 12);
        }), "cv");
        var layer = Assert.Single(TextsOf(result));
        var content = layer.Text!.Content;
        Assert.Equal("Developer\nCompany\nSince 2020", content.Text);
        Assert.Equal(2, content.Runs.Count);
        Assert.Equal(("Arial", 700, new TextColor(200, 0, 0)), (content.Style.FontFamily, content.Style.Weight, content.Style.Color));
        Assert.Equal(400, content.StyleAt(12).Weight);
        Assert.Equal(12 * 300 / 72.0, content.Style.Size, 0.02);
        Assert.Equal(TextAlign.Left, content.Style.Align);
        Assert.True(layer.Text.Matrix.IsIdentity);

        var layout = TextLayout.Create(content);
        double top = layer.OffsetY + layer.Text.AnchorY;
        Assert.Equal(20 * 300 / 72.0, layer.OffsetX + layer.Text.AnchorX, 0.1);
        double[] baselines = [30, 44.4, 58.8];
        for (int i = 0; i < 3; i++)
            Assert.Equal(baselines[i] * 300 / 72, top + layout.Lines[i].Baseline, 1.1);
    }

    [Fact]
    public void Columns_AndFarLines_StayApart()
    {
        var result = PdfImporter.Load(Draw(c =>
        {
            DrawText(c, "Left", 20, 30, 10);
            DrawText(c, "Right", 120, 30, 10);
            DrawText(c, "Below", 20, 80, 10);
        }), "cv");
        Assert.Equal(["Left", "Right", "Below"], StringsOf(result));
    }

    [Theory]
    [InlineData(TextAlign.Center)]
    [InlineData(TextAlign.Right)]
    public void Alignment_IsFound(TextAlign align)
    {
        using var font = new SKFont(SKTypeface.FromFamilyName("Arial"), 10) { LinearMetrics = true, Subpixel = true };
        var result = PdfImporter.Load(Draw(c =>
        {
            foreach (var (text, y) in new[] { ("A long first line", 30f), ("short", 42f), ("middle one", 54f) })
                DrawText(c, text, 150 - font.MeasureText(text) / (align == TextAlign.Center ? 2 : 1), y, 10);
        }), "cv");
        var content = Assert.Single(TextsOf(result)).Text!.Content;
        Assert.Equal(("A long first line\nshort\nmiddle one", align), (content.Text, content.Style.Align));
    }

    [Fact]
    public void LetterSpacing_IsKept_AndSpacesAreNotLost()
    {
        var result = PdfImporter.Load(Write(
            "BT /F 10 Tf 2.5 Tc 20 70 Td (CONTACT) Tj 0 Tc 0 -40 Td (A) Tj (     B) Tj ET"), "cv");
        var texts = TextsOf(result);
        Assert.Equal(["CONTACT", "A     B"], StringsOf(result));
        Assert.Equal(2.5 * 300 / 72, texts[0].Text!.Content.Style.LetterSpacing, 0.3);
        Assert.Equal(0, texts[1].Text!.Content.Style.LetterSpacing);
        Assert.Equal("Arial", texts[0].Text!.Content.Style.FontFamily); // for Helvetica
    }

    [Fact]
    public void ALineInPieces_IsReadAsOne()
    {
        // As browsers do, and MiniPaint: C, O… each in its own string, then two words without their space.
        var content = new StringBuilder("BT /F 10 Tf 20 70 Td ");
        double[] widths = [7.22, 7.78, 7.22, 6.11, 6.67, 7.22]; // Helvetica
        for (int i = 0; i < 7; i++)
            content.Append(CultureInfo.InvariantCulture, $"({"CONTACT"[i]}) Tj {(i < 6 ? widths[i] + 2.5 : 0)} 0 Td ");
        content.Append("ET BT /F 10 Tf 20 30 Td (Hello) Tj 25.3 0 Td (there) Tj ET");
        var texts = PdfImporter.Load(Write(content.ToString()), "cv");
        Assert.Equal(["CONTACT", "Hello there"], StringsOf(texts));
        Assert.Equal(2.5 * 300 / 72, TextsOf(texts)[0].Text!.Content.Style.LetterSpacing, 0.3);
    }

    [Fact]
    public void ExportedText_OpensTheSame_LetterSpacingIncluded()
    {
        using var workspace = new DocumentWorkspace(PaintDocument.CreateBlank("cv", 1000, 400, transparent: false, dpi: 300));
        workspace.BeginNewText(new TextStyle { FontFamily = "Arial", Size = 40, LetterSpacing = 10 }, 100, 100, 0);
        workspace.ActiveTextEdit!.Insert("GRAPHISME / AV");
        workspace.CommitTextEdit();
        using var stream = new MemoryStream();
        PdfExport.Write(workspace.Document, stream, "cv");
        var layer = Assert.Single(TextsOf(PdfImporter.Load(stream.ToArray(), "cv")));
        Assert.Equal("GRAPHISME / AV", layer.Text!.Content.Text);
        Assert.Equal(10, layer.Text.Content.Style.LetterSpacing, 0.5);
        Assert.Equal(workspace.Document.ActiveLayer!.Pixels.Width, layer.Pixels.Width, 3.0);
    }

    [Fact]
    public void HiddenText_IsLeftOut()
    {
        var result = PdfImporter.Load(Write(
            """
            BT /F 10 Tf 20 70 Td (Shown) Tj ET
            BT /F 10 Tf 3 Tr 20 50 Td (Invisible) Tj ET
            /OC /Off BDC BT /F 10 Tf 0 Tr 20 30 Td (Layer off) Tj ET EMC
            q /Clear gs /Links Do Q
            """,
            resources: "/Properties<</Off 6 0 R>>/ExtGState<</Clear<</ca 0>>>>/XObject<</Links 7 0 R>>",
            catalog: "/OCProperties<</OCGs[6 0 R]/D<</OFF[6 0 R]>>>>",
            objects:
            [
                "<</Type/OCG/Name(Off)>>",
                "<</Type/XObject/Subtype/Form/BBox[0 0 200 100]/Group<</S/Transparency>>/Resources<</Font<</F 5 0 R>>>>/Length 41>>stream\nBT /F 10 Tf 100 70 Td (http://link) Tj ET\nendstream"
            ]), "cv");
        Assert.Equal(["Shown"], StringsOf(result));
        Assert.Equal(3, result.HiddenTexts);
        Assert.Equal(2, result.Pages[0].Layers.Count); // and none of it became a drawing
    }

    [Fact]
    public void LinesRectanglesAndEllipses_BecomeShapes()
    {
        var result = PdfImporter.Load(Draw(c =>
        {
            using var fill = new SKPaint { Color = new SKColor(10, 120, 200), IsAntialias = true };
            using var line = new SKPaint { Color = SKColors.Red, Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true };
            c.DrawRect(10, 10, 60, 30, fill);
            c.DrawLine(100, 10, 100, 80, line);
            c.DrawOval(new SKRect(120, 20, 180, 60), fill);
            using var starBuilder = new SKPathBuilder();
            starBuilder.MoveTo(20, 60); starBuilder.LineTo(50, 90); starBuilder.LineTo(15, 85); starBuilder.Close();
            using var star = starBuilder.Detach();
            c.DrawPath(star, fill);
        }), "cv");
        var layers = result.Pages[0].Layers.Skip(1).ToList();
        Assert.Equal(["Rectangle 1", "Line 1", "Ellipse 1", "Drawing 1"], layers.Select(l => l.Name));
        const double scale = 300 / 72.0;
        var box = layers[0].Shape!.Content;
        Assert.Equal((ShapeKind.Rectangle, new TextColor(10, 120, 200), false), (box.Kind, box.Style.Fill, box.Style.HasStroke));
        Assert.Equal(60 * scale, box.Width, 0.1);
        var stroke = layers[1].Shape!.Content;
        Assert.Equal((ShapeKind.Line, 0.0), (stroke.Kind, stroke.Width));
        Assert.Equal(70 * scale, Math.Abs(stroke.Height), 0.1);
        Assert.Equal(2 * scale, stroke.Style.StrokeWidth, 0.05);
        Assert.Equal(ShapeKind.Ellipse, layers[2].Shape!.Content.Kind);
        Assert.False(layers[3].IsShape);
    }

    [Fact]
    public void WhatAShapeCannotShow_StaysAnImage()
    {
        // Dashes, and a rectangle cut by a clip.
        var result = PdfImporter.Load(Write(
            "q [6 6] 0 d 2 w 10 80 m 190 80 l S Q q 10 10 m 60 10 l 10 60 l h W n 0 0 1 rg 10 10 50 50 re f Q"), "cv");
        var layers = result.Pages[0].Layers.Skip(1).ToList();
        Assert.Equal(2, layers.Count);
        Assert.All(layers, l => Assert.False(l.IsShape));
        Assert.Equal(255, Darkest(result.Pages[0], 55, 45)); // past the clip: nothing
        Assert.Equal(0, Darkest(result.Pages[0], 20, 80));
    }

    [Fact]
    public void BlendModes_KeepTheirLook_AsOneImage()
    {
        var result = PdfImporter.Load(Write(
            "1 1 0 rg 0 0 200 100 re f /M gs 0 1 1 rg 50 0 100 100 re f",
            resources: "/ExtGState<</M<</BM/Multiply>>>>"), "cv");
        Assert.Equal(["Background", "Drawings"], result.Pages[0].Layers.Select(l => l.Name));
        using var image = CompositionEngine.Composite(result.Pages[0]);
        var p = image.PixelsReadOnly.Slice(image.Offset(400, 200), 3); // yellow × cyan
        Assert.True(p[0] < 10 && p[1] > 245 && p[2] < 10, $"{p[0]} {p[1]} {p[2]}");
    }

    [Theory]
    [InlineData("/Rotate 90", 417, 833)]
    [InlineData("/Rotate 180", 833, 417)]
    [InlineData("/CropBox[20 10 200 100]", 750, 375)]
    public void TurnedAndCroppedPages_ShowTheSame(string page, int width, int height)
    {
        var bytes = Write("BT /F 14 Tf 40 50 Td (Hamburg) Tj ET 0 0 0 rg 150 20 20 10 re f 3 w 30 20 m 60 40 l S", page);
        var document = PdfImporter.Load(bytes, "cv").Pages[0];
        Assert.Equal((width, height), (document.Width, document.Height));
        Assert.Equal(4, document.Layers.Count);

        using var expected = WholePage(bytes);
        using var actual = CompositionEngine.Composite(document);
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        // Helvetica is drawn by another font in PDFium: compared by blocks of 25 pixels.
        for (int y = 0; y + 25 <= height; y += 25)
            for (int x = 0; x + 25 <= width; x += 25)
                Assert.True(Math.Abs(Ink(expected, x, y) - Ink(actual, x, y)) < 0.3, $"at {x},{y}: {Ink(expected, x, y):0.00} {Ink(actual, x, y):0.00}");

        static double Ink(PixelBuffer image, int left, int top)
        {
            double ink = 0;
            for (int y = top; y < top + 25; y++)
                for (int x = left; x < left + 25; x++)
                    ink += 255 - image.PixelsReadOnly[image.Offset(x, y)];
            return ink / (25 * 25 * 255);
        }
    }

    private static unsafe PixelBuffer WholePage(byte[] bytes)
    {
        lock (Pdfium.Gate)
        {
            fixed (byte* data = bytes)
            {
                var pdf = Pdfium.FPDF_LoadMemDocument64(data, (nuint)bytes.Length, null);
                using var page = new PdfPage(pdf, 0, 300);
                page.ReadItems();
                var image = page.Render(page.Items, page.Area);
                ImageCodec.FlattenOntoWhite(image.PixelsReadOnly, image.Pixels);
                return image;
            }
        }
    }

    // --- Fonts ---

    /// <summary>A font no computer has: A is a full box, B a half one, and "AB" is tightened.</summary>
    private static byte[] TestFont(string family, int weight = 400)
    {
        var glyphs = new Dictionary<char, GlyphOutline> { [' '] = new(500), ['A'] = Box(1000, 1400), ['B'] = Box(1000, 700) };
        return FontFileBuilder.Build(family, new FontFace(weight, 5, false), glyphs, new Dictionary<(char, char), int> { [('A', 'B')] = -200 }, 1500, 500);

        static GlyphOutline Box(int width, int height)
        {
            var box = new GlyphOutline(width + 200);
            box.MoveTo(100, 0);
            box.LineTo(100, height);
            box.LineTo(100 + width, height);
            box.LineTo(100 + width, 0);
            return box;
        }
    }

    private static byte[] WithTestFont(string family, string text)
    {
        using var data = SKData.CreateCopy(TestFont(family));
        using var typeface = SKTypeface.FromData(data);
        Assert.NotNull(typeface);
        return Draw(c =>
        {
            using var font = new SKFont(typeface, 20) { LinearMetrics = true, Subpixel = true };
            using var paint = new SKPaint();
            c.DrawText(text, 20, 50, SKTextAlign.Left, font, paint);
        });
    }

    [Fact]
    public void FontThatIsNotInstalled_ComesFromTheFile_AndStaysInTheProject()
    {
        string family = "Zq Test " + (char)('A' + Random.Shared.Next(26)) + "bc";
        var result = PdfImporter.Load(WithTestFont(family, "AAB"), "cv");
        string used = Assert.Single(result.EmbeddedFonts);
        Assert.Empty(result.ReplacedFonts);
        var layer = Assert.Single(TextsOf(result));
        Assert.Equal(("AAB", used), (layer.Text!.Content.Text, layer.Text.Content.Style.FontFamily));
        Assert.True(layer.Text.Content.HasItsFonts);
        Assert.False(FontCatalog.IsInstalled(used));
        Assert.Contains(used, FontCatalog.Families);
        Assert.Equal("C", FontCatalog.MissingCharacters(used, "ABC"));
        // Boxes: 0.7 of the size high for A, 0.35 for B.
        const double scale = 300 / 72.0;
        Assert.Equal(0.7 * 20 * scale, layer.Pixels.Height, 3.0);
        Assert.Equal(0, Darkest(result.Pages[0], 27, 40));
        Assert.Equal(255, Darkest(result.Pages[0], 52, 40));

        string path = Path.Combine(Path.GetTempPath(), $"MiniPaint_{Guid.NewGuid():N}.minipaint");
        try
        {
            ProjectSerializer.Save(result.Pages[0], path);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(path))
            {
                Assert.NotNull(zip.GetEntry("fonts/font_000.ttf"));
                using var manifest = new StreamReader(zip.GetEntry("manifest.json")!.Open());
                Assert.Contains("\"version\": 8", manifest.ReadToEnd());
            }
            using var again = ProjectSerializer.Load(path);
            var text = again.Layers.Single(l => l.IsText);
            Assert.Equal(used, text.Text!.Content.Style.FontFamily); // the same font is not added twice
            using var stream = new MemoryStream();
            Assert.Equal(new PdfExportResult(1, 0), PdfExport.Write(again, stream, "cv"));
            // And out again: the exported PDF opens the same.
            var round = PdfImporter.Load(stream.ToArray(), "cv");
            Assert.Equal(["AAB"], StringsOf(round));
            Assert.Equal(layer.Pixels.Width, TextsOf(round)[0].Pixels.Width, 2.0);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("MJTAWA+AauxProBold", "Aaux Pro", 700, 5, false)]
    [InlineData("AauxProMedium", "Aaux Pro", 500, 5, false)]
    [InlineData("MyriadPro-Regular", "Myriad Pro", 400, 5, false)]
    [InlineData("MyriadPro-BoldCondIt", "Myriad Pro", 700, 3, true)]
    [InlineData("SourceSansPro-SemiBoldItalic", "Source Sans Pro", 600, 5, true)]
    [InlineData("Arial,BoldItalic", "Arial", 700, 5, true)]
    [InlineData("Pushkin", "Pushkin", 400, 5, false)]
    [InlineData("Bold", "Bold", 400, 5, false)]
    [InlineData("OpenSans-ExtraLight", "Open Sans", 200, 5, false)]
    public void FontNames_AreUnderstood(string name, string family, int weight, int width, bool italic)
    {
        var parsed = PdfFontName.Parse(name);
        Assert.Equal((family, new FontFace(weight, width, italic)), (parsed.Family, parsed.Face));
    }

    [Theory]
    [InlineData("ABCDEF+ArialMT", "Arial")]
    [InlineData("Arial-BoldMT", "Arial")]
    [InlineData("TimesNewRomanPS-BoldItalicMT", "Times New Roman")]
    [InlineData("Helvetica-Bold", "Arial")]
    [InlineData("SegoeUI-Semibold", "Segoe UI")]
    [InlineData("AauxProNotThere", null)]
    public void InstalledFonts_AreFoundByTheirNames(string name, string? family)
    {
        string? found = PdfFontName.Parse(name).InstalledFamily();
        if (name == "SegoeUI-Semibold") Assert.StartsWith(family!, found); // its own family on some computers
        else Assert.Equal(family, found);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)] // a reserved bit
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(8, true)]
    [InlineData(0x108, true)]
    public void LicenseBits_AreFollowed(int bits, bool editable) => Assert.Equal(editable, PdfFonts.AllowsEditing((ushort)bits));

    // --- Files ---

    [Fact]
    public void Pages_OpenApart_TheFirstTen()
    {
        var two = PdfImporter.Load(Draw(c => DrawText(c, "Hi", 20, 40, 12), pages: 2), "cv");
        Assert.Equal(["cv - page 1", "cv - page 2"], two.Pages.Select(p => p.Name));
        var many = PdfImporter.Load(Draw(c => DrawText(c, "Hi", 20, 40, 12), pages: 12), "cv", dpi: 72);
        Assert.Equal((10, 12), (many.Pages.Count, many.PageCount));
    }

    [Fact]
    public void WhatCannotBeOpened_SaysWhy()
    {
        Assert.Contains("not a PDF", Assert.Throws<PdfImportException>(() => PdfImporter.Load([1, 2, 3], "cv")).Message);
        Assert.Contains("not a PDF", Assert.Throws<PdfImportException>(() => PdfImporter.Load([], "cv")).Message);
        var notice = Write("BT /F 8 Tf 5 70 Td (This is an Adobe Illustrator File that was) Tj 0 -10 Td (saved without PDF Content.) Tj ET");
        Assert.Contains("Create PDF Compatible File", Assert.Throws<PdfImportException>(() => PdfImporter.Load(notice, "cv")).Message);
    }

    [Fact]
    public void EmptyPage_Opens()
    {
        var result = PdfImporter.Load(Write(""), "cv");
        Assert.Single(result.Pages[0].Layers);
        Assert.Equal(0, result.Texts);
    }

    [Theory]
    [InlineData("a.pdf", true)]
    [InlineData("a.AI", true)]
    [InlineData("a.png", false)]
    public void Extensions(string path, bool supported) => Assert.Equal(supported, PdfImporter.IsSupported(path));
}
