using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Shapes;

/// <summary>
/// The editable shape behind a shape layer; the layer's pixels are its rendering.
/// </summary>
/// <param name="AnchorX">Anchor of the shape: see <see cref="ShapeContent"/> and <see cref="LayerDrawing"/>.</param>
/// <param name="Matrix">Identity for a line: its ends say it all.</param>
public sealed record LayerShape(ShapeContent Content, double AnchorX, double AnchorY, TextMatrix Matrix)
    : LayerDrawing(AnchorX, AnchorY, Matrix);

/// <summary>
/// A shape in the document: like <see cref="LayerShape"/>, with the anchor in document coordinates. Has what
/// the Shape tool needs: handles, what is under the pointer, dragging.
/// </summary>
public sealed record PlacedShape(ShapeContent Content, double X, double Y, TextMatrix Matrix)
{
    /// <summary>Where the handles are: 0 to 1 across the width, then down the height.</summary>
    private static readonly (double U, double V)[] LineHandles = [(0, 0), (1, 1)];
    private static readonly (double U, double V)[] BoxHandles =
        [(0, 0), (1, 0), (1, 1), (0, 1), (0.5, 0), (1, 0.5), (0.5, 1), (0, 0.5)];

    /// <summary>The shape of a layer; null when it is not a shape layer.</summary>
    public static PlacedShape? Of(Layer? layer) => layer?.Shape is { } shape
        ? new PlacedShape(shape.Content, layer.OffsetX + shape.AnchorX, layer.OffsetY + shape.AnchorY, shape.Matrix)
        : null;

    /// <summary>The start of a shape being drawn from a document point: drag its <see cref="NewShapeHandle"/>.</summary>
    public static PlacedShape StartAt(ShapeKind kind, ShapeStyle style, double x, double y) =>
        new(new ShapeContent(kind, 0, 0, style.Sanitized()), ToPixel(x), ToPixel(y), TextMatrix.Identity);

    public static int NewShapeHandle(ShapeKind kind) => kind == ShapeKind.Line ? 1 : 2;

    private (double U, double V)[] HandlePlaces => Content.IsLine ? LineHandles : BoxHandles;

    /// <summary>Ends of a line, or corners then sides of a rectangle, in the document.</summary>
    public IEnumerable<(double X, double Y)> Handles => HandlePlaces.Select(h => At(h.U, h.V));

    /// <summary>The directions in which a dragged handle can line up: a side only moves across itself.</summary>
    public SnapAxes AxesOf(int handle)
    {
        var (u, v) = HandlePlaces[handle];
        if (u != 0.5 && v != 0.5) return SnapAxes.Both;
        return !Matrix.IsIdentity ? SnapAxes.None : u == 0.5 ? SnapAxes.Y : SnapAxes.X;
    }

    /// <summary>Ends of the line, or corners of the rectangle, in order around it.</summary>
    public (double X, double Y)[] Outline => Content.IsLine
        ? [At(0, 0), At(1, 1)]
        : [At(0, 0), At(1, 0), At(1, 1), At(0, 1)];

    private (double X, double Y) At(double u, double v)
    {
        var (x, y) = Matrix.Map(u * Content.Width, v * Content.Height);
        return (X + x, Y + y);
    }

    public PlacedShape MovedBy(double dx, double dy) => this with { X = X + dx, Y = Y + dy };

    /// <summary>True when the paint of the shape is within <paramref name="tolerance"/> of a document point.</summary>
    public bool IsHit(double docX, double docY, double tolerance)
    {
        double half = Content.Style.StrokeWidth / 2;
        var (x, y) = Matrix.Unmap(docX - X, docY - Y);
        double w = Content.Width, h = Content.Height;
        if (Content.IsLine)
        {
            double length = Content.Length;
            double t = length > 0 ? Math.Clamp((x * w + y * h) / (length * length), 0, 1) : 0;
            return Distance(x - t * w, y - t * h) <= Math.Max(half, tolerance);
        }
        if (!Inside(-tolerance)) return false;
        return Content.Style.HasFill || !Inside(half * 2 + tolerance);

        bool Inside(double inset) => x >= inset && x <= w - inset && y >= inset && y <= h - inset;
    }

    /// <summary>
    /// This shape with a handle dragged to a document point; the opposite end, corner or side stays.
    /// <paramref name="constrain"/> (Shift): a line goes in steps of 45°, a corner keeps the proportions
    /// (a square for a new rectangle).
    /// </summary>
    public PlacedShape DragHandle(int handle, double docX, double docY, bool constrain)
    {
        var (u, v) = HandlePlaces[handle];
        if (Content.IsLine)
        {
            var (fixedX, fixedY) = At(1 - u, 1 - v);
            double dx = ToPixel(docX) - fixedX, dy = ToPixel(docY) - fixedY;
            if (constrain) (dx, dy) = SnapTo45(docX - fixedX, docY - fixedY);
            return u == 1
                ? this with { Content = Content with { Width = dx, Height = dy } }
                : new PlacedShape(Content with { Width = -dx, Height = -dy }, fixedX + dx, fixedY + dy, Matrix);
        }

        if (Matrix.IsIdentity)
            (docX, docY) = (ToPixel(docX), ToPixel(docY));
        var (x, y) = Matrix.Unmap(docX - X, docY - Y);
        double width = Content.Width, height = Content.Height;
        // From the side that stays to the dragged one; negative when it was dragged past it.
        double w = u == 1 ? x : u == 0 ? width - x : width;
        double h = v == 1 ? y : v == 0 ? height - y : height;
        if (constrain && u != 0.5 && v != 0.5)
        {
            bool isNew = width <= 0 || height <= 0;
            double unitW = isNew ? 1 : width, unitH = isNew ? 1 : height;
            double scale = Math.Max(Math.Abs(w) / unitW, Math.Abs(h) / unitH);
            w = Math.CopySign(scale * unitW, w);
            h = Math.CopySign(scale * unitH, h);
        }
        double left = u == 0 ? width - Math.Max(w, 0) : Math.Min(w, 0);
        double top = v == 0 ? height - Math.Max(h, 0) : Math.Min(h, 0);
        var (ax, ay) = Matrix.Map(left, top);
        return new PlacedShape(Content with { Width = Math.Abs(w), Height = Math.Abs(h) }, X + ax, Y + ay, Matrix);
    }

