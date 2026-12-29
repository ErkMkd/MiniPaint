using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using SkiaSharp;

namespace MiniPaint.Core.Typography;

public enum FontCategory
{
    SansSerif,
    Serif,
    Monospace,
    Script,
    Decorative,
    Symbol
}

/// <summary>One style of a font family.</summary>
/// <param name="Weight">400 is regular, 700 bold.</param>
/// <param name="Width">5 is normal, less is condensed.</param>
public sealed record FontFace(int Weight, int Width, bool Italic)
{
    public static readonly FontFace Regular = new(400, 5, false);

    /// <summary>"Regular", "Semibold Italic", "Condensed Bold"…</summary>
    public string Name
    {
        get
        {
            var parts = new List<string>(3);
            if (Width != 5) parts.Add(WidthNames[Math.Clamp(Width, 1, 9)]);
            string weight = WeightName(Weight);
            if (weight != "Regular" || (Width == 5 && !Italic)) parts.Add(weight);
            if (Italic) parts.Add("Italic");
            return string.Join(' ', parts);
        }
    }

    public override string ToString() => Name;

    private static readonly string[] WidthNames =
        ["", "Ultra Condensed", "Extra Condensed", "Condensed", "Semi Condensed", "", "Semi Expanded", "Expanded", "Extra Expanded", "Ultra Expanded"];

    private static string WeightName(int weight) => weight switch
    {
        <= 150 => "Thin",
        <= 250 => "Extra Light",
        <= 325 => "Light",
        <= 375 => "Semilight",
        <= 450 => "Regular",
        <= 550 => "Medium",
        <= 650 => "Semibold",
        <= 750 => "Bold",
        <= 850 => "Extra Bold",
        _ => "Black"
    };
}

/// <summary>The fonts installed on this computer: families, their styles and what kind they are.</summary>
public static class FontCatalog
{
    private static readonly SKFontManager Manager = SKFontManager.Default;

