using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MiniPaint.App.Logging;
using MiniPaint.Core.Typography;

namespace MiniPaint.App.Controls;

/// <summary>
/// A text shown in any installed font, drawn by the same code as text layers: what the font lists
/// and the font viewer show is what the image gets.
/// </summary>
public sealed class FontSample : Control
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<FontSample, string>(nameof(Text), "");

    public static readonly StyledProperty<string> FamilyProperty =
        AvaloniaProperty.Register<FontSample, string>(nameof(Family), "");

    public static readonly StyledProperty<FontFace?> FaceProperty =
        AvaloniaProperty.Register<FontSample, FontFace?>(nameof(Face));

    public static readonly StyledProperty<double> SampleSizeProperty =
        AvaloniaProperty.Register<FontSample, double>(nameof(SampleSize), 16);

    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<FontSample, Color>(nameof(Color), Color.FromRgb(0xEE, 0xEE, 0xEE));

    /// <summary>Wrap in the available width (else one line, cut at the edge).</summary>
    public static readonly StyledProperty<bool> WrapProperty =
        AvaloniaProperty.Register<FontSample, bool>(nameof(Wrap));

    private TextLayout? _layout;
    private (string Text, string Family, FontFace? Face, double Size, double Scale, float Width, Color Color) _layoutKey;
    private WriteableBitmap? _image;
    private Rect _imageRect;

    static FontSample()
    {
        AffectsMeasure<FontSample>(TextProperty, FamilyProperty, FaceProperty, SampleSizeProperty, WrapProperty);
        AffectsRender<FontSample>(TextProperty, FamilyProperty, FaceProperty, SampleSizeProperty, WrapProperty, ColorProperty);
        ClipToBoundsProperty.OverrideDefaultValue<FontSample>(true);
    }

    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Family { get => GetValue(FamilyProperty); set => SetValue(FamilyProperty, value); }
    public FontFace? Face { get => GetValue(FaceProperty); set => SetValue(FaceProperty, value); }
    public double SampleSize { get => GetValue(SampleSizeProperty); set => SetValue(SampleSizeProperty, value); }
    public Color Color { get => GetValue(ColorProperty); set => SetValue(ColorProperty, value); }
    public bool Wrap { get => GetValue(WrapProperty); set => SetValue(WrapProperty, value); }

    private double Scale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (EnsureLayout(availableSize.Width) is not { } layout) return default;
        double scale = Scale;
        return new Size(
            Math.Min(availableSize.Width, Math.Ceiling(layout.Frame.Width / scale) + 2),
            Math.Ceiling((Math.Max(layout.Frame.Bottom, layout.InkBounds.Bottom) - TopOf(layout)) / scale));
    }

    /// <summary>
    /// Letters can reach outside the line of their font: long swashes, or an icon font whose letters
    /// come from another one. The sample is as tall as what is drawn.
    /// </summary>
    private static double TopOf(TextLayout layout) => Math.Floor(Math.Min(layout.Frame.Top, layout.InkBounds.Top));

    public override void Render(DrawingContext context)
    {
        if (EnsureLayout(Bounds.Width) is not { } layout) return;
        if (_image is null)
            RenderImage(layout);
        if (_image is not null)
            context.DrawImage(_image, new Rect(_image.Size), _imageRect);
    }

    /// <summary>The text at device resolution, laid out again only when something changed.</summary>
    private TextLayout? EnsureLayout(double availableWidth)
    {
        if (string.IsNullOrEmpty(Family) || string.IsNullOrEmpty(Text)) return null;
        double scale = Scale;
        float width = Wrap && double.IsFinite(availableWidth) ? (float)Math.Max(1, availableWidth * scale) : 0;
        var key = (Text, Family, Face, SampleSize, scale, width, Color);
        if (_layoutKey == key) return _layout; // null = this font failed: not tried again

        _image?.Dispose();
        _image = null;
        _layoutKey = key;
        try
        {
            var face = Face ?? FontCatalog.ClosestFace(Family, FontFace.Regular);
            var style = new TextStyle
            {
                FontFamily = Family,
                Size = (float)(SampleSize * scale),
                Color = new TextColor(Color.R, Color.G, Color.B, Color.A)
            };
            _layout = TextLayout.Create(new TextContent(Text, style.WithFace(face), width));
        }
        catch (Exception ex)
        {
            AppLog.Error($"Font sample failed: {Family}", ex); // a damaged font must not take the list down
            _layout = null;
        }
        return _layout;
    }

    private void RenderImage(TextLayout layout)
    {
        double scale = Scale;
        var drawn = TextRenderer.Render(layout, 0, 0, TextMatrix.Identity);
        using var pixels = drawn.Pixels;
        _image = new WriteableBitmap(new PixelSize(pixels.Width, pixels.Height), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Rgba8888, Avalonia.Platform.AlphaFormat.Unpremul);
        using (var target = _image.Lock())
            pixels.CopyTo(target.Address, target.RowBytes);
        _imageRect = new Rect(drawn.X / scale, (drawn.Y - TopOf(layout)) / scale, pixels.Width / scale, pixels.Height / scale);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _image?.Dispose();
        _image = null;
        base.OnDetachedFromVisualTree(e);
    }
}
