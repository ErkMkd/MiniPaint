using MiniPaint.Core.ColorMode;
using MiniPaint.Core.Composition;
using MiniPaint.Core.Document;
using MiniPaint.Core.Filters;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Project;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace MiniPaint.Core.Tests;

public class PdfExportTests
{
    private static readonly TextStyle Style = new() { FontFamily = "Arial", Size = 40, Color = new TextColor(10, 20, 30) };

    private static DocumentWorkspace NewPage(int width = 620, int height = 877, double dpi = 75) =>
        new(PaintDocument.CreateBlank("CV", width, height, transparent: false, dpi: dpi));

    private static Layer AddText(DocumentWorkspace ws, string text, double x = 60, double y = 80, TextStyle? style = null)
    {
        ws.BeginNewText(style ?? Style, x, y, 0);
        ws.ActiveTextEdit!.Insert(text);
        ws.CommitTextEdit();
        return ws.Document.ActiveLayer!;
    }

    private sealed record Exported(PdfExportResult Result, string Text, Page Page, (int Width, int Height)[] Images, long Length);

    private static Exported Export(DocumentWorkspace ws)
    {
        using var stream = new MemoryStream();
        var result = PdfExport.Write(ws.Document, stream, "Title of the file");
        var bytes = stream.ToArray();
        using var pdf = PdfDocument.Open(bytes);
        Assert.Equal(1, pdf.NumberOfPages);
        Assert.Equal("Title of the file", pdf.Information.Title);
        var page = pdf.GetPage(1);
        return new Exported(result, page.Text, page, page.GetImages().Select(i => (i.WidthInSamples, i.HeightInSamples)).ToArray(), bytes.Length);
    }

    [Fact]
    public void Page_HasThePrintSize_AndTextWhereItIs()
    {
        using var ws = NewPage();
        AddText(ws, "Curriculum");
        var pdf = Export(ws);

        double scale = 72 / 75.0;
        Assert.Equal(620 * scale, pdf.Page.Width, 1);
        Assert.Equal(877 * scale, pdf.Page.Height, 1);
        Assert.Equal(new PdfExportResult(1, 0), pdf.Result);
        Assert.Equal("Curriculum", pdf.Text);
        Assert.Empty(pdf.Images); // the white background is the page itself

        var first = pdf.Page.Letters[0];
        Assert.InRange(first.Location.X, 60 * scale - 1, 60 * scale + 1);
        double fromTop = pdf.Page.Height - first.Location.Y;
        Assert.InRange(fromTop, (80 + 25) * scale, (80 + 45) * scale); // baseline of a 40 px line that starts at 80
    }

    [Theory]
    [InlineData("Eric Martin — Développeur")]
    [InlineData("Été, garçon, œuvre, Zoë, 25 €")]
    [InlineData("office, affluent, first flight")]
    public void Text_IsReadableAsTyped(string text)
    {
        foreach (string family in new[] { "Arial", "Calibri", "Cambria", "Georgia", "Segoe UI" }.Where(FontCatalog.IsInstalled))
        {
            using var ws = NewPage();
            AddText(ws, text, style: Style with { FontFamily = family, Size = 24 });
            Assert.Equal(text, Export(ws).Text);
        }
    }

    /// <summary>Collections, variable, made up bold or italic, OpenType/CFF: all must stay text.</summary>
    [Theory]
    [InlineData("Cambria", 400, false)]
    [InlineData("Bahnschrift", 300, false)]
    [InlineData("Bahnschrift", 700, false)]
    [InlineData("Segoe UI Variable Text", 400, false)]
    [InlineData("Impact", 700, true)]
    [InlineData("Comic Sans MS", 900, true)]
    public void KindsOfFonts_StayText(string family, int weight, bool italic)
    {
        if (!FontCatalog.IsInstalled(family)) return;
        using var ws = NewPage();
        AddText(ws, "Studio 2026", style: Style with { FontFamily = family, Weight = weight, Italic = italic });
        var pdf = Export(ws);
        Assert.Equal("Studio 2026", pdf.Text);
        Assert.Equal(1, pdf.Result.LiveTexts);
    }

    [Fact]
    public void Fonts_AreCutDownToWhatIsUsed()
    {
        using var ws = NewPage();
        AddText(ws, "Short text");
        Assert.InRange(Export(ws).Length, 1_000, 60_000); // Arial alone is a megabyte
    }

    [Fact]
    public void Content_AboveAndBelowText_KeepsTheOrder()
    {
        using var ws = NewPage();
        AddText(ws, "below");
        var box = new PixelBuffer(50, 50);
        box.FillRect(0, 0, 50, 50, 200, 0, 0, 128);
        ws.Document.AddLayer(new Layer("Box", box, 300, 300));
        AddText(ws, "above", y: 200);

        var pdf = Export(ws);
        Assert.Equal(new PdfExportResult(2, 0), pdf.Result);
        Assert.Equal("belowabove", pdf.Text);
        Assert.Equal((50, 50), Assert.Single(pdf.Images)); // only the part that shows
    }

