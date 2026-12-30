using Avalonia.Media;
using MiniPaint.Core.Document;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.App.ViewModels;

/// <summary>
/// The Shape tool's options bar: the kind and style of the next shape, and the style of the active shape
/// layer. <see cref="StyleEdited"/> fires when the user changes the style here. Lengths show in points at
/// the document's resolution; styles hold pixels.
/// </summary>
/// <param name="forPhotos">The same options for the frame of a photo: no kind to choose, no fill color.</param>
public sealed class ShapeOptionsViewModel(bool forPhotos = false) : ViewModelBase
{
    private bool _loading;

    public bool HasKinds => !forPhotos;
    public bool CanFill => !forPhotos && !IsLine;
    public bool CanChooseOutline => !IsLine;

    public event Action<ShapeStyle>? StyleEdited;

    /// <summary>The user chose what to draw next.</summary>
    public event Action? KindChosen;

    public ShapeStyle Style { get; private set; } = new();
    public ShapeKind Kind { get; private set; } = ShapeKind.Rectangle;

    /// <summary>Resolution of the document (see <see cref="SetDpi"/>).</summary>
    public double Dpi { get; private set; } = PrintSize.DefaultDpi;

    /// <summary>Show a shape in the bar (it is not reported as an edit).</summary>
    public void Load(ShapeKind kind, ShapeStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (Kind == kind && Style == style) return;
        Kind = kind;
        Show(style);
    }

    /// <summary>
    /// The document has another resolution: the next shape keeps its thickness in points. False when nothing changed.
    /// </summary>
    public bool SetDpi(double dpi)
    {
        if (dpi == Dpi) return false;
        double ratio = dpi / Dpi;
        Dpi = dpi;
        Show(Style.Scaled(ratio));
        return true;
    }

    private void Edit(ShapeStyle style)
    {
        style = style.Sanitized();
        if (_loading || style == Style) return;
        Show(style);
        StyleEdited?.Invoke(style);
    }

    private void Show(ShapeStyle style)
    {
        _loading = true;
        try
        {
            Style = style;
            OnPropertyChanged(string.Empty); // every value below comes from Style and Kind
        }
        finally
        {
            _loading = false;
        }
    }

    public bool IsLine { get => Kind == ShapeKind.Line; set => Choose(ShapeKind.Line, value); }
    public bool IsRectangle { get => Kind == ShapeKind.Rectangle; set => Choose(ShapeKind.Rectangle, value); }
    public bool IsEllipse { get => Kind == ShapeKind.Ellipse; set => Choose(ShapeKind.Ellipse, value); }

    private void Choose(ShapeKind kind, bool value)
    {
        if (_loading) return;
        bool changed = value && kind != Kind;
        if (changed) Kind = kind;
        OnPropertyChanged(string.Empty); // clicking the active kind keeps it
        if (changed) KindChosen?.Invoke();
    }

    /// <summary>A rectangle or ellipse always has a fill or an outline: without either there would be nothing to see.</summary>
    public bool HasFill
    {
        get => Style.HasFill;
        set => Edit(Style with { HasFill = value, HasStroke = Style.HasStroke || !value });
    }

    public bool HasStroke
    {
        get => Style.HasStroke;
        set => Edit(Style with { HasStroke = value, HasFill = Style.HasFill || !value });
    }

    public Color Fill
    {
        get => ToColor(Style.Fill);
        set => Edit(Style with { Fill = FromColor(value) });
    }

    public Color Stroke
    {
        get => ToColor(Style.Stroke);
        set => Edit(Style with { Stroke = FromColor(value) });
    }

    public decimal? StrokeWidth
    {
        get => ToPoints(Style.StrokeWidth);
        set { if (value is { } v && v != StrokeWidth) EditLength(Style with { StrokeWidth = ToPixels(v) }); }
    }

    public decimal? CornerRadius
    {
        get => ToPoints(Style.CornerRadius);
        set { if (value is { } v && v != CornerRadius) EditLength(Style with { CornerRadius = ToPixels(v) }); }
    }

    public bool AntiAlias
    {
        get => Style.AntiAlias;
        set => Edit(Style with { AntiAlias = value });
    }

    private void EditLength(ShapeStyle style)
    {
        Edit(style);
        OnPropertyChanged(string.Empty); // shows the value kept when the one typed was out of range
    }

    private decimal ToPoints(float pixels) => Math.Round((decimal)(pixels * PrintSize.PointsPerInch / Dpi), 2);
    private float ToPixels(decimal points) => (float)((double)points * Dpi / PrintSize.PointsPerInch);

    private static Color ToColor(TextColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);
    private static TextColor FromColor(Color c) => new(c.R, c.G, c.B, c.A);
}
