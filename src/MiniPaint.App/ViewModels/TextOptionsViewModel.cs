using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MiniPaint.Core.Document;
using MiniPaint.Core.Typography;

namespace MiniPaint.App.ViewModels;

/// <summary>
/// The Text tool's options bar: the style new text gets, and the style of the text layer being
/// edited or selected. <see cref="StyleEdited"/> fires when the user changes something here.
/// Sizes show in points at the document's resolution; styles hold pixels.
/// </summary>
public partial class TextOptionsViewModel : ViewModelBase
{
    private bool _loading;

    public TextOptionsViewModel()
    {
        Style = new TextStyle();
        Faces = FontCatalog.FacesOf(Style.FontFamily);
    }

    public event Action<TextStyle>? StyleEdited;

    public TextStyle Style { get; private set; }

    /// <summary>Resolution of the document (see <see cref="SetDpi"/>).</summary>
    public double Dpi { get; private set; } = PrintSize.DefaultDpi;

    public IReadOnlyList<string> Families => FontCatalog.Families;

    /// <summary>Styles of the chosen family (Light, Regular, Bold Italic…).</summary>
    [ObservableProperty] public partial IReadOnlyList<FontFace> Faces { get; private set; }

    /// <summary>Typing on the canvas: Done and Cancel are shown.</summary>
    [ObservableProperty] public partial bool IsEditing { get; set; }

    /// <summary>Set when the text uses a font this computer does not have.</summary>
    [ObservableProperty] public partial string? MissingFont { get; private set; }

    /// <summary>Show a style in the bar (it is not reported as an edit).</summary>
    public void Load(TextStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (Style == style) return;
        Show(style);
    }

    /// <summary>
    /// The document has another resolution: the next text keeps its size in points. False when nothing changed.
    /// </summary>
    public bool SetDpi(double dpi)
    {
        if (dpi == Dpi) return false;
        float ratio = (float)(dpi / Dpi);
        Dpi = dpi;
        Show((Style with { Size = Style.Size * ratio, LetterSpacing = Style.LetterSpacing * ratio }).Sanitized());
        return true;
    }

    /// <summary>Change the style as the user does from the bar.</summary>
    public void Edit(TextStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        style = style.Sanitized();
        if (_loading || style == Style) return;
        Show(style);
        StyleEdited?.Invoke(style);
    }

    private void Show(TextStyle style)
    {
        _loading = true;
        try
        {
            bool newFamily = style.FontFamily != Style.FontFamily;
            Style = style;
            if (newFamily)
                Faces = FontCatalog.FacesOf(style.FontFamily);
            MissingFont = FontCatalog.IsInstalled(style.FontFamily) ? null : $"“{style.FontFamily}” is not installed";
            OnPropertyChanged(string.Empty); // every value below comes from Style
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Another family keeps the style (bold, italic…) as close as it can.</summary>
    public string? Family
    {
        get => Style.FontFamily;
        set
        {
            if (value is null || value == Style.FontFamily) return;
            Edit(Style.WithFace(FontCatalog.ClosestFace(value, Style.Face)) with { FontFamily = value });
        }
    }

    public FontFace? Face
    {
        get => Faces.FirstOrDefault(f => f == Style.Face) ?? FontCatalog.ClosestFace(Style.FontFamily, Style.Face);
        set { if (value is not null) Edit(Style.WithFace(value)); }
    }

    public bool IsBold
    {
        get => Style.Weight >= 600;
        set => Edit(Style.WithFace(FontCatalog.ClosestFace(Style.FontFamily, Style.Face with { Weight = value ? 700 : 400 })));
    }

    public bool IsItalic
    {
        get => Style.Italic;
        set => Edit(Style.WithFace(FontCatalog.ClosestFace(Style.FontFamily, Style.Face with { Italic = value })));
    }

    public decimal? Size
    {
        get => ToPoints(Style.Size);
        set { if (value is { } v && v != Size) EditLength(Style with { Size = ToPixels(v) }); }
    }

    public decimal? LineSpacing
    {
        get => (decimal)Style.LineSpacing;
        set { if (value is { } v) Edit(Style with { LineSpacing = (float)v }); }
    }

    public decimal? LetterSpacing
    {
        get => ToPoints(Style.LetterSpacing);
        set { if (value is { } v && v != LetterSpacing) EditLength(Style with { LetterSpacing = ToPixels(v) }); }
    }

    private void EditLength(TextStyle style)
    {
        Edit(style);
        OnPropertyChanged(string.Empty); // shows the value kept when the one typed was out of range
    }

    private decimal ToPoints(float pixels) => Math.Round((decimal)(pixels * PrintSize.PointsPerInch / Dpi), 2);
    private float ToPixels(decimal points) => (float)((double)points * Dpi / PrintSize.PointsPerInch);

    public Color Color
    {
        get => Color.FromArgb(Style.Color.A, Style.Color.R, Style.Color.G, Style.Color.B);
        set => Edit(Style with { Color = new TextColor(value.R, value.G, value.B, value.A) });
    }

    public bool AntiAlias
    {
        get => Style.AntiAlias;
        set => Edit(Style with { AntiAlias = value });
    }

    public bool IsLeft { get => Style.Align == TextAlign.Left; set => SetAlign(TextAlign.Left, value); }
    public bool IsCenter { get => Style.Align == TextAlign.Center; set => SetAlign(TextAlign.Center, value); }
    public bool IsRight { get => Style.Align == TextAlign.Right; set => SetAlign(TextAlign.Right, value); }
    public bool IsJustify { get => Style.Align == TextAlign.Justify; set => SetAlign(TextAlign.Justify, value); }

    private void SetAlign(TextAlign align, bool value)
    {
        if (value) Edit(Style with { Align = align });
        else OnPropertyChanged(string.Empty); // clicking the active alignment keeps it
    }
}