    [Fact]
    public void TextThatNeedsItsPixels_IsAnImage_ButStillFound()
    {
        // filter, mask, blend mode, blend mode above, palette
        Action<DocumentWorkspace, Layer>[] cases =
        [
            (_, text) => text.Filters = [new BrightnessContrastFilter(20, 0)],
            (ws, _) => ws.AddLayerMask(),
            (_, text) => text.BlendMode = BlendMode.Multiply,
            (ws, _) =>
            {
                var top = new PixelBuffer(620, 877);
                top.FillRect(0, 0, 620, 877, 255, 230, 200, 255);
                ws.Document.AddLayer(new Layer("Tint", top) { BlendMode = BlendMode.Multiply });
            },
            (ws, _) => ws.Document.ColorSettings.Mode = ColorModeKind.Indexed
        ];
        foreach (var change in cases)
        {
            using var ws = NewPage();
            var text = AddText(ws, "Studio");
            change(ws, text);
            var pdf = Export(ws);
            Assert.Equal(new PdfExportResult(0, 1), pdf.Result);
            Assert.Equal("Studio", pdf.Text);
            Assert.Single(pdf.Images);
        }
    }

    [Fact]
    public void Shapes_AreDrawn_NotImages()
    {
        using var ws = NewPage();
        Add(new ShapeContent(ShapeKind.Rectangle, 200, 877, new ShapeStyle { Fill = new TextColor(30, 60, 90) }), 0, 0);
        Add(new ShapeContent(ShapeKind.Rectangle, 100, 20, new ShapeStyle { CornerRadius = 10, HasStroke = true }), 20, 40).Opacity = 0.5f;
        Add(new ShapeContent(ShapeKind.Line, 300, 0, new ShapeStyle { StrokeWidth = 2 }), 250, 100);
        AddText(ws, "Studio", x: 250, y: 120);
        var pdf = Export(ws);
        Assert.Empty(pdf.Images);
        Assert.Equal("Studio", pdf.Text);
        var column = pdf.Page.Paths.First(p => p.IsFilled && p.GetBoundingRectangle() is { Width: > 150 and < 250 }).GetBoundingRectangle()!.Value;
        Assert.Equal((0, 200 * 72 / 75.0), (Math.Round(column.Left, 3), Math.Round(column.Width, 3)));

        // A mask changes the pixels of a shape: it becomes an image.
        ws.SelectLayer(ws.Document.Layers[1]);
        ws.AddLayerMask();
        Assert.Single(Export(ws).Images);

        Layer Add(ShapeContent content, double x, double y)
        {
            var layer = new Layer("Shape", 1, 1);
            layer.SetShape(new PlacedShape(content, x, y, TextMatrix.Identity));
            ws.Document.AddLayer(layer);
            return layer;
        }
    }

    [Fact]
    public void HiddenText_IsNotInThePdf()
    {
        using var ws = NewPage();
        AddText(ws, "secret").IsVisible = false;
        AddText(ws, "ghost").Opacity = 0;
        AddText(ws, "shown");
        Assert.Equal("shown", Export(ws).Text);
    }

    [Fact]
    public void Text_InAGroup_StaysText_UnlessTheGroupChangesIt()
    {
        using var ws = NewPage();
        var text = AddText(ws, "grouped");
        ws.GroupNode(text, "Group");
        Assert.Equal(new PdfExportResult(1, 0), Export(ws).Result);

        text.Parent!.Opacity = 0.5f;
        var faded = Export(ws);
        Assert.Equal(new PdfExportResult(0, 1), faded.Result);
        Assert.Equal("grouped", faded.Text);
    }

    [Fact]
    public void EmptyDocument_IsAnEmptyPage()
    {
        using var ws = new DocumentWorkspace(PaintDocument.CreateBlank("d", 100, 50));
        var pdf = Export(ws);
        Assert.Empty(pdf.Images);
        Assert.Equal("", pdf.Text);
        Assert.Equal(100, pdf.Page.Width, 3);
    }

    [Fact]
    public void Save_ReplacesTheFile_AndLeavesItWhenItIsInUse()
    {
        var path = Path.Combine(Path.GetTempPath(), $"minipaint_pdf_{Guid.NewGuid():N}.pdf");
        try
        {
            using var ws = NewPage();
            AddText(ws, "first");
            ws.ExportPdf(path);
            AddText(ws, "second", y: 200);
            ws.ExportPdf(path);
            using (var pdf = PdfDocument.Open(path))
            {
                Assert.Equal("firstsecond", pdf.GetPage(1).Text);
                Assert.Equal(Path.GetFileNameWithoutExtension(path), pdf.Information.Title);
            }

            var before = File.ReadAllBytes(path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsAny<Exception>(() => ws.ExportPdf(path));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
