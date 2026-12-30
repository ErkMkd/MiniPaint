using MiniPaint.Core.Imaging;
using SkiaSharp;

namespace MiniPaint.Core.Shapes;

/// <summary>
/// An image file kept whole, so a photo can be reframed, enlarged and saved again without losing anything.
/// Never changes: layers, undo steps and copies share it. Its pixels are read when it is drawn, no larger
/// than needed.
/// </summary>
public sealed class Photo
{
    /// <summary>The JPEG decoder can give a half, a quarter or an eighth of the size, faster than the whole.</summary>
    private const int MaxJpegHalvings = 3;

    /// <summary>The photo, halved a number of times (the key); only the sizes that were drawn.</summary>
    private readonly Dictionary<int, Level> _levels = [];

    private readonly byte[] _file;
    private readonly SKEncodedImageFormat _format;

    /// <summary>Premultiplied RGBA, upright.</summary>
    private sealed record Level(int Width, int Height, byte[] Pixels);

    /// <summary>Size in pixels, upright (cameras note how they were held instead of turning the image).</summary>
    public int Width { get; }
    public int Height { get; }

    /// <summary>The file, as it was read.</summary>
    public ReadOnlyMemory<byte> File => _file;

    /// <summary>".jpg", ".png"… after what the file really is.</summary>
    public string Extension => _format switch
    {
        SKEncodedImageFormat.Jpeg => ".jpg",
        SKEncodedImageFormat.Png => ".png",
        SKEncodedImageFormat.Webp => ".webp",
        SKEncodedImageFormat.Bmp => ".bmp",
        SKEncodedImageFormat.Gif => ".gif",
        _ => ".img"
    };

    /// <param name="file">Contents of an image file. Takes ownership.</param>
    /// <exception cref="InvalidOperationException">Not an image that can be read.</exception>
    public Photo(byte[] file)
    {
        ArgumentNullException.ThrowIfNull(file);
        _file = file;
        using var codec = OpenFile();
        _format = codec.EncodedFormat;
        (Width, Height) = ImageCodec.IsSideways(codec.EncodedOrigin)
            ? (codec.Info.Height, codec.Info.Width)
            : (codec.Info.Width, codec.Info.Height);
    }

    /// <summary>Read an image file; an IFF-ILBM is kept as PNG.</summary>
    public static Photo Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!IlbmCodec.IsIlbmPath(path)) return new Photo(System.IO.File.ReadAllBytes(path));
        using var pixels = IlbmCodec.Load(path).Pixels;
        return new Photo(ImageCodec.EncodePngBytes(pixels));
    }

    private SKCodec OpenFile()
    {
        // The codec keeps the data alive.
        using var data = SKData.CreateCopy(_file);
        return SKCodec.Create(data) ?? throw new InvalidOperationException("Unsupported or corrupt image.");
    }

    /// <summary>
    /// Run <paramref name="draw"/> with <paramref name="paint"/> painting this photo, enlarged by
    /// <paramref name="scale"/>, its top-left corner at a point of the canvas.
    /// </summary>
    internal unsafe void PaintWith(SKPaint paint, double scale, double left, double top, Action draw)
    {
        var level = LevelFor(scale);
        fixed (byte* pixels = level.Pixels)
        {
            var info = new SKImageInfo(level.Width, level.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var image = SKImage.FromPixels(info, (IntPtr)pixels, info.RowBytes)
                ?? throw new InvalidOperationException("Cannot draw the photo.");
            // Catmull-Rom leaves the pixels as they are at their own size.
            using var shader = image.ToShader(
                SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKCubicResampler.CatmullRom),
                SKMatrix.CreateScaleTranslation(
                    (float)(Width * scale / level.Width), (float)(Height * scale / level.Height), (float)left, (float)top));
            paint.Shader = shader;
            try
            {
                draw();
            }
            finally
            {
                paint.Shader = null;
            }
        }
    }

    /// <summary>
    /// The photo halved until it is less than twice the size it is drawn at: from there, resampling keeps
    /// every detail without making false ones.
    /// </summary>
    private Level LevelFor(double scale)
    {
        lock (_levels) // Image Size draws outside the UI thread
            return FindOrMakeLevel(scale);
    }

    private Level FindOrMakeLevel(double scale)
    {
        int halvings = 0;
        while (scale <= 0.5 && Math.Min(Width, Height) >> (halvings + 1) > 0)
        {
            halvings++;
            scale *= 2;
        }
        if (_levels.TryGetValue(halvings, out var level)) return level;

        int from = _levels.Keys.Where(k => k < halvings).DefaultIfEmpty(-1).Max();
        if (from >= 0)
        {
            level = _levels[from];
        }
        else
        {
            from = _format == SKEncodedImageFormat.Jpeg ? Math.Min(halvings, MaxJpegHalvings) : 0;
            level = Decode(from);
        }
        for (; from < halvings; from++)
            level = Halve(level);
        _levels[halvings] = level;
        return level;
    }

    private Level Decode(int halvings)
    {
        using var codec = OpenFile();
        var size = halvings == 0 ? codec.Info.Size : codec.GetScaledDimensions(1f / (1 << halvings));
        // Phones save in wider color spaces than the screen's.
        using var srgb = SKColorSpace.CreateSrgb();
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul, srgb);
        var pixels = new byte[info.BytesSize];
        var result = codec.GetPixels(info, pixels);
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
            throw new InvalidOperationException($"Failed to decode image: {result}");
        var (upright, width, height) = ImageCodec.Upright(pixels, size.Width, size.Height, codec.EncodedOrigin);
        return new Level(width, height, upright);
    }

    private static unsafe Level Halve(Level level)
    {
        int width = Math.Max(1, level.Width / 2), height = Math.Max(1, level.Height / 2);
        var half = new Level(width, height, new byte[width * height * 4]);
        fixed (byte* from = level.Pixels, to = half.Pixels)
        {
            var fromInfo = new SKImageInfo(level.Width, level.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            var toInfo = fromInfo.WithSize(width, height);
            using var source = new SKPixmap(fromInfo, (IntPtr)from, fromInfo.RowBytes);
            using var target = new SKPixmap(toInfo, (IntPtr)to, toInfo.RowBytes);
            // At exactly half the size, the average of each 2 × 2 pixels.
            if (!source.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear)))
                throw new InvalidOperationException("Cannot resize the photo.");
        }
        return half;
    }
}

