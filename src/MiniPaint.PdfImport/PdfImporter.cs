using MiniPaint.Core.Composition;
using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.PdfImport;

/// <summary>Says why a file could not be opened, in words for the user.</summary>
public sealed class PdfImportException(string message) : Exception(message);

/// <param name="PageCount">Pages in the file; only the first <see cref="PdfImporter.MostPages"/> are opened.</param>
/// <param name="Texts">Editable texts.</param>
/// <param name="HiddenTexts">Texts the page does not show (invisible links, a hidden layer): left out.</param>
/// <param name="EmbeddedFonts">Fonts that are not installed: text uses the letters the file has of them.</param>
/// <param name="ReplacedFonts">Fonts that are neither installed nor in the file.</param>
public sealed record PdfImportResult(
    IReadOnlyList<PaintDocument> Pages, int PageCount, int Texts, int HiddenTexts,
    IReadOnlyList<string> EmbeddedFonts, IReadOnlyList<string> ReplacedFonts);

/// <summary>
/// Opens the pages of a PDF, or of an Illustrator file, as documents to edit: text becomes text layers, lines, rectangles
/// and ellipses become shapes, the rest images. Everything else a page can hold (links, scripts, forms) is lost.
/// </summary>
public static class PdfImporter
{
    public const double DefaultDpi = 300;
    public const int MostPages = 10;

    /// <summary>Past these, a page is a map or a technical drawing: its drawings make one image.</summary>
    private const int MostDrawings = 2000, MostLayers = 200;

    private const long MostPixels = 100_000_000;

