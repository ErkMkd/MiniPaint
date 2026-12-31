using System.Text.RegularExpressions;
using MiniPaint.Core.Typography;

namespace MiniPaint.PdfImport;

/// <summary>What the name of a font in a PDF says: "ABCDEF+AauxPro-BoldItalic" is Aaux Pro, bold, italic.</summary>
internal sealed partial record PdfFontName(string FullName, string Family, FontFace Face, bool SaysWeight)
{
    private static readonly (string Word, int Weight)[] Weights =
    [
        ("Hairline", 100), ("Thin", 100), ("ExtraLight", 200), ("UltraLight", 200), ("SemiLight", 350), ("Semilight", 350), ("Light", 300),
        ("Regular", 400), ("Roman", 400), ("Normal", 400), ("Book", 400), ("Medium", 500), ("SemiBold", 600), ("Semibold", 600),
        ("DemiBold", 600), ("Demibold", 600), ("Demi", 600), ("ExtraBold", 800), ("Extrabold", 800), ("UltraBold", 800), ("Bold", 700),
        ("ExtraBlack", 950), ("Black", 900), ("Heavy", 900)
    ];

    // Case matters: a style word starts with a capital, so "Pushkin" is not a thin or italic font.

    private static readonly Regex Pattern = new(
        @"^(?<family>.+?)[-, ]*(?<width>Narrow|SemiCondensed|SemiCond|Condensed|Cond)?[-, ]*" +
        $"(?<weight>{string.Join('|', Weights.Select(w => w.Word))})?" +
        @"[-, ]*(?<width2>Condensed|Cond)?[-, ]*(?<italic>Italic|Oblique|(?<=-\w*)It)?$",
        RegexOptions.CultureInvariant);

    [GeneratedRegex(@"^[A-Z]{6}\+")]
    private static partial Regex SubsetTag();

    [GeneratedRegex(@"(PSMT|PS|MT)(?=$|[-,])")]
    private static partial Regex MakerTag();

    [GeneratedRegex(@"(?<=\p{Ll})(?=[\p{Lu}\d])|(?<=\p{Lu})(?=\p{Lu}\p{Ll})")]
    private static partial Regex WordStart();

    public static PdfFontName Parse(string baseName)
    {
        string name = MakerTag().Replace(SubsetTag().Replace(baseName.Trim(), ""), "").Trim();
        if (name.Length == 0) name = "PDF Font";
        var match = Pattern.Match(name);
        string family = match.Groups["family"].Value.Trim('-', ',', ' ');
        string weightWord = match.Groups["weight"].Value;
        int weight = Weights.FirstOrDefault(w => w.Word == weightWord).Weight;
        string width = match.Groups["width"].Value + match.Groups["width2"].Value;
        var face = new FontFace(weight == 0 ? 400 : weight,
            width.Length == 0 ? 5 : width.StartsWith("Semi", StringComparison.Ordinal) ? 4 : 3, match.Groups["italic"].Success);
        return new PdfFontName(name, WordStart().Replace(family, " "), face, weight != 0);
    }

    /// <summary>The family of this computer the name stands for; null when there is none.</summary>
    public string? InstalledFamily()
    {
        foreach (string candidate in new[] { FullName, Family + (Face.Width < 5 ? "Narrow" : ""), Family })
        {
            string key = Key(candidate);
            if (Installed.Value.TryGetValue(key, out var family) ||
                Replacements.TryGetValue(key, out var other) && Installed.Value.TryGetValue(other, out family))
                return family;
        }
        return null;
    }

    /// <summary>The fonts every PDF reader has, and what Windows has of the same design.</summary>
    private static readonly Dictionary<string, string> Replacements = new()
    {
        ["helvetica"] = "arial", ["times"] = "timesnewroman", ["courier"] = "couriernew", ["zapfdingbats"] = "segoeuisymbol"
    };

    private static readonly Lazy<Dictionary<string, string>> Installed = new(() => FontCatalog.Families
        .Where(FontCatalog.IsInstalled).GroupBy(Key).ToDictionary(g => g.Key, g => g.First()));

    private static string Key(string name) => new([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}