/// <summary>Forms the frame of a photo can take at once.</summary>
public enum PhotoFrame
{
    /// <summary>A rectangle with the proportions of the photo, which shows whole.</summary>
    Whole,
    Square,
    Circle
}

/// <summary>
/// A photo inside a frame, which it always fills; what sticks out is hidden, not lost.
/// </summary>
/// <param name="Zoom">1 = the smallest size that fills the frame.</param>
/// <param name="CenterX">
/// The point of the photo wanted in the middle of the frame, 0 to 1 across its width; a photo at its edge
/// stops there.
/// </param>
/// <param name="CenterY">Same, down its height.</param>
public sealed record PhotoFill(Photo Photo, double Zoom = 1, double CenterX = 0.5, double CenterY = 0.5)
{
    public const double MaxZoom = 10;

    /// <summary>The same with every value in its valid range.</summary>
    public PhotoFill Sanitized() => this with
    {
        Zoom = double.IsFinite(Zoom) ? Math.Clamp(Zoom, 1, MaxZoom) : 1,
        CenterX = double.IsFinite(CenterX) ? Math.Clamp(CenterX, 0, 1) : 0.5,
        CenterY = double.IsFinite(CenterY) ? Math.Clamp(CenterY, 0, 1) : 0.5
    };

    /// <summary>How much the photo is enlarged, and where its top-left corner is from the one of the frame.</summary>
    internal (double Scale, double Left, double Top) PlaceIn(double width, double height)
    {
        double scale = Zoom * Math.Max(width / Photo.Width, height / Photo.Height);
        return (scale, Start(width, Photo.Width * scale, CenterX), Start(height, Photo.Height * scale, CenterY));

        static double Start(double frame, double photo, double center) =>
            Math.Clamp(frame / 2 - center * photo, Math.Min(0, frame - photo), 0);
    }

    /// <summary>True when a part of the photo is hidden (more than a rounding): it can be moved in its frame.</summary>
    public bool CanMoveIn(double width, double height)
    {
        double scale = PlaceIn(width, height).Scale;
        return Photo.Width * scale - width > 2 || Photo.Height * scale - height > 2;
    }

    /// <summary>The photo moved in its frame, as far as it still fills it.</summary>
    public PhotoFill MovedBy(double dx, double dy, double width, double height)
    {
        var (scale, left, top) = PlaceIn(width, height);
        return this with
        {
            CenterX = Center(width, Photo.Width * scale, left + dx),
            CenterY = Center(height, Photo.Height * scale, top + dy)
        };

        static double Center(double frame, double photo, double start) =>
            (frame / 2 - Math.Clamp(start, Math.Min(0, frame - photo), 0)) / photo;
    }

    /// <summary>Run <paramref name="draw"/> with <paramref name="paint"/> painting the photo in a frame at the origin.</summary>
    internal void PaintWith(SKPaint paint, double width, double height, Action draw)
    {
        var (scale, left, top) = PlaceIn(width, height);
        Photo.PaintWith(paint, scale, left, top, draw);
    }
}