    private static (double X, double Y) SnapTo45(double dx, double dy)
    {
        double angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
        double cos = Math.Round(Math.Cos(angle), 6), sin = Math.Round(Math.Sin(angle), 6);
        double length = dx * cos + dy * sin;
        // A diagonal has as many pixels across as down.
        return (Math.Round(length * cos), Math.Round(length * sin));
    }

    /// <summary>
    /// After <paramref name="change"/> scaled or rotated the shape around its anchor: the size and the
    /// line thickness take the scale, so only a rotation (or a slant) is left in the matrix. Stretched
    /// or squeezed one way only, a shape keeps its thickness and corners.
    /// </summary>
    public PlacedShape Transformed(TextMatrix change)
    {
        const double tolerance = 1e-6;
        var m = Matrix.Then(change);
        double sx = Distance(m.A, m.B), sy = Distance(m.C, m.D);
        double thickness = Math.Clamp(1, Math.Min(sx, sy), Math.Max(sx, sy)); // of the two, the one that changes least
        double overall = Math.Sqrt(Math.Abs(m.Determinant));
        if (Content.IsLine)
        {
            var (w, h) = m.Map(Content.Width, Content.Height);
            // Exactly straight after a quarter turn, for sharp edges.
            if (Math.Abs(w) <= tolerance * Math.Abs(h)) w = 0;
            if (Math.Abs(h) <= tolerance * Math.Abs(w)) h = 0;
            return new PlacedShape(
                Content with { Width = w, Height = h, Style = Content.Style.Scaled(thickness) }, X, Y, TextMatrix.Identity);
        }
        if (overall < 1e-6) return this with { Matrix = m };

        if (Math.Abs(m.A * m.C + m.B * m.D) > tolerance * sx * sy) // slanted
        {
            return new PlacedShape(
                Content with { Width = Content.Width * overall, Height = Content.Height * overall, Style = Content.Style.Scaled(overall) },
                X, Y, new TextMatrix(m.A / overall, m.B / overall, m.C / overall, m.D / overall));
        }
        var content = Content with
        {
            Width = Content.Width * sx,
            Height = Content.Height * sy,
            Style = Content.Style.Scaled(thickness)
        };
        if (Math.Abs(m.A) <= tolerance * sx && Math.Abs(m.D) <= tolerance * sy)
        {
            // A quarter turn: a straight rectangle again, with its width and height swapped.
            content = content with { Width = content.Height, Height = content.Width };
            return new PlacedShape(
                content, m.C < 0 ? X - content.Width : X, m.B < 0 ? Y - content.Height : Y, TextMatrix.Identity);
        }
        if (Math.Abs(m.B) > tolerance * sx || Math.Abs(m.C) > tolerance * sy)
            return new PlacedShape(content, X, Y, new TextMatrix(m.A / sx, m.B / sx, m.C / sy, m.D / sy));
        // Straight, maybe mirrored: a rectangle looks the same, from another corner.
        return new PlacedShape(
            content, m.A < 0 ? X - content.Width : X, m.D < 0 ? Y - content.Height : Y, TextMatrix.Identity);
    }

    /// <summary>
    /// What is drawn: the edges of straight lines and rectangles go to whole pixels, so they are sharp.
    /// </summary>
    internal PlacedShape OnPixels()
    {
        if (!Matrix.IsIdentity || Content.IsEmpty) return this;
        double half = Content.Style.StrokeWidth / 2;
        if (!Content.IsLine)
        {
            double left = ToPixel(X), top = ToPixel(Y);
            return new PlacedShape(
                Content with
                {
                    Width = Math.Max(1, ToPixel(X + Content.Width) - left),
                    Height = Math.Max(1, ToPixel(Y + Content.Height) - top)
                },
                left, top, Matrix);
        }
        if (Content.Height == 0) return this with { Y = ToPixel(Y - half) + half };
        if (Content.Width == 0) return this with { X = ToPixel(X - half) + half };
        return this;
    }

    internal RenderedLayer Render()
    {
        var drawn = OnPixels();
        return LayerRenderer.Render(drawn.Content.Bounds(), drawn.Content.Draw, drawn.X, drawn.Y, drawn.Matrix);
    }

    /// <summary>
    /// The nearest pixel edge. Halves always go up (Math.Round takes the even one), so a shape moved by
    /// whole pixels is drawn the same.
    /// </summary>
    private static double ToPixel(double value) => Math.Floor(value + 0.5);

    private static double Distance(double x, double y) => Math.Sqrt(x * x + y * y);
}
