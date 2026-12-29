using MiniPaint.Core.Imaging;

namespace MiniPaint.Core.Typography;

public static class TextRenderer
{
    /// <summary>Draw a text whose anchor is at document point <paramref name="anchorX"/>, <paramref name="anchorY"/>.</summary>
    public static RenderedLayer Render(TextLayout layout, double anchorX, double anchorY, TextMatrix matrix)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return LayerRenderer.Render(layout.InkBounds, layout.Draw, anchorX, anchorY, matrix);
    }
}
