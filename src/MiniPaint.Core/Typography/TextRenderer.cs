using MiniPaint.Core.Imaging;
using SkiaSharp;

namespace MiniPaint.Core.Typography;

/// <summary>Text turned into pixels: the image, and where its top-left corner goes in the document.</summary>
public readonly record struct RenderedText(PixelBuffer Pixels, int X, int Y);

public static class TextRenderer
{
    /// <summary>Largest side and area of a text image; what goes past it (huge sizes) is cut off.</summary>
    private const int MaxSide = 20_000;
    private const long MaxArea = 100_000_000;

    /// <summary>Draw a text whose anchor is at document point <paramref name="anchorX"/>, <paramref name="anchorY"/>.</summary>
    public static RenderedText Render(TextLayout layout, double anchorX, double anchorY, TextMatrix matrix)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var ink = layout.InkBounds;
        if (ink.IsEmpty)
            return new RenderedText(new PixelBuffer(1, 1), (int)Math.Floor(anchorX), (int)Math.Floor(anchorY));

        var corners = new[]
        {
            matrix.Map(ink.Left, ink.Top), matrix.Map(ink.Right, ink.Top),
            matrix.Map(ink.Right, ink.Bottom), matrix.Map(ink.Left, ink.Bottom)
        };
        int left = (int)Math.Floor(anchorX + corners.Min(c => c.X)) - 1;
        int top = (int)Math.Floor(anchorY + corners.Min(c => c.Y)) - 1;
        long fullWidth = (long)Math.Ceiling(anchorX + corners.Max(c => c.X)) + 1 - left;
        long fullHeight = (long)Math.Ceiling(anchorY + corners.Max(c => c.Y)) + 1 - top;
        int width = (int)Math.Clamp(fullWidth, 1, MaxSide);
        int height = (int)Math.Clamp(fullHeight, 1, Math.Min(MaxSide, MaxArea / width));

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"Cannot create a {width}×{height} text image.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(new SKMatrix(
            (float)matrix.A, (float)matrix.C, (float)(anchorX - left),
            (float)matrix.B, (float)matrix.D, (float)(anchorY - top),
            0, 0, 1));
        layout.Draw(canvas);

        var pixels = new byte[width * height * 4];
        unsafe
        {
            fixed (byte* p = pixels)
            {
                var straight = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                if (!surface.ReadPixels(straight, (IntPtr)p, straight.RowBytes, 0, 0))
                    throw new InvalidOperationException("Cannot read the text image back.");
            }
        }
        return new RenderedText(new PixelBuffer(width, height, pixels), left, top);
    }
}
