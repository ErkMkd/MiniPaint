using MiniPaint.Core.Imaging;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;
using static MiniPaint.PdfImport.Pdfium;

namespace MiniPaint.PdfImport;

/// <summary>Something a page draws: a text, or a drawing (a path, an image, a gradient, or a group of them).</summary>
/// <param name="ToPage">From the coordinates it is written in to those of the page.</param>
/// <param name="Alpha">Opacity of the groups it is in.</param>
/// <param name="Order">Its place in the drawing order.</param>
internal sealed record PdfItem(IntPtr Handle, int Type, Matrix ToPage, double Alpha, int Order);

/// <summary>An area of the document, in pixels.</summary>
internal readonly record struct PixelArea(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PixelArea And(PixelArea other) =>
        new(Math.Max(Left, other.Left), Math.Max(Top, other.Top), Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));

    public PixelArea With(PixelArea other) =>
        new(Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    public PixelArea Grown(int by) => new(Left - by, Top - by, Right + by, Bottom + by);
}

/// <summary>One page of a PDF, measured in pixels of the document it becomes.</summary>
internal sealed unsafe class PdfPage : IDisposable
{
    private readonly IntPtr _document;
    private readonly int _index;
    private IntPtr _page;

    /// <summary>From the page, where y goes up, to pixels.</summary>
    private readonly Matrix _toPixels;

    public PdfPage(IntPtr document, int index, double dpi)
    {
        (_document, _index) = (document, index);
        _page = Load();
        if (FPDFPage_GetAnnotCount(_page) > 0 && FPDFPage_Flatten(_page, 0) == 1)
        {
            // Filled form fields, stamps and notes are now part of the page.
            FPDF_ClosePage(_page);
            _page = Load();
        }

        Scale = dpi / 72;
        double width = FPDF_GetPageWidthF(_page), height = FPDF_GetPageHeightF(_page);
        Width = Math.Max(1, (int)Math.Round(width * Scale));
        Height = Math.Max(1, (int)Math.Round(height * Scale));

        // The page may be turned or cropped: where three of its points go tells how.
        const int precision = 1_000_000, span = 1000;
        var (ox, oy) = ToDevice(0, 0);
        var (xx, xy) = ToDevice(span, 0);
        var (yx, yy) = ToDevice(0, span);
        double sx = width * Scale / precision, sy = height * Scale / precision;
        _toPixels = new Matrix
        {
            A = (float)((xx - ox) * sx / span), B = (float)((xy - oy) * sy / span),
            C = (float)((yx - ox) * sx / span), D = (float)((yy - oy) * sy / span),
            E = (float)(ox * sx), F = (float)(oy * sy)
        };

        (double X, double Y) ToDevice(double x, double y)
        {
            FPDF_PageToDevice(_page, 0, 0, precision, precision, 0, x, y, out int deviceX, out int deviceY);
            return (deviceX, deviceY);
        }
    }

    public double Scale { get; }
    public int Width { get; }
    public int Height { get; }
    public PixelArea Area => new(0, 0, Width, Height);

    /// <summary>In drawing order. A group is one item, unless it has text to take out of it.</summary>
    public List<PdfItem> Items { get; } = [];

    public void ReadItems()
    {
        int count = FPDFPage_CountObjects(_page);
        for (int i = 0; i < count; i++)
            Read(FPDFPage_GetObject(_page, i), Matrix.Identity, 1);
    }

    /// <summary>From here on, only what is asked for is drawn. PDFium does not find the text of what is turned off.</summary>
    public void TurnOff()
    {
        foreach (var item in Items)
            FPDFPageObj_SetIsActive(item.Handle, 0);
    }

    private IntPtr Load() => FPDF_LoadPage(_document, _index) is var page and not 0
        ? page
        : throw new PdfImportException($"Page {_index + 1} of this file cannot be read.");

    private void Read(IntPtr handle, Matrix toPage, double alpha)
    {
        int type = FPDFPageObj_GetType(handle);
        if (type == Form && HasText(handle, 0))
        {
            FPDFPageObj_GetMatrix(handle, out var matrix);
            FPDFPageObj_GetFillColor(handle, out _, out _, out _, out uint a);
            int count = FPDFFormObj_CountObjects(handle);
            for (int i = 0; i < count; i++)
                Read(FPDFFormObj_GetObject(handle, (uint)i), matrix.Then(toPage), alpha * a / 255);
            return;
        }
        if (type is Text or Pdfium.Path or Image or Shading or Form)
            Items.Add(new PdfItem(handle, type, toPage, alpha, Items.Count));
    }

