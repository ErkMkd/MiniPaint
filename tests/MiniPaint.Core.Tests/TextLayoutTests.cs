using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Tests;

public class TextLayoutTests
{
    private static readonly TextStyle Style = new() { FontFamily = "Arial", Size = 20 };

    private static TextLayout Layout(string text, float boxWidth = 0, TextStyle? style = null) =>
        TextLayout.Create(new TextContent(text, style ?? Style, boxWidth));

    private static string[] LinesOf(TextLayout layout) =>
        layout.Lines.Select(l => layout.Content.Text[l.Start..l.End]).ToArray();

    [Fact]
    public void EmptyText_HasOneLineWithACaret()
    {
        var layout = Layout("");
        Assert.Single(layout.Lines);
        var (x, top, bottom) = layout.CaretAt(0);
        Assert.Equal(0, x);
        Assert.True(bottom - top > 15);
        Assert.True(layout.InkBounds.IsEmpty);
    }

    [Fact]
    public void Newlines_MakeLines_OneLineHeightApart()
    {
        var layout = Layout("One\n\nThree\n");
        Assert.Equal(["One", "", "Three", ""], LinesOf(layout));
        Assert.Equal(layout.LineHeight * 2, layout.Lines[2].Baseline - layout.Lines[0].Baseline, 1.0);
        var spaced = Layout("One\nTwo", style: Style with { LineSpacing = 2 });
        Assert.Equal(layout.LineHeight * 2, spaced.LineHeight, 0.01);
    }

    [Fact]
    public void Box_WrapsAtSpaces_AndEveryLineFits()
    {
        const string text = "Chef de projet informatique depuis dix ans dans une grande entreprise";
        var layout = Layout(text, 150);
        Assert.True(layout.Lines.Count > 3);
        Assert.Equal(text, string.Concat(LinesOf(layout)));
        Assert.All(layout.Lines, l => Assert.True(l.Width <= 150.1f, $"{l.Width}"));
        Assert.All(layout.Lines.SkipLast(1), l => Assert.Equal(' ', text[l.End - 1]));
        Assert.Equal(150, layout.Frame.Width);
    }

    [Fact]
    public void Box_BreaksInsideAWord_OnlyWhenItIsLongerThanALine()
    {
        var layout = Layout("a anticonstitutionnellement", 100);
        Assert.Equal("a ", LinesOf(layout)[0]);
        Assert.True(layout.Lines.Count >= 3);
        Assert.All(layout.Lines, l => Assert.True(l.Width <= 100.1f));
    }

    [Fact]
    public void Box_NarrowerThanOneCharacter_StillEnds() =>
        Assert.Equal(3, Layout("abc", 1).Lines.Count);

    [Theory]
    [InlineData("Compétences :")]      // ordinary space
    [InlineData("Compétences\u00A0:")] // no-break space
    public void Box_KeepsFrenchPunctuationWithItsWord(string text)
    {
        // Wide enough for both words, not for the colon after them: the last word goes down with it.
        float words = Layout("Les Compétences").Lines[0].Width;
        var layout = Layout("Les " + text, words + 3);
        Assert.Equal(["Les ", text], LinesOf(layout));
    }

    [Theory]
    [InlineData(TextAlign.Left, 0, 0)]
    [InlineData(TextAlign.Center, 0.5, -0.5)]
    [InlineData(TextAlign.Right, 1, -1)]
    public void Alignment_InABox_AndAroundThePoint(TextAlign align, double boxShare, double pointShare)
    {
        var style = Style with { Align = align };
        var box = Layout("Hello", 200, style).Lines[0];
        Assert.Equal((200 - box.Width) * boxShare, box.X, 0.01);
        var point = Layout("Hello", 0, style).Lines[0];
        Assert.Equal(point.Width * pointShare, point.X, 0.01);
    }

    [Fact]
    public void Justify_FillsWrappedLines_ButNotTheLastOne()
    {
        var layout = Layout("Gestion de projet et animation des équipes au quotidien", 180, Style with { Align = TextAlign.Justify });
        Assert.True(layout.Lines.Count > 1);
        Assert.All(layout.Lines.SkipLast(1), l => Assert.Equal(180, l.Width, 0.05));
        Assert.True(layout.Lines[^1].Width < 180);
    }

    [Fact]
    public void Kerning_TightensPairs()
    {
        float pair = Layout("AV").Lines[0].Width;
        float apart = Layout("A").Lines[0].Width + Layout("V").Lines[0].Width;
        Assert.True(pair < apart - 0.5f, $"{pair} vs {apart}");
    }