    public static bool IsSupported(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".ai", StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="dpi">Resolution of the documents; lower for a page too large for it.</param>
    public static PdfImportResult Load(string path, double dpi = DefaultDpi)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Load(File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path), dpi);
    }

    public static unsafe PdfImportResult Load(byte[] file, string name, double dpi = DefaultDpi)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(name);
        lock (Pdfium.Gate)
        {
            fixed (byte* data = file)
            {
                var pdf = Pdfium.FPDF_LoadMemDocument64(data, (nuint)file.Length, null);
                if (pdf == 0) throw new PdfImportException(Pdfium.FPDF_GetLastError() switch
                {
                    Pdfium.ErrorPassword => "This PDF is protected by a password.",
                    Pdfium.ErrorSecurity => "This PDF is protected in a way MiniPaint cannot open.",
                    _ => "This file is not a PDF, or it is damaged. Save an Illustrator file with “Create PDF Compatible File”."
                });
                try
                {
                    return Load(pdf, name, dpi);
                }
                finally
                {
                    Pdfium.FPDF_CloseDocument(pdf);
                }
            }
        }
    }

    private static PdfImportResult Load(IntPtr pdf, string name, double dpi)
    {
        int count = Pdfium.FPDF_GetPageCount(pdf);
        if (count <= 0) throw new PdfImportException("This PDF has no pages.");
        var pages = new List<PdfPage>();
        var documents = new List<PaintDocument>();
        try
        {
            // The fonts are put together from all pages, then the pages are built with them.
            var fonts = new PdfFonts();
            int hidden = 0;
            var texts = new List<Dictionary<PdfItem, List<PdfChar>>>();
            for (int i = 0; i < Math.Min(count, MostPages); i++)
            {
                var page = OpenPage(pdf, i, dpi);
                pages.Add(page);
                page.ReadItems();
                texts.Add(page.ReadTexts(fonts));
                page.TurnOff();
                hidden += RemoveHidden(page, texts[i]);
                foreach (var c in texts[i].Values.SelectMany(t => t)) c.Font.IsUsed = true;
                fonts.ForgetHandles();
            }
            if (count == 1 && IsIllustratorNotice(texts[0]))
                throw new PdfImportException("This Illustrator file has no PDF part. Save it again in Illustrator with “Create PDF Compatible File”.");
            fonts.Resolve();

            int shown = 0;
            for (int i = 0; i < pages.Count; i++)
            {
                var (document, layers) = Build(pages[i], texts[i], count == 1 ? name : $"{name} - page {i + 1}", dpi);
                documents.Add(document);
                shown += layers;
            }
            return new PdfImportResult(documents, count, shown, hidden,
                [.. fonts.Used.Where(f => f.IsBuilt).Select(f => f.Family).Distinct()],
                [.. fonts.Used.Where(f => !f.IsBuilt && f.Name.InstalledFamily() is null).Select(f => f.Name.Family).Distinct()]);
        }
        catch
        {
            foreach (var document in documents) document.Dispose();
            throw;
        }
        finally
        {
            foreach (var page in pages) page.Dispose();
        }
    }

    private static PdfPage OpenPage(IntPtr pdf, int index, double dpi)
    {
        var page = new PdfPage(pdf, index, dpi);
        long pixels = (long)page.Width * page.Height;
        if (pixels <= MostPixels) return page;
        page.Dispose();
        return new PdfPage(pdf, index, Math.Max(PrintSize.MinDpi, Math.Floor(dpi * Math.Sqrt((double)MostPixels / pixels))));
    }

    /// <summary>What Illustrator puts in the PDF part of a file saved without one.</summary>
    private static bool IsIllustratorNotice(Dictionary<PdfItem, List<PdfChar>> texts)
    {
        string text = string.Concat(texts.Values.SelectMany(t => t).Where(c => !c.IsSpace).Select(c => c.Text));
        return text.Contains("AdobeIllustratorFilethatwassavedwithoutPDFContent", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Empty the texts the page does not show; they stay in the list, so they are not taken for drawings. Returns how many
    /// had something to read.
    /// </summary>
    private static int RemoveHidden(PdfPage page, Dictionary<PdfItem, List<PdfChar>> texts)
    {
        int count = 0;
        foreach (var (item, text) in texts)
        {
            if (page.IsVisible(item)) continue;
            if (text.Exists(c => !c.IsSpace)) count++;
            text.Clear();
        }
        return count;
    }

    private static (PaintDocument Document, int Texts) Build(
        PdfPage page, Dictionary<PdfItem, List<PdfChar>> texts, string name, double dpi)
    {
        var document = new PaintDocument(name, page.Width, page.Height) { Dpi = page.Scale * PrintSize.PointsPerInch };
        try
        {
            var paper = new Layer("Background", page.Width, page.Height);
            paper.Pixels.Clear(255, 255, 255, 255);
            document.AddLayer(paper);

            var blocks = PdfText.Assemble(texts.Values, tolerance: Math.Max(1.01, 0.3 * page.Scale));

            var layers = Drawings(page, page.Items.Where(i => !texts.ContainsKey(i)).ToList());
            foreach (var block in blocks)
            {
                var layer = new Layer(LayerText.NameFor(block.Content), 1, 1);
                layer.SetText(block.Content, block.X, block.Y, block.Matrix);
                layers.Add((layer, block.Order));
            }
            foreach (var (layer, _) in layers.OrderBy(l => l.Order))
                document.AddLayer(layer);
            document.IsDirty = false;
            return (document, blocks.Count);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <summary>The layers of everything but text, or a single image when layers cannot show the same (blend modes…).</summary>
    private static List<(Layer Layer, int Order)> Drawings(PdfPage page, List<PdfItem> items)
    {
        if (items.Count == 0) return [];
        if (items.Count <= MostDrawings)
        {
            var layers = Separate(page, items);
            if (layers.Count <= MostLayers && LooksRight(page, items, layers)) return layers;
            foreach (var (layer, _) in layers) layer.Dispose();
        }
        using var whole = page.Render(items, page.Area);
        return ToLayer(whole, page.Area, "Drawings") is { } single ? [(single, 0)] : [];
    }

    private static List<(Layer Layer, int Order)> Separate(PdfPage page, List<PdfItem> items)
    {
        var layers = new List<(Layer Layer, int Order)>();
        var numbers = new Dictionary<string, int>();
        // Paths that touch, drawn one after the other, are one picture (an icon, a logo).
        var group = new List<PdfItem>();
        PixelArea groupArea = default;
        foreach (var item in items)
        {
            var area = page.AreaOf(item);
            if (area.IsEmpty) continue;
            if (page.ShapeOf(item) is { } shape && ToLayer(page, item, area, shape) is { } drawn)
            {
                Finish();
                Add(drawn, shape.Content.Kind.ToString(), item.Order);
                continue;
            }
            bool isPath = item.Type == Pdfium.Path;
            if (!isPath || group.Count > 0 && groupArea.And(area).IsEmpty) Finish();
            groupArea = group.Count == 0 ? area : groupArea.With(area);
            group.Add(item);
            if (!isPath) Finish();
        }
        Finish();
        return layers;

        void Finish()
        {
            if (group.Count == 0) return;
            using (var pixels = page.Render(group, groupArea))
            {
                string kind = group[0].Type switch
                {
                    Pdfium.Image => "Image",
                    Pdfium.Shading => "Gradient",
                    Pdfium.Form => "Group",
                    _ => "Drawing"
                };
                if (ToLayer(pixels, groupArea, kind) is { } layer)
                    Add(layer, kind, group[^1].Order);
            }
            group.Clear();
        }

        void Add(Layer layer, string kind, int order)
        {
            int number = numbers[kind] = numbers.GetValueOrDefault(kind) + 1;
            layer.Name = $"{kind} {number}";
            layers.Add((layer, order));
        }
    }

    private static Layer? ToLayer(PixelBuffer pixels, PixelArea area, string name) =>
        PixelOps.CropToOpaqueContent(pixels, out int x, out int y) is { } cropped
            ? new Layer(name, cropped, area.Left + x, area.Top + y)
            : null;

    /// <summary>The shape as a layer, if it is what the PDF shows; null when it is not, or when nothing shows.</summary>
    private static Layer? ToLayer(PdfPage page, PdfItem item, PixelArea area, PlacedShape shape)
    {
        var layer = new Layer("", 1, 1);
        layer.SetShape(shape);
        using var expected = page.Render([item], area);
        if (IsSamePicture(expected, area, layer)) return layer;
        layer.Dispose();
        return null;
    }

    /// <summary>
    /// What is solid in one is there in the other, in the same color. Edges can be a pixel apart: shapes are drawn on
    /// whole pixels.
    /// </summary>
    private static bool IsSamePicture(PixelBuffer expected, PixelArea area, Layer layer)
    {
        var a = expected.PixelsReadOnly;
        var b = layer.Pixels.PixelsReadOnly;
        int solid = 0;
        for (int i = 3; i < a.Length; i += 4) solid = Math.Max(solid, a[i]);
        if (solid == 0) return false;
        solid = Math.Max(1, solid * 4 / 5);

        var drawn = new PixelArea(layer.OffsetX, layer.OffsetY, layer.OffsetX + layer.Pixels.Width, layer.OffsetY + layer.Pixels.Height);
        var both = drawn.With(area).And(area.Grown(2));
        for (int y = both.Top; y < both.Bottom; y++)
        {
            for (int x = both.Left; x < both.Right; x++)
            {
                int here = AlphaIn(a, area, x, y), there = AlphaIn(b, drawn, x, y);
                if (here >= solid && !Touches(b, drawn, x, y) || there >= solid && !Touches(a, area, x, y) && Inside(area, x, y)) return false;
                if (here < solid || there < solid) continue;
                int p = ((y - area.Top) * area.Width + x - area.Left) * 4, q = ((y - drawn.Top) * drawn.Width + x - drawn.Left) * 4;
                for (int k = 0; k < 4; k++)
                    if (Math.Abs(a[p + k] - b[q + k]) > (k == 3 ? 60 : 12)) return false;
            }
        }
        return true;

        static bool Inside(PixelArea box, int x, int y) => x > box.Left && y > box.Top && x < box.Right - 1 && y < box.Bottom - 1;

        static int AlphaIn(ReadOnlySpan<byte> pixels, PixelArea box, int x, int y) =>
            x < box.Left || y < box.Top || x >= box.Right || y >= box.Bottom
                ? 0
                : pixels[((y - box.Top) * box.Width + x - box.Left) * 4 + 3];

        static bool Touches(ReadOnlySpan<byte> pixels, PixelArea box, int x, int y)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (AlphaIn(pixels, box, x + dx, y + dy) > 0) return true;
            return false;
        }
    }

    /// <summary>
    /// The layers together give the picture of the page without its text. A pixel is wrong when nothing like it is
    /// next to its place in the other picture: edges can be a pixel apart.
    /// </summary>
    private static bool LooksRight(PdfPage page, List<PdfItem> items, List<(Layer Layer, int Order)> layers)
    {
        using var expected = page.Render(items, page.Area);
        ImageCodec.FlattenOntoWhite(expected.PixelsReadOnly, expected.Pixels);
        using var document = new PaintDocument("", page.Width, page.Height);
        foreach (var (layer, _) in layers)
            document.AddLayer(new Layer("", layer.Pixels.Clone(), layer.OffsetX, layer.OffsetY));
        using var actual = CompositionEngine.Composite(document);
        ImageCodec.FlattenOntoWhite(actual.PixelsReadOnly, actual.Pixels);

        const int visible = 24;
        int width = page.Width, height = page.Height;
        long different = 0, most = (long)width * height / 2000;
        var a = expected.PixelsReadOnly;
        var b = actual.PixelsReadOnly;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (IsLike(a, i, b, i)) continue;
            int x = i / 4 % width, y = i / 4 / width;
            if ((!IsAround(a, i, b, x, y) || !IsAround(b, i, a, x, y)) && ++different > most) return false;
        }
        return true;

        static bool IsLike(ReadOnlySpan<byte> a, int i, ReadOnlySpan<byte> b, int j) =>
            Math.Abs(a[i] - b[j]) <= visible && Math.Abs(a[i + 1] - b[j + 1]) <= visible && Math.Abs(a[i + 2] - b[j + 2]) <= visible;

        // Between the darkest and the lightest of the nine pixels there: a soft edge falls anywhere in between.
        bool IsAround(ReadOnlySpan<byte> one, int i, ReadOnlySpan<byte> other, int x, int y)
        {
            for (int k = 0; k < 3; k++)
            {
                int low = 255, high = 0;
                for (int py = Math.Max(0, y - 1); py <= Math.Min(height - 1, y + 1); py++)
                {
                    for (int px = Math.Max(0, x - 1); px <= Math.Min(width - 1, x + 1); px++)
                    {
                        int value = other[(py * width + px) * 4 + k];
                        low = Math.Min(low, value);
                        high = Math.Max(high, value);
                    }
                }
                if (one[i + k] < low - visible || one[i + k] > high + visible) return false;
            }
            return true;
        }
    }
}