    private static bool HasText(IntPtr form, int depth)
    {
        const int deepest = 20;
        int count = FPDFFormObj_CountObjects(form);
        for (int i = 0; i < count; i++)
        {
            var child = FPDFFormObj_GetObject(form, (uint)i);
            int type = FPDFPageObj_GetType(child);
            if (type == Text || type == Form && depth < deepest && HasText(child, depth + 1)) return true;
        }
        return false;
    }

    /// <summary>The part of the page an item can paint.</summary>
    public PixelArea AreaOf(PdfItem item)
    {
        if (FPDFPageObj_GetBounds(item.Handle, out float left, out float bottom, out float right, out float top) == 0) return default;
        var map = item.ToPage.Then(_toPixels);
        var corners = new[] { map.Map(left, bottom), map.Map(right, bottom), map.Map(right, top), map.Map(left, top) };
        return new PixelArea(
            Pixel(Math.Floor(corners.Min(c => c.X))), Pixel(Math.Floor(corners.Min(c => c.Y))),
            Pixel(Math.Ceiling(corners.Max(c => c.X))), Pixel(Math.Ceiling(corners.Max(c => c.Y)))).Grown(2).And(Area);

        static int Pixel(double value) => (int)Math.Clamp(value, -1_000_000, 1_000_000);
    }

    /// <summary>Some items alone, on a transparent background.</summary>
    public PixelBuffer Render(IReadOnlyCollection<PdfItem> items, PixelArea area)
    {
        foreach (var item in items) FPDFPageObj_SetIsActive(item.Handle, 1);
        try
        {
            var pixels = new PixelBuffer(area.Width, area.Height);
            fixed (byte* p = pixels.Pixels)
            {
                var bitmap = FPDFBitmap_CreateEx(area.Width, area.Height, FormatRgba, p, pixels.Stride);
                if (bitmap == 0) throw new PdfImportException("There is not enough memory for this page.");
                try
                {
                    var matrix = new Matrix { A = (float)Scale, D = (float)Scale, E = -area.Left, F = -area.Top };
                    var clip = new Rect { Right = area.Width, Bottom = area.Height };
                    FPDF_RenderPageBitmapWithMatrix(bitmap, _page, matrix, clip, ReverseByteOrder);
                }
                finally
                {
                    FPDFBitmap_Destroy(bitmap);
                }
            }
            return pixels;
        }
        finally
        {
            foreach (var item in items) FPDFPageObj_SetIsActive(item.Handle, 0);
        }
    }

    /// <summary>False for what is hidden: a layer turned off, no opacity, the text under a scanned page.</summary>
    public bool IsVisible(PdfItem item)
    {
        var area = AreaOf(item);
        if (area.IsEmpty) return false;
        using var pixels = Render([item], area);
        return !IsTransparent(pixels);
    }

    public static bool IsTransparent(PixelBuffer pixels)
    {
        var data = pixels.PixelsReadOnly;
        for (int i = 3; i < data.Length; i += 4)
            if (data[i] != 0) return false;
        return true;
    }

    /// <summary>
    /// The characters of each text, in the order of <see cref="Items"/>. A text that cannot be written again (letters
    /// without a known character, drawn as outlines…) is left out: it stays a drawing.
    /// </summary>
    public Dictionary<PdfItem, List<PdfChar>> ReadTexts(PdfFonts fonts)
    {
        var texts = Items.Where(i => i.Type == Text).ToDictionary(i => i.Handle);
        var characters = new Dictionary<PdfItem, List<PdfChar>>();
        var refused = new HashSet<PdfItem>();
        var page = FPDFText_LoadPage(_page);
        if (page == 0) return characters;
        try
        {
            int count = FPDFText_CountChars(page);
            for (int i = 0; i < count; i++)
            {
                if (FPDFText_IsGenerated(page, i) == 1 || !texts.TryGetValue(FPDFText_GetTextObject(page, i), out var item)) continue;
                if (ReadCharacter(page, i, item, fonts) is { } c)
                {
                    if (!characters.TryGetValue(item, out var list))
                        characters[item] = list = [];
                    list.Add(c);
                }
                else
                {
                    refused.Add(item);
                }
            }
        }
        finally
        {
            FPDFText_ClosePage(page);
        }
        foreach (var item in refused) characters.Remove(item);
        var ordered = characters.OrderBy(c => c.Key.Order).ToDictionary(c => c.Key, c => c.Value);
        foreach (var text in PdfText.JoinStrings(ordered.Values)) PdfText.MeasureSpacing(text);
        return ordered;
    }