    [Fact]
    public void LetterSpacing_GoesBetweenLettersOnly()
    {
        float normal = Layout("HHHH").Lines[0].Width;
        float spaced = Layout("HHHH", style: Style with { LetterSpacing = 5 }).Lines[0].Width;
        Assert.Equal(normal + 15, spaced, 0.01);
    }

    [Fact]
    public void Tab_GoesToTheNextStop()
    {
        var layout = Layout("a\tb\nabc\tb");
        Assert.Equal(layout.CaretAt(2).X, layout.CaretAt(8).X, 0.01);
    }

    [Fact]
    public void Caret_AndHitTest_AgreeEverywhere()
    {
        var layout = Layout("Développeur senior — C# et Unity\nLyon, été 2026", 160);
        for (int i = 0; i <= layout.Content.Text.Length; i = i == layout.Content.Text.Length ? i + 1 : TextLayout.NextPosition(layout.Content.Text, i))
        {
            var (x, top, bottom) = layout.CaretAt(i);
            Assert.Equal(i, layout.HitTest(x, (top + bottom) / 2));
        }
    }

    [Fact]
    public void CaretSteps_TreatAccentsAndEmojiAsOne()
    {
        const string text = "e\u0301👨‍👩‍👧x";
        int afterAccent = TextLayout.NextPosition(text, 0);
        Assert.Equal(2, afterAccent);
        int afterFamily = TextLayout.NextPosition(text, afterAccent);
        Assert.Equal(text.Length - 1, afterFamily);
        Assert.Equal(afterAccent, TextLayout.PreviousPosition(text, afterFamily));
        Assert.Equal(0, TextLayout.PreviousPosition(text, afterAccent));
    }

    [Fact]
    public void MissingCharacters_AreDrawnWithAnotherFont()
    {
        Assert.Equal("☎", FontCatalog.MissingCharacters("Arial", "Tél ☎"));
        var layout = Layout("☎");
        Assert.False(layout.InkBounds.IsEmpty);
        // A phone sign takes the text color, not the emoji colors.
        using var image = TextRenderer.Render(Layout("☎", style: Style with { Size = 60, Color = new TextColor(200, 0, 0) }), 0, 0, TextMatrix.Identity).Pixels;
        var px = image.PixelsReadOnly;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 3] > 200)
                Assert.True(px[i] > 190 && px[i + 1] < 10 && px[i + 2] < 10);
        }
    }

    [Fact]
    public void RangeRects_CoverTheSelectedPartOfEachLine()
    {
        var layout = Layout("abc\ndef");
        var rects = layout.RangeRects(1, 5).ToList();
        Assert.Equal(2, rects.Count);
        Assert.Equal(layout.CaretAt(1).X, rects[0].Left, 0.01);
        Assert.Equal(layout.CaretAt(5).X, rects[1].Right, 0.01);
        Assert.Empty(layout.RangeRects(2, 2));
    }

    [Fact]
    public void Aliased_HasNoPartialPixels()
    {
        using var image = TextRenderer.Render(Layout("Amiga 500", style: Style with { AntiAlias = false }), 3, 4, TextMatrix.Identity).Pixels;
        var px = image.PixelsReadOnly;
        int solid = 0;
        for (int i = 3; i < px.Length; i += 4)
        {
            Assert.True(px[i] is 0 or 255);
            if (px[i] == 255) solid++;
        }
        Assert.True(solid > 100);
    }

    [Fact]
    public void HugeText_IsCutInsteadOfFillingMemory()
    {
        using var image = TextRenderer.Render(Layout(new string('W', 300), style: Style with { Size = 2000 }), 0, 0, TextMatrix.Identity).Pixels;
        Assert.True((long)image.Width * image.Height <= 100_000_000);
    }

    [Fact]
    public void Catalog_KnowsFontKindsAndStyles()
    {
        Assert.Contains("Arial", FontCatalog.Families);
        Assert.False(FontCatalog.IsInstalled("No Such Font"));
        Assert.Equal(FontCategory.SansSerif, FontCatalog.CategoryOf("Arial"));
        Assert.Equal(FontCategory.Serif, FontCatalog.CategoryOf("Times New Roman"));
        Assert.Equal(FontCategory.Monospace, FontCatalog.CategoryOf("Consolas"));
        Assert.Equal(FontCategory.Symbol, FontCatalog.CategoryOf("Wingdings"));
        var faces = FontCatalog.FacesOf("Arial");
        Assert.Contains(new FontFace(700, 5, true), faces);
        Assert.Equal(faces.Count, faces.Distinct().Count());
        Assert.Equal("Bold Italic", new FontFace(700, 5, true).Name);
        Assert.Equal(new FontFace(700, 5, false), FontCatalog.ClosestFace("Arial", new FontFace(650, 5, false)));
    }
}
