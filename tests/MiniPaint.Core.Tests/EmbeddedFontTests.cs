using MiniPaint.Core.Typography;
using SkiaSharp;

namespace MiniPaint.Core.Tests;

public class EmbeddedFontTests
{
    private static byte[] Font(string family, int height = 1000, int weight = 400, int kerning = 0)
    {
        var box = new GlyphOutline(1000);
        box.MoveTo(0, 0);
        box.LineTo(0, height);
        box.LineTo(800, height);
        box.LineTo(800, 0);
        var glyphs = new Dictionary<char, GlyphOutline> { ['a'] = box, ['b'] = box, ['é'] = box, ['│'] = box };
        return FontFileBuilder.Build(family, new FontFace(weight, 5, false), glyphs,
            new Dictionary<(char, char), int> { [('a', 'b')] = kerning }, 1600, 400);
    }

    private static EmbeddedFont Embedded(string family, int height = 1000, int weight = 400, int kerning = 0) =>
        new(family, new FontFace(weight, 5, false), Font(family, height, weight, kerning));

    private static string NewName() => $"Test {Guid.NewGuid():N}";

    private static float Width(string family, string text) =>
        TextLayout.Create(new TextContent(text, new TextStyle { FontFamily = family, Size = 100 })).Lines[0].Width;

    [Fact]
    public void BuiltFont_HasItsMetrics_CharactersAndKerning()
    {
        string family = NewName();
        FontCatalog.AddEmbedded([Embedded(family, kerning: -200)]);
        Assert.Equal(90, Width(family, "ab"), 0.01);
        Assert.Equal(100, Width(family, "ba"), 0.01);
        Assert.Equal("c", FontCatalog.MissingCharacters(family, "abcé│"));
        var layout = TextLayout.Create(new TextContent("a", new TextStyle { FontFamily = family, Size = 100 }));
        Assert.Equal(100, layout.LineHeight, 0.01);
        Assert.Equal(-50 + layout.Lines[0].Baseline, layout.InkBounds.Top, 1.0);
    }

    [Fact]
    public void Curves_FollowTheOriginal()
    {
        // A circle drawn with cubic curves, as in a PostScript font.
        const double r = 700, k = 0.5522847498 * r;
        var circle = new GlyphOutline(1600);
        circle.MoveTo(800 + r, 700);
        circle.CurveTo(800 + r, 700 + k, 800 + k, 700 + r, 800, 700 + r);
        circle.CurveTo(800 - k, 700 + r, 800 - r, 700 + k, 800 - r, 700);
        circle.CurveTo(800 - r, 700 - k, 800 - k, 700 - r, 800, 700 - r);
        circle.CurveTo(800 + k, 700 - r, 800 + r, 700 - k, 800 + r, 700);
        var file = FontFileBuilder.Build("Circle", FontFace.Regular, new Dictionary<char, GlyphOutline> { ['o'] = circle },
            new Dictionary<(char, char), int>(), 1600, 400);
        using var data = SKData.CreateCopy(file);
        using var typeface = SKTypeface.FromData(data);
        using var font = new SKFont(typeface, FontFileBuilder.UnitsPerEm) { Hinting = SKFontHinting.None, LinearMetrics = true };
        using var path = font.GetGlyphPath(font.GetGlyph('o'));
        using var measure = new SKPathMeasure(path);
        for (float at = 0; at < measure.Length; at += measure.Length / 100)
        {
            var p = measure.GetPosition(at);
            Assert.Equal(r, Math.Sqrt(Math.Pow(p.X - 800, 2) + Math.Pow(p.Y + 700, 2)), 1.5);
        }
    }

    [Fact]
    public void SameFontTwice_IsOneFont_AnotherVersionGetsAnotherName()
    {
        string family = NewName();
        Assert.Equal(family, FontCatalog.AddEmbedded([Embedded(family)])[family]);
        Assert.Equal(family, FontCatalog.AddEmbedded([Embedded(family)])[family]);
        Assert.Equal(family + " (2)", FontCatalog.AddEmbedded([Embedded(family, height: 500)])[family]);
        Assert.Single(FontCatalog.EmbeddedFiles(family));
        Assert.Equal(1, FontCatalog.Families.Count(f => f == family));
    }

    [Fact]
    public void Styles_AreChosenByWeight()
    {
        string family = NewName();
        FontCatalog.AddEmbedded([Embedded(family, 1000), Embedded(family, 500, weight: 700)]);
        Assert.Equal([400, 700], FontCatalog.FacesOf(family).Select(f => f.Weight));
        Assert.Equal(700, FontCatalog.ClosestFace(family, new FontFace(900, 5, true)).Weight);
        float Ink(int weight) => TextLayout.Create(new TextContent("a", new TextStyle { FontFamily = family, Size = 100, Weight = weight })).InkBounds.Height;
        Assert.True(Ink(400) > Ink(700) + 20);
    }

    [Fact]
    public void InstalledFont_GoesFirst_AndADamagedOneIsIgnored()
    {
        Assert.Equal("Arial", FontCatalog.AddEmbedded([Embedded("Arial")])["Arial"]);
        Assert.False(FontCatalog.IsEmbedded("Arial"));
        string family = NewName();
        FontCatalog.AddEmbedded([new EmbeddedFont(family, FontFace.Regular, new byte[] { 1, 2, 3, 4 })]);
        Assert.False(FontCatalog.IsAvailable(family));
    }
}