    private PdfChar? ReadCharacter(IntPtr page, int index, PdfItem item, PdfFonts fonts)
    {
        const int fill = 0, fillAndOutline = 2, invisible = 3, clip = 4;
        int mode = FPDFTextObj_GetTextRenderMode(item.Handle);
        if (mode is not (fill or fillAndOutline or invisible or >= clip)) return null;

        uint code = FPDFText_IsHyphen(page, index) == 1 ? '-' : FPDFText_GetUnicode(page, index);
        if (code == '\t') code = ' ';
        if (code is < 32 or > 0xFFFD or (>= 0xD800 and < 0xE000)) return null;
        var handle = FPDFTextObj_GetFont(item.Handle);
        var font = fonts.Get(handle);
        FPDFText_GetMatrix(page, index, out var matrix);
        FPDFText_GetCharOrigin(page, index, out double x, out double y);
        double fontSize = FPDFText_GetFontSize(page, index);
        double across = Math.Abs(matrix.A * fontSize);
        double shownWidth = matrix.B == 0 && across > 0 && FPDFText_GetLooseCharBox(page, index, out var box) != 0
            ? Math.Max(0, box.Right - box.Left) / across
            : 0;
        var (width, isDrawn) = fonts.Measure(handle, code, shownWidth);
        if (!isDrawn && font.Name.InstalledFamily() is null) return null;
        // Where the PDF's "right" and "up" of a letter go, for a letter of one font size.
        double ax = (matrix.A * _toPixels.A + matrix.B * _toPixels.C) * fontSize, ay = (matrix.A * _toPixels.B + matrix.B * _toPixels.D) * fontSize;
        double ux = (matrix.C * _toPixels.A + matrix.D * _toPixels.C) * fontSize, uy = (matrix.C * _toPixels.B + matrix.D * _toPixels.D) * fontSize;
        double size = Math.Sqrt(ux * ux + uy * uy);
        if (size < TextStyle.MinSize || size > TextStyle.MaxSize) return null;
        var frame = new TextMatrix(Clean(ax / size), Clean(ay / size), Clean(-ux / size), Clean(-uy / size));
        if (Math.Abs(frame.Determinant) < 0.01) return null;

        var (px, py) = _toPixels.Map(x, y);
        var (u, v) = frame.Unmap(px, py);
        FPDFPageObj_GetFillColor(item.Handle, out uint r, out uint g, out uint b, out uint a);
        var color = new TextColor((byte)r, (byte)g, (byte)b, (byte)Math.Round(a * item.Alpha));
        return new PdfChar(((char)code).ToString(), font, size, color, new TextFrame(frame), u, v, width * size, item.Order);

        // Straight text gets no matrix at all.
        static double Clean(double value) => Math.Abs(value - Math.Round(value)) < 0.0005 ? Math.Round(value) : value;
    }

