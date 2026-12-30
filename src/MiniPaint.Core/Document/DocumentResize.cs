using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Document;

/// <summary>
/// Canvas size (crop/extend, no pixel scale) and Image size (scale layer pixels).
/// Image resize uses Skia Mitchell cubic resampling (bicubic-class filter).
/// </summary>
public static class DocumentResize
{
    public const string ImageInterpolationName = "Skia Mitchell cubic (bicubic)";

    public static void ResizeCanvas(PaintDocument document, int newWidth, int newHeight, CanvasAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newHeight);

        int oldW = document.Width;
        int oldH = document.Height;
        if (oldW == newWidth && oldH == newHeight)
            return;

        var (dx, dy) = CanvasAnchorMath.OffsetDelta(anchor, oldW, oldH, newWidth, newHeight);
        if (dx != 0 || dy != 0)
        {
            foreach (var layer in document.Layers)
            {
                layer.OffsetX += dx;
                layer.OffsetY += dy;
            }
        }

        document.SetSize(newWidth, newHeight);
        // Guides stay on what they were on; those now outside the page are gone.
        document.Guides = document.Guides
            .Select(g => g with { Position = g.Position + (g.IsVertical ? dx : dy) })
            .Where(g => g.Position >= 0 && g.Position <= (g.IsVertical ? newWidth : newHeight))
            .ToList();
    }

    public static void ResizeImage(PaintDocument document, int newWidth, int newHeight)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newHeight);

        int oldW = document.Width;
        int oldH = document.Height;
        if (oldW == newWidth && oldH == newHeight)
            return;

        double sx = newWidth / (double)oldW;
        double sy = newHeight / (double)oldH;

        foreach (var layer in document.Layers)
        {
            var (anchorX, anchorY) = layer.Drawing is { } d ? (layer.OffsetX + d.AnchorX, layer.OffsetY + d.AnchorY) : (0, 0);
            int nw = Math.Max(1, (int)Math.Round(layer.Pixels.Width * sx));
            int nh = Math.Max(1, (int)Math.Round(layer.Pixels.Height * sy));
            var scaled = PixelOps.ScaleBuffer(layer.Pixels, nw, nh);
            var mask = layer.Mask is { } m
                ? LayerMask.Resample(m, layer.Pixels.Width, layer.Pixels.Height, nw, nh)
                : null;
            layer.ReplacePixels(scaled, mask);
            layer.OffsetX = (int)Math.Round(layer.OffsetX * sx);
            layer.OffsetY = (int)Math.Round(layer.OffsetY * sy);
            if (layer.Drawing is { } drawing)
                layer.TransformDrawing(drawing, anchorX * sx, anchorY * sy, TextMatrix.Scale(sx, sy));
        }

        document.Guides = document.Guides
            .Select(g => g with { Position = (int)Math.Round(g.Position * (g.IsVertical ? sx : sy)) })
            .Distinct()
            .ToList();
        document.SetSize(newWidth, newHeight);
    }
}