    private static readonly Lazy<string[]> LazyFamilies = new(() => Manager.GetFontFamilies()
        .Where(f => !string.IsNullOrWhiteSpace(f) && !f.StartsWith('@')) // @ = vertical variants
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.CurrentCultureIgnoreCase)
        .ToArray());

    private static readonly Lazy<HashSet<string>> Installed =
        new(() => new HashSet<string>(LazyFamilies.Value, StringComparer.OrdinalIgnoreCase));

    private static readonly ConcurrentDictionary<(string Family, FontFace Face), SKTypeface> Typefaces = new();
    private static readonly ConcurrentDictionary<(int CodePoint, bool Color, FontFace Face), SKTypeface?> Fallbacks = new();
    private static readonly ConcurrentDictionary<string, FontFace[]> FacesByFamily = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, FontCategory> Categories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Installed font families, in alphabetical order.</summary>
    public static IReadOnlyList<string> Families => LazyFamilies.Value;

    public static string DefaultFamily { get; } =
        Installed.Value.Contains("Segoe UI") ? "Segoe UI" : LazyFamilies.Value.FirstOrDefault() ?? "Arial";

    public static bool IsInstalled(string family) => Installed.Value.Contains(family);

    /// <summary>The styles of a family, lightest first, upright before italic (never empty).</summary>
    public static IReadOnlyList<FontFace> FacesOf(string family) => FacesByFamily.GetOrAdd(family, static name =>
    {
        using var styles = Manager.GetFontStyles(name);
        // Windows also lists slanted copies of every style: they fall together with the real italics.
        var faces = styles
            .Select(s => new FontFace(s.Weight, s.Width, s.Slant != SKFontStyleSlant.Upright))
            .Distinct()
            .OrderBy(f => Math.Abs(f.Width - 5)).ThenBy(f => f.Weight).ThenBy(f => f.Italic)
            .ToArray();
        return faces.Length > 0 ? faces : [FontFace.Regular];
    });

    /// <summary>The style of <paramref name="family"/> closest to <paramref name="wanted"/>.</summary>
    public static FontFace ClosestFace(string family, FontFace wanted) => FacesOf(family)
        .MinBy(f => (f.Italic == wanted.Italic ? 0 : 1000) + Math.Abs(f.Weight - wanted.Weight) + 100 * Math.Abs(f.Width - wanted.Width))!;

    /// <summary>What kind of font it is, from the classification stored in the font file.</summary>
    public static FontCategory CategoryOf(string family) => Categories.GetOrAdd(family, static name =>
    {
        var typeface = TypefaceFor(name, FontFace.Regular);
        const uint os2Tag = 0x4F532F32; // "OS/2"
        byte[] os2 = typeface.TryGetTableData(os2Tag, out var table) && table.Length >= 42 ? table : new byte[42];
        int familyClass = os2[30];
        int panoseKind = os2[32], panoseSerif = os2[33], panoseSpacing = os2[35];

        if (panoseKind == 5 || familyClass == 12 || IsSymbolFont(typeface)) return FontCategory.Symbol;
        if (panoseKind == 3 || familyClass == 10) return FontCategory.Script;
        if (typeface.IsFixedPitch || (panoseKind == 2 && panoseSpacing == 9)) return FontCategory.Monospace;
        if (panoseKind == 4 || familyClass == 9) return FontCategory.Decorative;
        if (panoseKind == 2 && panoseSerif is >= 2 and <= 10) return FontCategory.Serif;
        if (panoseKind == 2 && panoseSerif is >= 11 and <= 15) return FontCategory.SansSerif;
        return familyClass is >= 1 and <= 7 ? FontCategory.Serif : FontCategory.SansSerif;
    });

    /// <summary>The characters of <paramref name="text"/> the font has no glyph for (another font replaces them).</summary>
    public static string MissingCharacters(string family, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var typeface = TypefaceFor(family, FontFace.Regular);
        var missing = new StringBuilder();
        foreach (var rune in text.EnumerateRunes().Distinct())
        {
            if (!Rune.IsWhiteSpace(rune) && !Rune.IsControl(rune) && !HasGlyph(typeface, rune.Value))
                missing.Append(rune);
        }
        return missing.ToString();
    }

    /// <summary>The font to draw with; a default one when the family is not installed.</summary>
    internal static SKTypeface TypefaceFor(string family, FontFace face) => Typefaces.GetOrAdd((family, face), static key =>
    {
        var style = new SKFontStyle(key.Face.Weight, key.Face.Width,
            key.Face.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        return Manager.MatchFamily(key.Family, style)
            ?? Manager.MatchFamily(DefaultFamily, style)
            ?? SKTypeface.Default;
    });

    /// <summary>
    /// A font that has <paramref name="codePoint"/>, for characters the chosen one lacks. Signs such as
    /// ☎ ✉ come from the symbol font, so they take the text color, unless color is asked for.
    /// </summary>
    internal static SKTypeface? FallbackFor(int codePoint, bool color, FontFace face) =>
        Fallbacks.GetOrAdd((codePoint, color, face), static key =>
        {
            if (!key.Color && TypefaceFor("Segoe UI Symbol", FontFace.Regular) is var symbols &&
                HasGlyph(symbols, key.CodePoint))
                return symbols;
            var style = new SKFontStyle(key.Face.Weight, key.Face.Width,
                key.Face.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            if (Manager.MatchCharacter(DefaultFamily, style, null, key.CodePoint) is not { } match) return null;
            // One object per font, so characters of the same font are shaped together (joined emoji).
            var shared = TypefaceFor(match.FamilyName, key.Face);
            return HasGlyph(shared, key.CodePoint) ? shared : match;
        });

    /// <summary>Icon fonts (Wingdings, Segoe MDL2…) have no plain letters.</summary>
    private static bool IsSymbolFont(SKTypeface typeface) =>
        !HasGlyph(typeface, 'a') || !HasGlyph(typeface, 'e');

    private static readonly ConditionalWeakTable<SKTypeface, SKFont> GlyphLookups = new();

    internal static bool HasGlyph(SKTypeface typeface, int codePoint) =>
        GlyphLookups.GetValue(typeface, static t => new SKFont(t)).ContainsGlyph(codePoint);
}
