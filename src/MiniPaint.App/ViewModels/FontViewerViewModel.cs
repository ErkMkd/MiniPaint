using CommunityToolkit.Mvvm.ComponentModel;
using MiniPaint.Core.Typography;

namespace MiniPaint.App.ViewModels;

public sealed record FontKindOption(FontCategory? Category, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One font family of the viewer's list.</summary>
public sealed class FontFamilyItem(string name)
{
    private string? _searchText;

    public string Name { get; } = name;

    /// <summary>
    /// Family and style names: Windows files "Arial Black" and "Arial Narrow" under Arial, and they
    /// are still found by those names.
    /// </summary>
    public string SearchText => _searchText ??= Name + " " +
        string.Join(' ', FontCatalog.FacesOf(Name).Select(f => f.Width < 5 ? f.Name + " Narrow" : f.Name));
}

/// <summary>A style of the selected family, with the sample it is shown on.</summary>
public sealed record FontFaceItem(string Family, FontFace Face, string Sample);

/// <summary>
/// Font viewer: every installed font on the user's own text, filtered by name and kind, with the
/// styles and characters of the selected one. <see cref="Changed"/> fires on every choice so the
/// canvas can preview it.
/// </summary>
public partial class FontViewerViewModel : ViewModelBase
{
    private const string DefaultSample = "Portez ce vieux whisky au juge blond qui fume";
    private const int MaxSampleLength = 80;

    private readonly IReadOnlyList<FontFamilyItem> _all;
    /// <summary>The style last chosen, looked for in each family.</summary>
    private FontFace _wantedFace;
    private bool _facePicked;
    private bool _updating;

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial FontKindOption SelectedKind { get; set; }
    [ObservableProperty] public partial string SampleText { get; set; }
    [ObservableProperty] public partial double SampleSize { get; set; } = 26;
    [ObservableProperty] public partial IReadOnlyList<FontFamilyItem> Fonts { get; private set; } = [];
    [ObservableProperty] public partial string CountText { get; private set; } = "";

    /// <summary>The row selected in the list (none while the filter hides the current font).</summary>
    [ObservableProperty] public partial FontFamilyItem? SelectedFont { get; set; }

    /// <summary>The font shown in detail, and the one OK takes.</summary>
    [ObservableProperty] public partial FontFamilyItem? Current { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<FontFaceItem> Faces { get; private set; } = [];
    [ObservableProperty] public partial FontFaceItem? SelectedFace { get; set; }

    /// <summary>Characters of the sample and of everyday French the font lacks.</summary>
    [ObservableProperty] public partial string? MissingText { get; private set; }

    public FontViewerViewModel(string family, FontFace face, string? sample)
    {
        _all = FontCatalog.Families.Select(f => new FontFamilyItem(f)).ToList();
        _wantedFace = face;
        SelectedKind = Kinds[0];
        SampleText = ShortSample(sample);
        ApplyFilter();
        SelectedFont = Fonts.FirstOrDefault(f => f.Name.Equals(family, StringComparison.OrdinalIgnoreCase));

        // Style names and kinds are read from the font files: do it ahead of the first search.
        Task.Run(() =>
        {
            foreach (var font in _all)
            {
                _ = font.SearchText;
                FontCatalog.CategoryOf(font.Name);
            }
        });
    }

    public event Action? Changed;

    public FontKindOption[] Kinds { get; } =
    [
        new(null, "All fonts"),
        new(FontCategory.SansSerif, "Sans serif"),
        new(FontCategory.Serif, "Serif"),
        new(FontCategory.Monospace, "Monospace"),
        new(FontCategory.Script, "Script / handwriting"),
        new(FontCategory.Decorative, "Decorative"),
        new(FontCategory.Symbol, "Symbols")
    ];

    public string Specimen { get; } =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZ\nabcdefghijklmnopqrstuvwxyz\n0123456789 € % & @ # + / ( ) • – —\nàâäçéèêëîïôöùûüÿœæ ÀÂÇÉÈÊŒ « » ’ …";

    /// <summary>
    /// <paramref name="style"/> in the chosen font. Bold and italic words stay so, unless a style of the font was picked.
    /// </summary>
    public TextStyle ApplyTo(TextStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (Current is not { } font || SelectedFace is not { } face) return style;
        return style.WithFace(_facePicked ? face.Face : FontCatalog.ClosestFace(font.Name, style.Face)) with { FontFamily = font.Name };
    }

    private string ShownSample => string.IsNullOrWhiteSpace(SampleText) ? DefaultSample : SampleText;

    /// <summary>What the list shows (the default sentence when the box is empty).</summary>
    public string DisplayedSample => ShownSample;

    /// <summary>The first line of the text being edited, else a sentence with every letter.</summary>
    private static string ShortSample(string? text)
    {
        string line = text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? DefaultSample;
        return line.Length <= MaxSampleLength ? line : line[..TextLayout.PreviousPosition(line, MaxSampleLength)];
    }

    private void ApplyFilter()
    {
        var words = SearchText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kind = SelectedKind.Category;
        Fonts = _all.Where(f =>
            words.All(w => f.SearchText.Contains(w, StringComparison.CurrentCultureIgnoreCase)) &&
            (kind is null || FontCatalog.CategoryOf(f.Name) == kind)).ToList();
        CountText = Fonts.Count == 1 ? "1 font" : $"{Fonts.Count} fonts";
        // The current font stays while the filter hides it, so searching does not change the image.
        SelectedFont = Current is not null && Fonts.Contains(Current) ? Current : null;
    }

    private void UpdateFaces()
    {
        if (Current is not { } font) return;
        _updating = true;
        Faces = FontCatalog.FacesOf(font.Name).Select(f => new FontFaceItem(font.Name, f, ShownSample)).ToList();
        var closest = FontCatalog.ClosestFace(font.Name, _wantedFace);
        SelectedFace = Faces.FirstOrDefault(f => f.Face == closest);
        _updating = false;
        UpdateMissing();
    }

    private void UpdateMissing()
    {
        if (Current is not { } font) return;
        string missing = FontCatalog.MissingCharacters(font.Name, ShownSample + Specimen);
        MissingText = missing.Length == 0 ? null : $"Not in this font (another one fills in): {string.Join(' ', missing.EnumerateRunes())}";
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnSelectedKindChanged(FontKindOption value) => ApplyFilter();

    partial void OnSampleTextChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayedSample));
        UpdateFaces();
    }

    partial void OnSelectedFontChanged(FontFamilyItem? value)
    {
        if (value is null || value == Current) return;
        Current = value;
        UpdateFaces();
        Changed?.Invoke();
    }

    partial void OnSelectedFaceChanged(FontFaceItem? value)
    {
        if (_updating || value is null) return;
        _wantedFace = value.Face;
        _facePicked = true;
        Changed?.Invoke();
    }
}