    /// <summary>
    /// A path that is a line, a rectangle or an ellipse, as a shape; null for any other. What the numbers do not
    /// tell (dashes, clipping, patterns) must be checked on the result.
    /// </summary>
    public PlacedShape? ShapeOf(PdfItem item)
    {
        if (item.Type != Pdfium.Path || FPDFPath_GetDrawMode(item.Handle, out int fillMode, out int stroke) == 0) return null;
        int count = FPDFPath_CountSegments(item.Handle);
        if (count is < 2 or > 200 || fillMode == 0 && stroke == 0) return null;

        FPDFPageObj_GetMatrix(item.Handle, out var own);
        var map = own.Then(item.ToPage).Then(_toPixels);
        var points = new List<(double X, double Y)>();
        var controls = new List<(double X, double Y)>();
        var onCurves = new List<(double X, double Y)>();
        bool closed = false, hasSides = false;
        for (int i = 0; i < count; i++)
        {
            var segment = FPDFPath_GetPathSegment(item.Handle, i);
            FPDFPathSegment_GetPoint(segment, out float x, out float y);
            int type = FPDFPathSegment_GetType(segment);
            if (type == MoveTo && i > 0) return null; // several outlines
            closed |= FPDFPathSegment_GetClose(segment) != 0;
            var point = map.Map(x, y);
            if (type == BezierTo)
            {
                controls.Add(point);
                if (controls.Count % 3 != 0) continue;
                AddCurve(points[^1], controls[^3], controls[^2], point);
            }
            else if (points.Count > 0 && !Near(points[^1], point))
            {
                hasSides = true;
            }
            if (points.Count == 0 || !Near(points[^1], point)) points.Add(point);
        }
        if (points.Count > 2 && Near(points[0], points[^1]))
        {
            points.RemoveAt(points.Count - 1);
            closed = true;
        }

        double scale = Math.Sqrt(Math.Abs((double)map.A * map.D - (double)map.B * map.C));
        FPDFPageObj_GetStrokeWidth(item.Handle, out float strokeWidth);
        float thickness = (float)Math.Max(ShapeStyle.MinStrokeWidth, strokeWidth * scale);
        FPDFPageObj_GetStrokeColor(item.Handle, out uint sr, out uint sg, out uint sb, out uint sa);
        FPDFPageObj_GetFillColor(item.Handle, out uint fr, out uint fg, out uint fb, out uint fa);
        var style = new ShapeStyle
        {
            HasFill = fillMode != 0, Fill = Color(fr, fg, fb, fa),
            HasStroke = stroke != 0, Stroke = Color(sr, sg, sb, sa), StrokeWidth = thickness
        };

        if (points.Count == 2 && controls.Count == 0 && stroke != 0)
        {
            double dx = points[1].X - points[0].X, dy = points[1].Y - points[0].Y;
            if (Math.Abs(dx) < 0.05) dx = 0;
            if (Math.Abs(dy) < 0.05) dy = 0;
            return new PlacedShape(new ShapeContent(ShapeKind.Line, dx, dy, style), points[0].X, points[0].Y, TextMatrix.Identity);
        }

        if (points.Count < 4 || stroke != 0 && !closed) return null;
        double left = points.Min(p => p.X), right = points.Max(p => p.X), top = points.Min(p => p.Y), bottom = points.Max(p => p.Y);
        double width = right - left, height = bottom - top, half = stroke != 0 ? thickness / 2 : 0;
        ShapeKind kind;
        if (controls.Count == 0 && points.Count == 4 && points.TrueForAll(p => (Is(p.X, left) || Is(p.X, right)) && (Is(p.Y, top) || Is(p.Y, bottom))) &&
            !Near(points[0], points[2]) && !Near(points[1], points[3]))
            kind = ShapeKind.Rectangle;
        else if (!hasSides && closed && IsEllipse())
            kind = ShapeKind.Ellipse;
        else
            return null;
        return new PlacedShape(new ShapeContent(kind, width + 2 * half, height + 2 * half, style), left - half, top - half, TextMatrix.Identity);

        TextColor Color(uint r, uint g, uint b, uint a) => new((byte)r, (byte)g, (byte)b, (byte)Math.Round(a * item.Alpha));
        static bool Is(double a, double b) => Math.Abs(a - b) < 0.1;
        static bool Near((double X, double Y) a, (double X, double Y) b) => Is(a.X, b.X) && Is(a.Y, b.Y);

        void AddCurve((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d)
        {
            for (double t = 0.25; t < 1; t += 0.25)
            {
                double u = 1 - t, wa = u * u * u, wb = 3 * u * u * t, wc = 3 * u * t * t, wd = t * t * t;
                onCurves.Add((wa * a.X + wb * b.X + wc * c.X + wd * d.X, wa * a.Y + wb * b.Y + wc * c.Y + wd * d.Y));
            }
        }

        // The curves, however many, go along an ellipse of this size.
        bool IsEllipse()
        {
            double cx = (left + right) / 2, cy = (top + bottom) / 2;
            return width > 0 && height > 0 && points.Concat(onCurves).All(p =>
                Math.Abs(Math.Sqrt(Math.Pow((p.X - cx) / (width / 2), 2) + Math.Pow((p.Y - cy) / (height / 2), 2)) - 1) < 0.01);
        }
    }

    public void Dispose()
    {
        if (_page != 0) FPDF_ClosePage(_page);
        _page = 0;
    }
}
