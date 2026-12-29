using MiniPaint.Core.ColorMode;
using MiniPaint.Core.Composition;
using MiniPaint.Core.Document;
using MiniPaint.Core.Filters;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.Core.Project;

/// <param name="LiveTexts">Text layers written as text: sharp at any zoom.</param>
/// <param name="ImageTexts">Text layers shown as an image, with their text underneath to search and copy.</param>
public readonly record struct PdfExportResult(int LiveTexts, int ImageTexts);

/// <summary>
/// One-page PDF of a document, at its print size. Text layers stay text (embedded fonts, searchable and
/// readable by software); the rest is written as images between them, so the page looks like the canvas.
/// </summary>
public static class PdfExport
{
    /// <summary>Above 100, Skia keeps images lossless.</summary>
    private const int Lossless = 101;

    public static PdfExportResult Save(PaintDocument document, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var result = default(PdfExportResult);
        ImageCodec.SaveViaTempFile(path, stream => result = Write(document, stream, Path.GetFileNameWithoutExtension(path)));
        return result;
    }

    /// <param name="title">Shown by PDF readers in their window title.</param>
    public static PdfExportResult Write(PaintDocument document, Stream stream, string title)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(stream);

        var entries = new List<LayerNode>();
        CollectEntries(document.Root, entries);
        int flattened = FlattenedCount(document, entries);
        bool Live(int index) => index >= flattened && IsLiveText(entries[index]);
        var liveTexts = Enumerable.Range(0, entries.Count).Where(Live).Select(i => (Layer)entries[i]).ToHashSet();
        var imageTexts = entries.SelectMany(ShownLayers).Where(l => HasText(l) && !liveTexts.Contains(l)).ToList();
        var layouts = liveTexts.Concat(imageTexts).ToDictionary(l => l, l => TextLayout.Create(l.Text!.Content));
        var fonts = SubsetFonts(layouts.Values);
        try
        {
            var now = DateTime.Now;
            var metadata = new SKDocumentPdfMetadata
            {
                Title = title,
                Creator = "MiniPaint",
                Creation = now,
                Modified = now,
                RasterDpi = (float)document.Dpi,
                EncodingQuality = Lossless
            };
            using var pdf = SKDocument.CreatePdf(stream, metadata)
                ?? throw new InvalidOperationException("Cannot create a PDF.");
            float scale = (float)(PrintSize.PointsPerInch / document.Dpi);
            using (var canvas = pdf.BeginPage(document.Width * scale, document.Height * scale))
            {
                canvas.Scale(scale);

                if (imageTexts.Count > 0)
                {
                    // Covered by a white page, then by their image: not seen, but found by a search.
                    foreach (var layer in imageTexts)
                        DrawText(canvas, layer, layouts[layer], fonts, opacity: 1);
                    using var white = new SKPaint { Color = SKColors.White };
                    canvas.DrawRect(0, 0, document.Width, document.Height, white);
                }

                bool onWhite = true;
                for (int i = 0; i < entries.Count;)
                {
                    if (Live(i))
                    {
                        var layer = (Layer)entries[i];
                        DrawText(canvas, layer, layouts[layer], fonts, layer.Opacity);
                        i++;
                    }
                    else
                    {
                        int start = i;
                        do i++; while (i < entries.Count && !Live(i));
                        using var image = document.ColorSettings.Mode == ColorModeKind.Rgba
                            ? CompositionEngine.CompositeNodes(document, entries.GetRange(start, i - start))
                            : ProjectSerializer.CompositeForExport(document);
                        DrawImage(canvas, image, onWhite);
                    }
                    onWhite = false;
                }
            }
            pdf.EndPage();
            pdf.Close();
            return new PdfExportResult(liveTexts.Count, imageTexts.Count);
        }
        finally
        {
            foreach (var font in fonts.Values)
                font.Dispose();
        }
    }

    /// <summary>
    /// The visible entries bottom → top, without the groups that only hold them together. Drawing the
    /// results of consecutive entries one after the other gives the whole image, as long as they are Normal.
    /// </summary>
    private static void CollectEntries(LayerGroup group, List<LayerNode> entries)
    {
        foreach (var child in group.Children)
        {
            if (!child.IsVisible || child.Opacity <= 0) continue;
            if (child is LayerGroup inner && CompositionEngine.CanDrawInPlace(inner))
                CollectEntries(inner, entries);
            else
                entries.Add(child);
        }
    }

    /// <summary>
    /// How many entries from the bottom must be one image: a blend mode needs the pixels of everything
    /// below it, and a palette those of the whole document.
    /// </summary>
    private static int FlattenedCount(PaintDocument document, List<LayerNode> entries) =>
        document.ColorSettings.Mode != ColorModeKind.Rgba
            ? entries.Count
            : entries.FindLastIndex(e => e.BlendMode != BlendMode.Normal) + 1;

    /// <summary>Text that looks the same drawn from its font: nothing changes its pixels, and the font is here.</summary>
    private static bool IsLiveText(LayerNode node) =>
        node is Layer { Mask: null } layer && HasText(layer) && !LayerFilter.AnyActive(layer.Filters) &&
        FontCatalog.IsInstalled(layer.Text!.Content.Style.FontFamily);

    private static bool HasText(Layer layer) => !string.IsNullOrWhiteSpace(layer.Text?.Content.Text);

    private static IEnumerable<Layer> ShownLayers(LayerNode node)
    {
        if (!node.IsVisible || node.Opacity <= 0) return [];
        return node is LayerGroup group ? group.Children.SelectMany(ShownLayers) : [(Layer)node];
    }

    private static Dictionary<SKTypeface, SKTypeface> SubsetFonts(IEnumerable<TextLayout> layouts)
    {
        var used = new Dictionary<SKTypeface, HashSet<ushort>>();
        foreach (var layout in layouts)
            layout.CollectGlyphs(used);
        var fonts = new Dictionary<SKTypeface, SKTypeface>();
        foreach (var (typeface, glyphs) in used)
        {
            if (FontSubset.Create(typeface, glyphs) is { } subset)
                fonts[typeface] = subset;
        }
        return fonts;
    }

    private static void DrawText(
        SKCanvas canvas, Layer layer, TextLayout layout, IReadOnlyDictionary<SKTypeface, SKTypeface> fonts, float opacity)
    {
        var text = layer.Text!;
        int saved = canvas.Save();
        if (opacity < 1)
        {
            using var fade = new SKPaint { Color = SKColors.Black.WithAlpha((byte)Math.Round(opacity * 255)) };
            canvas.SaveLayer(fade);
        }
        var m = text.Matrix;
        canvas.Concat(new SKMatrix(
            (float)m.A, (float)m.C, (float)(layer.OffsetX + text.AnchorX),
            (float)m.B, (float)m.D, (float)(layer.OffsetY + text.AnchorY),
            0, 0, 1));
        layout.Draw(canvas, fonts);
        canvas.RestoreToCount(saved);
    }

    /// <summary>Only the part that shows is written. <paramref name="onWhite"/> = nothing was drawn before: no transparency to keep.</summary>
    private static void DrawImage(SKCanvas canvas, PixelBuffer image, bool onWhite)
    {
        if (onWhite)
            ImageCodec.FlattenOntoWhite(image.PixelsReadOnly, image.Pixels);
        if (Bounds(image, onWhite) is not { } box) return;

        var info = new SKImageInfo(box.Width, box.Height, SKColorType.Rgba8888, onWhite ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
        using var part = SKImage.FromPixelCopy(info, image.PixelsReadOnly[image.Offset(box.Left, box.Top)..], image.Stride)
            ?? throw new InvalidOperationException("Cannot create an image for the PDF.");
        canvas.DrawImage(part, box.Left, box.Top, SKSamplingOptions.Default);
    }

    /// <summary>The part of the image that differs from an empty page; null when there is none.</summary>
    private static SKRectI? Bounds(PixelBuffer image, bool onWhite)
    {
        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(image.PixelsReadOnly);
        const uint opaqueWhite = 0xFFFFFFFF, alpha = 0xFF000000;
        int left = image.Width, right = -1, top = -1, bottom = -1;
        for (int y = 0; y < image.Height; y++)
        {
            var row = pixels.Slice(y * image.Width, image.Width);
            int first = 0;
            while (first < row.Length && IsEmpty(row[first])) first++;
            if (first == row.Length) continue;
            int last = row.Length - 1;
            while (IsEmpty(row[last])) last--;
            if (top < 0) top = y;
            bottom = y;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
        }
        return top < 0 ? null : new SKRectI(left, top, right + 1, bottom + 1);

        bool IsEmpty(uint pixel) => onWhite ? pixel == opaqueWhite : (pixel & alpha) == 0;
    }
}
