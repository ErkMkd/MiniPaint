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

/// <summary>
/// The fonts installed on this computer, and those that open documents brought along: families, their styles
/// and what kind they are.
/// </summary>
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

    private sealed record EmbeddedFace(EmbeddedFont Font, SKTypeface Typeface);

    /// <summary>Fonts of documents, by family. They stay until the program closes: text can be pasted anywhere.</summary>
    private static readonly ConcurrentDictionary<string, EmbeddedFace[]> Embedded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock EmbeddedGate = new();
    private static volatile string[]? _families;

    /// <summary>Font families, in alphabetical order.</summary>
    public static IReadOnlyList<string> Families => _families ?? LazyFamilies.Value;

    public static string DefaultFamily { get; } =
        Installed.Value.Contains("Segoe UI") ? "Segoe UI" : LazyFamilies.Value.FirstOrDefault() ?? "Arial";

    public static bool IsInstalled(string family) => Installed.Value.Contains(family);

    /// <summary>True for a font that is not installed but came with a document: some of its characters may be missing.</summary>
    public static bool IsEmbedded(string family) => !IsInstalled(family) && Embedded.ContainsKey(family);

    /// <summary>True when text in this font can be drawn as it should be.</summary>
    public static bool IsAvailable(string family) => IsInstalled(family) || Embedded.ContainsKey(family);

    /// <summary>
    /// Make the fonts of a document usable. An installed font goes before one of the same name, which may lack
    /// characters. Returns the name to use for each family: two documents can bring different parts of one font.
    /// </summary>
    public static IReadOnlyDictionary<string, string> AddEmbedded(IEnumerable<EmbeddedFont> fonts)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        lock (EmbeddedGate)
        {
            bool added = false;
            foreach (var family in fonts.GroupBy(f => f.Family, StringComparer.OrdinalIgnoreCase))
            {
                names[family.Key] = family.Key;
                if (IsInstalled(family.Key)) continue;
                var faces = family.DistinctBy(f => f.Face).ToList();
                string name = family.Key;
                for (int i = 2; IsInstalled(name) || (Embedded.TryGetValue(name, out var known) && !AreSame(known, faces)); i++)
                    name = $"{family.Key} ({i})";
                names[family.Key] = name;
                if (Embedded.ContainsKey(name)) continue;

                var loaded = faces.Select(f => (Font: f, Typeface: Load(f))).Where(f => f.Typeface is not null)
                    .Select(f => new EmbeddedFace(f.Font with { Family = name }, f.Typeface!)).ToArray();
                if (loaded.Length == 0) continue; // damaged: as if the font were not there
                Embedded[name] = loaded;
                added = true;
                foreach (var key in Typefaces.Keys.Where(k => k.Family.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    Typefaces.TryRemove(key, out _);
                FacesByFamily.TryRemove(name, out _);
                Categories.TryRemove(name, out _);
            }
            if (added) _families = [.. LazyFamilies.Value.Concat(Embedded.Keys).Order(StringComparer.CurrentCultureIgnoreCase)];
        }
        return names;

        static bool AreSame(EmbeddedFace[] known, List<EmbeddedFont> faces) =>
            known.Length == faces.Count && faces.All(f => known.Any(k => k.Font.HasSameFile(f)));

        static SKTypeface? Load(EmbeddedFont font)
        {
            using var data = SKData.CreateCopy(font.File.Span);
            return SKTypeface.FromData(data);
        }
    }

    /// <summary>The files of a font that came with a document; empty for the others.</summary>
    public static IReadOnlyList<EmbeddedFont> EmbeddedFiles(string family) =>
        IsEmbedded(family) ? [.. Embedded[family].Select(f => f.Font)] : [];

    /// <summary>The styles of a family, lightest first, upright before italic (never empty).</summary>
    public static IReadOnlyList<FontFace> FacesOf(string family) => FacesByFamily.GetOrAdd(family, static name =>
    {
        if (IsEmbedded(name))
            return [.. Embedded[name].Select(f => f.Font.Face).OrderBy(f => Math.Abs(f.Width - 5)).ThenBy(f => f.Weight).ThenBy(f => f.Italic)];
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
    public static FontFace ClosestFace(string family, FontFace wanted) => Closest(FacesOf(family), f => f, wanted);

    private static T Closest<T>(IEnumerable<T> faces, Func<T, FontFace> faceOf, FontFace wanted) => faces
        .MinBy(item => Distance(faceOf(item), wanted))!;

    private static int Distance(FontFace f, FontFace wanted) =>
        (f.Italic == wanted.Italic ? 0 : 1000) + Math.Abs(f.Weight - wanted.Weight) + 100 * Math.Abs(f.Width - wanted.Width);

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
    public static string MissingCharacters(string family, string text) => MissingCharacters(family, FontFace.Regular, text);

    /// <summary>The same for one style: those of a font that came with a document do not have the same characters.</summary>
    public static string MissingCharacters(string family, FontFace face, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var typeface = TypefaceFor(family, face);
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
        if (IsEmbedded(key.Family))
            return Closest(Embedded[key.Family], f => f.Font.Face, key.Face).Typeface;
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
            // A letter comes in the weight of the others; the symbol font has a single one.
            if (!key.Color && Rune.IsValid(key.CodePoint) && Rune.IsLetterOrDigit(new Rune(key.CodePoint)) &&
                TypefaceFor(DefaultFamily, key.Face) is var letters && HasGlyph(letters, key.CodePoint))
                return letters;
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
