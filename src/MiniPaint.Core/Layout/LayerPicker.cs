using System.Runtime.CompilerServices;
using MiniPaint.Core.Document;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.Core.Layout;

/// <summary>Finds the layer that is seen at a place of the document (Auto-Select of the Move tool).</summary>
public static class LayerPicker
{
    /// <summary>Alpha from which a pixel counts as seen.</summary>
    private const int SeenAlpha = 13;

    private static readonly ConditionalWeakTable<LayerText, StrongBox<SKRect>> TextFrames = new();

    /// <summary>
    /// The topmost layer seen at a document point; null on an empty place, or where only the backdrop of the
    /// page is (see <see cref="IsBackdrop"/>). A text counts with its whole block, between the letters too.
    /// </summary>
    /// <param name="reach">How near a thin thing (a line, small letters) is close enough, in document pixels.</param>
    /// <param name="groups">Give the outermost group around the layer, when it is in one.</param>
    public static LayerNode? At(PaintDocument document, double x, double y, double reach, bool groups = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        for (int i = document.Layers.Count - 1; i >= 0; i--)
        {
            var layer = document.Layers[i];
            if (!IsSeen(layer) || !IsHit(layer, x, y, reach)) continue;
            if (IsBackdrop(document, layer)) return null;
            LayerNode node = layer;
            while (groups && node.Parent is { Parent: not null } group) node = group;
            return node;
        }
        return null;
    }

    /// <summary>
    /// The layer under all the others, when it fills the page: the paper. It is not picked by a click, so a drag
    /// that starts beside the elements does not take the page away.
    /// </summary>
    public static bool IsBackdrop(PaintDocument document, LayerNode? node)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (node is not Layer layer || document.Layers.Count < 2 || !ReferenceEquals(layer, document.Layers.FirstOrDefault(IsSeen))) return false;
        int right = document.Width - 1, bottom = document.Height - 1;
        return IsSolid(0, 0) && IsSolid(right, 0) && IsSolid(0, bottom) && IsSolid(right, bottom) && IsSolid(right / 2, bottom / 2);

        bool IsSolid(int x, int y) => AlphaAt(layer, x - layer.OffsetX, y - layer.OffsetY) >= 250;
    }

    /// <summary>Visible, and not fully transparent, as are all the groups around it.</summary>
    private static bool IsSeen(LayerNode node)
    {
        for (LayerNode? n = node; n is not null; n = n.Parent)
        {
            if (!n.IsVisible || n.Opacity <= 0) return false;
        }
        return true;
    }

    private static bool IsHit(Layer layer, double x, double y, double reach)
    {
        // Where the mask hides it, there is nothing to click.
        if (layer.HasMask) return HasPixel(layer, x, y, reach / 3);

        if (PlacedShape.Of(layer) is { } shape)
        {
            bool isBlock = !shape.Content.IsLine && shape.Content.IsFilled;
            return shape.IsHit(x, y, isBlock ? ReachAround(shape.Content.Width, shape.Content.Height) : reach);
        }
        if (layer.Text is { } text && text.Content.HasItsFonts)
        {
            var frame = TextFrames.GetValue(text, static t => new StrongBox<SKRect>(TextLayout.Create(t.Content).Frame)).Value;
            var (u, v) = text.Matrix.Unmap(x - layer.OffsetX - text.AnchorX, y - layer.OffsetY - text.AnchorY);
            double around = ReachAround(frame.Width, frame.Height);
            return u >= frame.Left - around && u <= frame.Right + around && v >= frame.Top - around && v <= frame.Bottom + around;
        }
        return HasPixel(layer, x, y, Math.Max(reach / 3, ReachAround(layer.Pixels.Width, layer.Pixels.Height)));

        // Thin things get room around them; large ones do not take clicks from their neighbors.
        double ReachAround(double width, double height) => Math.Max(0, reach - Math.Min(width, height) / 2);
    }

    /// <summary>Something shows at a point, or at most <paramref name="reach"/> from it.</summary>
    private static bool HasPixel(Layer layer, double x, double y, double reach)
    {
        double px = x - layer.OffsetX, py = y - layer.OffsetY;
        int left = Math.Max(0, (int)Math.Floor(px - reach)), right = Math.Min(layer.Pixels.Width - 1, (int)Math.Floor(px + reach));
        int top = Math.Max(0, (int)Math.Floor(py - reach)), bottom = Math.Min(layer.Pixels.Height - 1, (int)Math.Floor(py + reach));
        for (int row = top; row <= bottom; row++)
        {
            for (int column = left; column <= right; column++)
            {
                if (AlphaAt(layer, column, row) >= SeenAlpha) return true;
            }
        }
        return false;
    }

    /// <summary>Alpha of a pixel of the layer, through its mask; 0 outside.</summary>
    private static int AlphaAt(Layer layer, int x, int y)
    {
        var pixels = layer.Pixels;
        if (x < 0 || y < 0 || x >= pixels.Width || y >= pixels.Height) return 0;
        int alpha = pixels.PixelsReadOnly[pixels.Offset(x, y) + 3];
        return layer.Mask is { } mask ? alpha * mask[y * pixels.Width + x] / 255 : alpha;
    }
}
