using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MiniPaint.Core.Document;
using MiniPaint.Core.Typography;

namespace MiniPaint.App.ViewModels;

/// <summary>
/// The Text tool's options bar: the style new text gets, and the styles of the characters selected or of
/// the active text layer (a value that differs between them shows empty). <see cref="StyleEdited"/> fires
/// when the user changes something here. Sizes show in points at the document's resolution; styles hold pixels.
/// </summary>
public partial class TextOptionsViewModel : ViewModelBase
{
    /// <summary>Steps of the number boxes, in points.</summary>
    public const decimal SizeStep = 1, LetterSpacingStep = 0.5m;

    private bool _loading;
    private bool _listsChange;
    private IReadOnlyList<string> _families = FontCatalog.Families;
    private IReadOnlyList<TextStyle> _styles = [new TextStyle()];
    private IReadOnlyList<string> _bullets = [];
    private string _lastBullet = BulletMarks[0];

    public TextOptionsViewModel()
    {
        Faces = FontCatalog.FacesOf(Style.FontFamily);
    }

    /// <summary>What to do to each of the styles.</summary>
    public event Action<Func<TextStyle, TextStyle>>? StyleEdited;

    /// <summary>The bullet to give to the paragraphs ("" = none).</summary>
    public event Action<string>? BulletEdited;

    /// <summary>The style of new text; the first one when several are shown.</summary>
    public TextStyle Style => _styles[0];

    /// <summary>Resolution of the document (see <see cref="SetDpi"/>).</summary>
    public double Dpi { get; private set; } = PrintSize.DefaultDpi;

    public IReadOnlyList<string> Families => _families;

    /// <summary>Styles of the chosen family (Light, Regular, Bold Italic…).</summary>
    [ObservableProperty] public partial IReadOnlyList<FontFace> Faces { get; private set; }

    /// <summary>Typing on the canvas: Done and Cancel are shown.</summary>
    [ObservableProperty] public partial bool IsEditing { get; set; }

    /// <summary>Set when the text uses a font this computer does not have.</summary>
    [ObservableProperty] public partial string? MissingFont { get; private set; }

    /// <summary>What that means for the text.</summary>
    [ObservableProperty] public partial string? MissingFontHelp { get; private set; }

    /// <summary>There is a text to give bullets to.</summary>
    [ObservableProperty] public partial bool HasText { get; private set; }

    /// <summary>Show the styles and bullets of a text in the bar (they are not reported as an edit).</summary>
    public void Load(IReadOnlyList<TextStyle> styles, IReadOnlyList<string> bullets)
    {
        HasText = true;
        if (!_bullets.SequenceEqual(bullets))
        {
            _bullets = bullets;
            _lastBullet = bullets.FirstOrDefault(b => b.Length > 0) ?? _lastBullet;
            NotifyBullets();
        }
        if (!_styles.SequenceEqual(styles))
            Show(styles);
    }

    /// <summary>No text is active: the bar keeps the style for the next one.</summary>
    public void LoadNone()
    {
        HasText = false;
        if (_bullets.Count > 0)
        {
            _bullets = [];
            NotifyBullets();
        }
        if (_styles.Count > 1)
            Show([Style]);
    }

    /// <summary>
    /// The document has another resolution: the next text keeps its size in points. False when nothing changed.
    /// </summary>
    public bool SetDpi(double dpi)
    {
        if (dpi == Dpi) return false;
        float ratio = (float)(dpi / Dpi);
        Dpi = dpi;
        Show([(Style with { Size = Style.Size * ratio, LetterSpacing = Style.LetterSpacing * ratio }).Sanitized()]);
        return true;
    }

    /// <summary>Change the style as the user does from the bar.</summary>
    public void Edit(Func<TextStyle, TextStyle> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (_loading) return;
        var styles = _styles.Select(s => change(s).Sanitized()).Distinct().ToList();
        if (_styles.SequenceEqual(styles)) return;
        Show(styles);
        StyleEdited?.Invoke(change);
    }

    private void Show(IReadOnlyList<TextStyle> styles)
    {
        _loading = true;
        try
        {
            bool newFamily = styles[0].FontFamily != Style.FontFamily;
            _styles = styles;
            var families = FontCatalog.Families; // opening a file can bring new ones
            if (newFamily || !ReferenceEquals(families, _families))
            {
                // A list box forgets its choice when its list changes, and is only told a value that is new to it.
                _listsChange = true;
                OnPropertyChanged(nameof(Family));
                OnPropertyChanged(nameof(Face));
                _families = families;
                OnPropertyChanged(nameof(Families));
                Faces = FontCatalog.FacesOf(Style.FontFamily);
                _listsChange = false;
            }
            var missing = styles.FirstOrDefault(s => !FontCatalog.IsInstalled(s.FontFamily));
            MissingFont = missing is null ? null : $"“{missing.FontFamily}” is not installed";
            MissingFontHelp = missing is null ? null : HelpFor(missing);
            OnPropertyChanged(string.Empty); // every value below comes from Style
        }
        finally
        {
            _loading = false;
        }
    }

    private static string HelpFor(TextStyle style)
    {
        const string everyday = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789éèêëàâçîïôùûüœÉÈÀÇ€&@#%.,;:!?'’\"-–()/+•";
        if (!FontCatalog.IsEmbedded(style.FontFamily))
            return "The saved picture of the text is shown; editing it uses another font";
        string lacking = FontCatalog.MissingCharacters(style.FontFamily, style.Face, everyday);
        return "This document brings its own copy of the font, with the characters it was made with." +
               (lacking.Length == 0 ? "" : $"\nNot in {style.Face.Name} (another font fills in): {string.Join(' ', lacking.EnumerateRunes())}");
    }

