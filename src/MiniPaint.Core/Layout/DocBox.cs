using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.Core.Layout;

/// <summary>What <see cref="DocumentWorkspace.Align"/> lines up: a side, or the middle.</summary>
public enum AlignEdge
{
    Left,
    CenterX,
    Right,
    Top,
    CenterY,
    Bottom
}

/// <summary>A straight rectangle of the document, in pixels: what is aligned and snapped.</summary>
public readonly record struct DocBox(double Left, double Top, double Right, double Bottom)
{
    public double CenterX => (Left + Right) / 2;
    public double CenterY => (Top + Bottom) / 2;

    public DocBox MovedBy(double dx, double dy) => new(Left + dx, Top + dy, Right + dx, Bottom + dy);

    public DocBox Union(DocBox other) => new(
        Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    /// <summary>
    /// What is seen of a layer or group: the text block of a text, the painted area of a shape or image,
    /// within the part its mask shows. Null when there is nothing (hidden layers inside a group do not count).
    /// </summary>
    public static DocBox? Of(LayerNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node is LayerGroup group)
        {
            DocBox? all = null;
            foreach (var child in group.Children)
            {
                if (child.IsVisible && Of(child) is { } box)
                    all = all?.Union(box) ?? box;
            }
            return all;
        }

        var layer = (Layer)node;
        if (ContentOf(layer) is not { } content) return null;
        if (layer.Mask is not { } mask) return content;
        if (LayerMask.ShownArea(mask, layer.Pixels.Width, layer.Pixels.Height) is not { } shown) return null;
        var visible = new DocBox(
            Math.Max(content.Left, layer.OffsetX + shown.X), Math.Max(content.Top, layer.OffsetY + shown.Y),
            Math.Min(content.Right, layer.OffsetX + shown.X + shown.Width), Math.Min(content.Bottom, layer.OffsetY + shown.Y + shown.Height));
        return visible.Left < visible.Right && visible.Top < visible.Bottom ? visible : null;
    }

    private static DocBox? ContentOf(Layer layer)
    {
        if (PlacedShape.Of(layer)?.OnPixels() is { } shape)
        {
            if (shape.Content.IsEmpty) return null;
            return shape.Content.Kind == ShapeKind.Ellipse
                ? AroundEllipse(shape)
                : Around(shape.Content.Bounds(), shape.Matrix, shape.X, shape.Y);
        }

        // Without its font, a text is only the pixels it was saved with.
        if (layer.Text is { } text && FontCatalog.IsInstalled(text.Content.Style.FontFamily))
        {
            return Around(
                TextLayout.Create(text.Content).Frame, text.Matrix, layer.OffsetX + text.AnchorX, layer.OffsetY + text.AnchorY);
        }

        return PixelOps.TryGetOpaqueBounds(layer.Pixels, out int x, out int y, out int width, out int height)
            ? new DocBox(layer.OffsetX + x, layer.OffsetY + y, layer.OffsetX + x + width, layer.OffsetY + y + height)
            : null;
    }

    /// <summary>A rotated ellipse does not reach the corners of its rectangle.</summary>
    private static DocBox AroundEllipse(PlacedShape ellipse)
    {
        double rx = ellipse.Content.Width / 2, ry = ellipse.Content.Height / 2;
        var m = ellipse.Matrix;
        var (x, y) = m.Map(rx, ry);
        double halfWidth = Math.Sqrt(m.A * rx * m.A * rx + m.C * ry * m.C * ry);
        double halfHeight = Math.Sqrt(m.B * rx * m.B * rx + m.D * ry * m.D * ry);
        (x, y) = (ellipse.X + x, ellipse.Y + y);
        return new DocBox(x - halfWidth, y - halfHeight, x + halfWidth, y + halfHeight);
    }

    private static DocBox Around(SKRect rect, TextMatrix matrix, double x, double y)
    {
        var (ax, ay) = matrix.Map(rect.Left, rect.Top);
        var (bx, by) = matrix.Map(rect.Right, rect.Top);
        var (cx, cy) = matrix.Map(rect.Right, rect.Bottom);
        var (dx, dy) = matrix.Map(rect.Left, rect.Bottom);
        return new DocBox(
            x + Math.Min(Math.Min(ax, bx), Math.Min(cx, dx)), y + Math.Min(Math.Min(ay, by), Math.Min(cy, dy)),
            x + Math.Max(Math.Max(ax, bx), Math.Max(cx, dx)), y + Math.Max(Math.Max(ay, by), Math.Max(cy, dy)));
    }
}
