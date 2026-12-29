using MiniPaint.Core.Imaging;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Document;

public sealed class Layer : LayerNode
{
    private bool _disposed;

    /// <summary>Offset of the layer bitmap origin in document coordinates.</summary>
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }

    public PixelBuffer Pixels { get; private set; }

    /// <summary>
    /// Layer mask: one value per pixel of <see cref="Pixels"/> (row-major, same size and place),
    /// 255 shows the pixel, 0 hides it. Null when the layer has no mask.
    /// </summary>
    public byte[]? Mask { get; private set; }

    public bool HasMask => Mask is not null;

    /// <summary>
    /// The editable text of a text layer; <see cref="Pixels"/> is then its rendering, so tools that
    /// change pixels leave the layer alone. Null for an ordinary layer.
    /// </summary>
    public LayerText? Text { get; private set; }

    public bool IsText => Text is not null;

    public Layer(string name, int width, int height) : base(name)
    {
        Pixels = new PixelBuffer(width, height);
    }

    public Layer(string name, PixelBuffer pixels, int offsetX = 0, int offsetY = 0) : base(name)
    {
        Pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        OffsetX = offsetX;
        OffsetY = offsetY;
    }

    public Layer Clone(string? newName = null)
    {
        ThrowIfDisposed();
        var copy = new Layer(newName ?? Name + " copy", Pixels.Clone(), OffsetX, OffsetY);
        CopyPropertiesTo(copy);
        copy.Mask = (byte[]?)Mask?.Clone();
        copy.Text = Text;
        return copy;
    }

    public override LayerNode CloneNode(string? newName = null) => Clone(newName);

    /// <summary>
    /// Replace the pixels. A mask follows a size change by resampling; callers that transform the
    /// mask themselves use <see cref="ReplacePixels(PixelBuffer, byte[])"/>.
    /// </summary>
    public void ReplacePixels(PixelBuffer pixels)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(pixels);
        if (Mask is not null && (pixels.Width != Pixels.Width || pixels.Height != Pixels.Height))
            Mask = LayerMask.Resample(Mask, Pixels.Width, Pixels.Height, pixels.Width, pixels.Height);
        var old = Pixels;
        Pixels = pixels;
        old.Dispose();
    }

    /// <summary>Replace pixels and mask together (null removes the mask). Takes ownership of both.</summary>
    public void ReplacePixels(PixelBuffer pixels, byte[]? mask)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(pixels);
        LayerMask.ThrowIfWrongSize(mask, pixels.Width, pixels.Height);
        var old = Pixels;
        Pixels = pixels;
        Mask = mask;
        old.Dispose();
    }

    /// <summary>Set (takes ownership) or remove (null) the mask; it must match the pixel size.</summary>
    public void SetMask(byte[]? mask)
    {
        ThrowIfDisposed();
        LayerMask.ThrowIfWrongSize(mask, Pixels.Width, Pixels.Height);
        Mask = mask;
    }

    /// <summary>
    /// Make this a text layer, or change its text: renders <paramref name="content"/> with its anchor at
    /// a document point. A mask stays where it is in the document.
    /// </summary>
    public void SetText(TextContent content, double anchorX, double anchorY, TextMatrix matrix) =>
        SetText(TextLayout.Create(content), anchorX, anchorY, matrix);

    internal void SetText(TextLayout layout, double anchorX, double anchorY, TextMatrix matrix)
    {
        ThrowIfDisposed();
        var image = TextRenderer.Render(layout, anchorX, anchorY, matrix);
        var mask = Mask is null
            ? null
            : LayerMask.Refit(Mask, OffsetX, OffsetY, Pixels.Width, Pixels.Height,
                image.X, image.Y, image.Pixels.Width, image.Pixels.Height);
        ReplacePixels(image.Pixels, mask);
        OffsetX = image.X;
        OffsetY = image.Y;
        Text = new LayerText(layout.Content, anchorX - image.X, anchorY - image.Y, matrix);
    }

    /// <summary>Set or drop the text without rendering it (the pixels already match).</summary>
    internal void RestoreText(LayerText? text) => Text = text;

    /// <summary>
    /// After the pixels were scaled or rotated by <paramref name="change"/>: the text follows, drawn
    /// again from its font so it stays sharp. When the font is not on this computer the resampled
    /// pixels are kept as they are.
    /// </summary>
    internal void TransformText(LayerText original, double anchorX, double anchorY, TextMatrix change)
    {
        var (content, matrix) = TextMatrix.Fold(original.Content, original.Matrix.Then(change));
        if (FontCatalog.IsInstalled(content.Style.FontFamily))
            SetText(content, anchorX, anchorY, matrix);
        else
            Text = new LayerText(content, anchorX - OffsetX, anchorY - OffsetY, matrix);
    }

    public override void Dispose()
    {
        if (_disposed) return;
        Pixels.Dispose();
        Mask = null;
        _disposed = true;
        GC.SuppressFinalize(this);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
