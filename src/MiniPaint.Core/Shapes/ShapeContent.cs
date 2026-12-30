using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.Core.Shapes;

public enum ShapeKind
{
    Line,
    Rectangle,
    Ellipse
}

/// <summary>How a shape is painted. Lengths are in document pixels. A line only uses its stroke.</summary>
public sealed record ShapeStyle
{
    public const float MinStrokeWidth = 0.1f;
    public const float MaxLength = 2000;

    public bool HasFill { get; init; } = true;
    public TextColor Fill { get; init; } = new(47, 62, 78);

    /// <summary>Outline of a rectangle or ellipse, drawn inside its edges; a line always has its stroke.</summary>
    public bool HasStroke { get; init; }
    public TextColor Stroke { get; init; } = TextColor.Black;
    public float StrokeWidth { get; init; } = 1;

    /// <summary>Radius of the corners of a rectangle; 0 = square corners.</summary>
    public float CornerRadius { get; init; }

    /// <summary>Smooth edges; off gives hard pixel edges (pixel art, palette modes).</summary>
    public bool AntiAlias { get; init; } = true;

    /// <summary>The same style with every value in its valid range.</summary>
    public ShapeStyle Sanitized() => this with
    {
        StrokeWidth = Finite(StrokeWidth, 1, MinStrokeWidth),
        CornerRadius = Finite(CornerRadius, 0, 0)
    };

    /// <summary>The style for a shape made <paramref name="factor"/> times larger.</summary>
    public ShapeStyle Scaled(double factor) =>
        (this with { StrokeWidth = (float)(StrokeWidth * factor), CornerRadius = (float)(CornerRadius * factor) }).Sanitized();

    private static float Finite(float value, float fallback, float min) =>
        float.IsFinite(value) ? Math.Clamp(value, min, MaxLength) : fallback;
}

/// <summary>
/// A line, rectangle or ellipse, placed by its anchor: the start of the line, the top-left corner of the
/// rectangle, or of the one around the ellipse.
/// </summary>
/// <param name="Width">Rectangle, ellipse: its width (0 or more). Line: how far its end is to the right of its start (negative = left).</param>
/// <param name="Height">Same, downwards.</param>
public sealed record ShapeContent(ShapeKind Kind, double Width, double Height, ShapeStyle Style)
{
    /// <summary>The photo that fills a rectangle or ellipse, instead of its color; it is then the frame of the photo.</summary>
    public PhotoFill? Photo { get; init; }

    public bool IsLine => Kind == ShapeKind.Line;

    /// <summary>True when the inside is painted.</summary>
    public bool IsFilled => Photo is not null || Style.HasFill;

    /// <summary>A line with no length, a rectangle or ellipse with no width or height: nothing to see.</summary>
    public bool IsEmpty => IsLine ? Length < 0.5 : Width < 0.5 || Height < 0.5;

    public double Length => Math.Sqrt(Width * Width + Height * Height);

    /// <summary>What <see cref="Draw"/> paints, from the anchor.</summary>
    internal SKRect Bounds()
    {
        if (IsEmpty) return SKRect.Empty;
        if (!IsLine) return new SKRect(0, 0, (float)Width, (float)Height);
        // The line has flat ends: half its thickness on each side, across it.
        double half = Style.StrokeWidth / 2 / Length;
        double x = Math.Abs(Height * half), y = Math.Abs(Width * half);
        return new SKRect(
            (float)(Math.Min(0, Width) - x), (float)(Math.Min(0, Height) - y),
            (float)(Math.Max(0, Width) + x), (float)(Math.Max(0, Height) + y));
    }

    /// <summary>Paint with the anchor at the origin of the canvas.</summary>
    internal void Draw(SKCanvas canvas)
    {
        if (IsEmpty) return;
        using var paint = new SKPaint { IsAntialias = Style.AntiAlias };
        float stroke = Style.StrokeWidth;
        if (IsLine)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = stroke;
            paint.Color = ToSkia(Style.Stroke);
            canvas.DrawLine(0, 0, (float)Width, (float)Height, paint);
            return;
        }

        var box = new SKRect(0, 0, (float)Width, (float)Height);
        float smallest = Math.Min(box.Width, box.Height);
        float radius = Math.Min(Style.CornerRadius, smallest / 2);
        bool allStroke = Style.HasStroke && stroke * 2 >= smallest;
        if (IsFilled && !allStroke)
        {
            // Under an opaque outline the fill stops halfway: its color does not show around it.
            float inset = Style is { HasStroke: true, Stroke.A: 255 } ? stroke / 2 : 0;
            if (Photo is { } photo)
            {
                photo.PaintWith(paint, Width, Height, () => DrawBox(canvas, box, radius, inset, paint));
            }
            else
            {
                paint.Color = ToSkia(Style.Fill);
                DrawBox(canvas, box, radius, inset, paint);
            }
        }
        if (!Style.HasStroke) return;
        paint.Color = ToSkia(Style.Stroke);
        if (!allStroke)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = stroke;
        }
        DrawBox(canvas, box, radius, allStroke ? 0 : stroke / 2, paint);
    }

    private void DrawBox(SKCanvas canvas, SKRect box, float radius, float inset, SKPaint paint)
    {
        box.Inflate(-inset, -inset);
        if (Kind == ShapeKind.Ellipse)
        {
            canvas.DrawOval(box, paint);
            return;
        }
        radius = Math.Max(0, radius - inset);
        if (radius > 0) canvas.DrawRoundRect(box, radius, radius, paint);
        else canvas.DrawRect(box, paint);
    }

    private static SKColor ToSkia(TextColor color) => new(color.R, color.G, color.B, color.A);
}