    private bool Differ<T>(Func<TextStyle, T> value) => _styles.Select(value).Distinct().Skip(1).Any();

    /// <summary>Another family keeps the style (bold, italic…) as close as it can.</summary>
    public string? Family
    {
        get => _listsChange || Differ(s => s.FontFamily) ? null : Style.FontFamily;
        set
        {
            if (value is null || value == Family) return;
            Edit(s => s.WithFace(FontCatalog.ClosestFace(value, s.Face)) with { FontFamily = value });
        }
    }

    public FontFace? Face
    {
        get => _listsChange || Differ(s => (s.FontFamily, s.Face))
            ? null
            : Faces.FirstOrDefault(f => f == Style.Face) ?? FontCatalog.ClosestFace(Style.FontFamily, Style.Face);
        set { if (value is not null) Edit(s => s.WithFace(FontCatalog.ClosestFace(s.FontFamily, value))); }
    }

    /// <summary>All of it is bold: when only a part is, the button makes the rest bold too.</summary>
    public bool IsBold
    {
        get => _styles.All(s => s.Weight >= 600);
        set => Edit(s => s.WithFace(FontCatalog.ClosestFace(s.FontFamily, s.Face with { Weight = value ? 700 : 400 })));
    }

    public bool IsItalic
    {
        get => _styles.All(s => s.Italic);
        set => Edit(s => s.WithFace(FontCatalog.ClosestFace(s.FontFamily, s.Face with { Italic = value })));
    }

    public decimal? Size
    {
        get => Differ(s => ToPoints(s.Size)) ? null : ToPoints(Style.Size);
        set { if (value is { } v && v != Size) EditLength(s => s with { Size = ToPixels(v) }); }
    }

    public decimal? LineSpacing
    {
        get => (decimal)Style.LineSpacing;
        set { if (value is { } v) Edit(s => s with { LineSpacing = (float)v }); }
    }

    public decimal? LetterSpacing
    {
        get => Differ(s => ToPoints(s.LetterSpacing)) ? null : ToPoints(Style.LetterSpacing);
        set { if (value is { } v && v != LetterSpacing) EditLength(s => s with { LetterSpacing = ToPixels(v) }); }
    }

    private void EditLength(Func<TextStyle, TextStyle> change)
    {
        Edit(change);
        OnPropertyChanged(string.Empty); // shows the value kept when the one typed was out of range
    }

    /// <summary>
    /// An arrow of a number box that is empty, because the values differ: each of them goes one step up or
    /// down (the box would set them all to its minimum). False when there is a single value.
    /// </summary>
    public bool StepSizes(int direction)
    {
        if (Size is not null) return false;
        Edit(s => s with { Size = s.Size + direction * ToPixels(SizeStep) });
        return true;
    }

    public bool StepLetterSpacings(int direction)
    {
        if (LetterSpacing is not null) return false;
        Edit(s => s with { LetterSpacing = s.LetterSpacing + direction * ToPixels(LetterSpacingStep) });
        return true;
    }

    private decimal ToPoints(float pixels) => Math.Round((decimal)(pixels * PrintSize.PointsPerInch / Dpi), 2);
    private float ToPixels(decimal points) => (float)((double)points * Dpi / PrintSize.PointsPerInch);

    public bool HasSeveralColors => Differ(s => s.Color);

    public Color Color
    {
        // With several colors, one that nobody can tell from the first but is not equal to it: the picker
        // only reports changes, and that first color can be chosen for all.
        get => Color.FromArgb(Style.Color.A, HasSeveralColors ? (byte)(Style.Color.R ^ 1) : Style.Color.R, Style.Color.G, Style.Color.B);
        set => Edit(s => s with { Color = new TextColor(value.R, value.G, value.B, value.A) });
    }

    public bool AntiAlias
    {
        get => Style.AntiAlias;
        set => Edit(s => s with { AntiAlias = value });
    }

    public bool IsLeft { get => Style.Align == TextAlign.Left; set => SetAlign(TextAlign.Left, value); }
    public bool IsCenter { get => Style.Align == TextAlign.Center; set => SetAlign(TextAlign.Center, value); }
    public bool IsRight { get => Style.Align == TextAlign.Right; set => SetAlign(TextAlign.Right, value); }
    public bool IsJustify { get => Style.Align == TextAlign.Justify; set => SetAlign(TextAlign.Justify, value); }

    private void SetAlign(TextAlign align, bool value)
    {
        if (value) Edit(s => s with { Align = align });
        else OnPropertyChanged(string.Empty); // clicking the active alignment keeps it
    }

    // --- Bullets ---

    public static IReadOnlyList<string> BulletMarks { get; } = ["•", "–", "▪", "▸", "✓", "○"];

    /// <summary>All the paragraphs are entries of a list.</summary>
    public bool IsBulleted
    {
        get => _bullets.Count > 0 && _bullets.All(b => b.Length > 0);
        set => EditBullet(value ? _lastBullet : "");
    }

    /// <summary>The mark the button gives.</summary>
    public string NextBullet => _lastBullet;

    /// <summary>The mark in use; null without a list, or when the marks differ. Choosing one makes a list.</summary>
    public string? BulletMark
    {
        get => IsBulleted && _bullets.Distinct().Count() == 1 ? _bullets[0] : null;
        set
        {
            if (string.IsNullOrEmpty(value) || value == BulletMark) return;
            _lastBullet = value;
            EditBullet(value);
        }
    }

    private void EditBullet(string bullet)
    {
        if (HasText) BulletEdited?.Invoke(bullet);
        NotifyBullets(); // also when nothing changed: the button shows what is there
    }

    private void NotifyBullets()
    {
        OnPropertyChanged(nameof(IsBulleted));
        OnPropertyChanged(nameof(NextBullet));
        OnPropertyChanged(nameof(BulletMark));
    }
}
