using System.IO.Compression;
using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Project;
using MiniPaint.Core.Typography;
using UglyToad.PdfPig;

namespace MiniPaint.Core.Tests;

/// <summary>Several styles in one text, and bullets.</summary>
public class RichTextTests
{
    private static readonly TextStyle Style = new() { FontFamily = "Arial", Size = 20 };
    private static readonly TextColor Red = new(220, 0, 0);

    private static TextStyle Bold(TextStyle style) => style with { Weight = 700 };

    private static TextContent Text(string text, float boxWidth = 0) => new(text, Style, boxWidth);

    /// <summary>"Eric **Martin** ici"</summary>
    private static TextContent Mixed() => Text("Eric Martin ici").WithStyle(5, 11, Bold);

    private static string Describe(TextContent content)
    {
        int at = 0;
        return string.Concat(content.AllRuns.Select(r =>
        {
            string part = content.Text.Substring(at, r.Length);
            at += r.Length;
            return r.Style.Weight == 700 ? $"[{part}]" : part;
        }));
    }

    private static DocumentWorkspace NewWorkspace() => new(PaintDocument.CreateBlank("Test", 400, 300));

    private static TextEditSession Edit(DocumentWorkspace ws, TextContent content, float boxWidth = 0)
    {
        ws.BeginNewText(Style, 20, 30, boxWidth);
        var edit = ws.ActiveTextEdit!;
        edit.Insert(content);
        return edit;
    }

    // --- Content ---

    [Fact]
    public void WithStyle_SplitsAndJoinsRuns()
    {
        var mixed = Mixed();
        Assert.Equal("Eric [Martin] ici", Describe(mixed));
        Assert.Equal("Eric [Mar]tin ici", Describe(mixed.WithStyle(8, 15, s => s with { Weight = 400 })));
        Assert.Equal(Text(mixed.Text), mixed.WithStyle(0, 15, s => s with { Weight = 400 })); // as if it never had two
        Assert.Equal(Mixed(), mixed);
        Assert.Equal(Mixed().GetHashCode(), mixed.GetHashCode());
        Assert.NotEqual(Text(mixed.Text), mixed);
        Assert.Equal(700, mixed.WithStyle(0, 5, Bold).Style.Weight); // Style is the one it starts with
    }

    [Fact]
    public void AlignmentAndLineSpacing_AreTheSameForTheWholeText()
    {
        var content = Mixed().WithStyle(5, 7, s => s with { Align = TextAlign.Right, LineSpacing = 1.5f, AntiAlias = false, Size = 30 });
        Assert.All(content.Runs, r => Assert.Equal((TextAlign.Right, 1.5f, false), (r.Style.Align, r.Style.LineSpacing, r.Style.AntiAlias)));
        Assert.Equal([20, 30, 20, 20], content.Runs.Select(r => r.Style.Size));
        // Also without any character to restyle.
        Assert.Equal(TextAlign.Center, Mixed().WithStyle(3, 3, s => s with { Align = TextAlign.Center }).Runs[1].Style.Align);
    }

    [Fact]
    public void Replace_KeepsTheStylesAround()
    {
        var mixed = Mixed();
        Assert.Equal("Eric [Mar]--[tin] ici", Describe(mixed.Replace(8, 8, "--", Style)));
        Assert.Equal("Eric ici", Describe(mixed.Replace(5, 12, "", Style)));
        Assert.Empty(mixed.Replace(5, 12, "", Style).Runs);
        Assert.Equal("Er[tin] ici", Describe(mixed.Replace(2, 8, "", Style)));
        Assert.Equal(700, mixed.Replace(0, 15, "", Bold(Style)).Style.Weight); // the style of what comes next
        Assert.Equal("Eric/ic [MarMartin] ici", Describe(mixed.Replace(4, 5, "/", Style).Replace(5, 5, mixed.Slice(2, 8))));
    }

    [Fact]
    public void StylesIn_IgnoresSpaces_UnlessThereIsNothingElse()
    {
        var content = Text("ab\ncd").WithStyle(2, 3, s => s with { Size = 50 });
        Assert.Equal([20], content.StylesIn(0, 5).Select(s => s.Size));
        Assert.Equal([50], content.StylesIn(2, 3).Select(s => s.Size));
        Assert.Equal(2, Mixed().StylesIn(0, 15).Count);
        Assert.Equal(700, Assert.Single(Mixed().StylesIn(11, 11)).Weight); // what would be typed after "Martin"
    }

    [Fact]
    public void Damaged_Runs_AreFittedToTheText()
    {
        TextRun[] runs = [new(2, Style), new(-5, Style), new(100, Bold(Style)), new(3, Style)];
        Assert.Equal("ab[cd]", Describe(TextContent.Create("abcd", Style, runs, null, 0)));
        Assert.Equal("ab[c]", Describe(TextContent.Create("abc", Style, [runs[0], new(1, Bold(Style))], null, 0)));
        Assert.Equal("a[bcd]", Describe(TextContent.Create("abcd", Style, [new(1, Style), new(1, Bold(Style))], null, 0)));
        var bullets = TextContent.Create("a\nb", Style, null, ["•", null, "x", "y"], 0).Bullets;
        Assert.Equal(["•", ""], bullets);
        Assert.Empty(TextContent.Create("a\nb", Style, null, ["\n", "much too long"], 0).Bullets);
    }

    // --- Bullets of paragraphs ---

    [Fact]
    public void Bullets_AreGivenToTheParagraphsTouched()
    {
        var content = Text("one\ntwo\nthree");
        Assert.Equal(["", "•", ""], content.WithBullet(5, 5, "•").Bullets);
        Assert.Equal(["•", "•", ""], content.WithBullet(1, 6, "•").Bullets);
        Assert.Equal(["•", "", ""], content.WithBullet(0, 4, "•").Bullets); // selected with its line break
        Assert.Equal(content, content.WithBullet(0, 13, "•").WithBullet(0, 13, ""));
    }

    [Theory]
    [InlineData(3, 3, "\n", "•,•,–,")]  // Enter at the end of an entry: another one
    [InlineData(0, 0, "\n", "•,•,–,")]
    [InlineData(3, 4, "", "•,")]        // joined: the first one stays
    [InlineData(1, 6, "", "•,")]
    [InlineData(0, 4, "", "–,")]        // deleted from its start: the next one stays
    [InlineData(0, 6, "x", "•,")]
    [InlineData(8, 8, "\n", "•,–,,")]
    [InlineData(5, 5, "a\nb\nc", "•,–,–,–,")]
    public void Replace_KeepsBulletsWithTheirParagraphs(int start, int end, string text, string expected)
    {
        var content = Text("one\ntwo\nend").WithBullet(0, 0, "•").WithBullet(4, 4, "–");
        var bullets = content.Replace(start, end, text, Style).Bullets;
        Assert.Equal(expected, string.Join(',', bullets));
    }

    [Fact]
    public void CopiedEntries_BringTheirBullets()
    {
        var list = Text("one\ntwo").WithBullet(0, 7, "•");
        var target = Text("title\n\nend");
        Assert.Equal(["", "•", "•", ""], target.Replace(6, 6, list.Slice(0, 7)).Bullets);
        Assert.Equal(["", "•", "", ""], target.Replace(6, 6, list.Slice(0, 4)).Bullets); // whole line with its break
        Assert.Empty(target.Replace(6, 6, list.Slice(0, 2)).Bullets); // some words only
        Assert.Equal(["", "•", ""], target.Replace(5, 6, list.Slice(3, 7)).Bullets);
    }

    // --- Layout ---

    [Fact]
    public void Lines_AreAsTallAsTheirTallestCharacters()
    {
        var small = TextLayout.Create(Text("a\nb\nc"));
        var big = TextLayout.Create(Text("a\nb\nc").WithStyle(2, 3, s => s with { Size = 40 }));
        float Step(TextLayout l, int line) => l.Lines[line].Baseline - l.Lines[line - 1].Baseline;
        Assert.Equal(small.Lines[0], big.Lines[0] with { Width = small.Lines[0].Width });
        Assert.InRange(Step(big, 1), Step(small, 1) + 15, Step(small, 1) + 22); // 18 more above the baseline
        Assert.InRange(Step(big, 2), Step(small, 2) + 3, Step(small, 2) + 7);   // and 5 below
        Assert.True(big.Lines[1].Bottom - big.Lines[1].Top > 1.9 * (big.Lines[0].Bottom - big.Lines[0].Top));

        // A space that does not show at the end of a line changes nothing.
        var space = TextLayout.Create(Text("a \nb\nc").WithStyle(1, 2, s => s with { Size = 40 }));
        Assert.Equal(small.Lines.Select(l => l.Baseline), space.Lines.Select(l => l.Baseline));
    }

    [Fact]
    public void Caret_HasTheHeightOfTheTextThere_AndHitTestAgrees()
    {
        var content = Text("grand petit et grand encore", 120).WithStyle(0, 5, s => s with { Size = 36 }).WithStyle(6, 11, Bold).WithBullet(0, 0, "•");
        var layout = TextLayout.Create(content);
        Assert.True(layout.Lines.Count > 1);
        var (_, top, bottom) = layout.CaretAt(3);
        var (_, smallTop, smallBottom) = layout.CaretAt(8);
        Assert.InRange((bottom - top) / (smallBottom - smallTop), 1.7f, 1.9f);
        for (int i = 0; i <= content.Text.Length; i++)
        {
            var (x, t, b) = layout.CaretAt(i);
            Assert.Equal(i, layout.HitTest(x, (t + b) / 2));
        }
    }

    [Fact]
    public void Colors_AreDrawnWhereTheyBelong()
    {
        var content = Text("HHHH HHHH").WithStyle(5, 9, s => s with { Color = Red });
        var layout = TextLayout.Create(content);
        var image = TextRenderer.Render(layout, 0, 0, TextMatrix.Identity);
        using var pixels = image.Pixels;
        float middle = layout.CaretAt(5).X - 2;
        var px = pixels.PixelsReadOnly;
        int left = 0, right = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 3] < 255) continue;
            bool isLeft = i / 4 % pixels.Width + image.X < middle;
            Assert.Equal(isLeft ? 0 : 220, px[i]);
            if (isLeft) left++; else right++;
        }
        Assert.True(left > 100 && right > 100);
        // Only the color differs: the letters are where they were.
        Assert.Equal(TextLayout.Create(Text("HHHH HHHH")).Lines[0].Width, layout.Lines[0].Width, 0.01);
    }

    [Theory]
    [InlineData(TextAlign.Left)]
    [InlineData(TextAlign.Justify)]
    [InlineData(TextAlign.Center)]
    [InlineData(TextAlign.Right)]
    public void BulletedText_WrapsBesideItsBullet(TextAlign align)
    {
        const string text = "Gestion de projet et animation des équipes au quotidien";
        var plain = TextLayout.Create(Text(text, 180).WithStyle(0, 0, s => s with { Align = align }));
        var layout = TextLayout.Create(plain.Content.WithBullet(0, 0, "•"));
        Assert.True(layout.Lines.Count > 1);
        Assert.All(layout.Lines, l => Assert.InRange(l.X, 20, 180));
        Assert.All(layout.Lines, l => Assert.InRange(l.X + l.Width, 20, 180.1f));
        Assert.Equal(plain.Frame.Width, layout.Frame.Width);
        // The bullet stands before the first line only.
        Assert.InRange(layout.InkBounds.Left, layout.Lines.Min(l => l.X) - 21, layout.Lines[0].X - 10);
        Assert.Equal(layout.Lines[0].X, layout.CaretAt(0).X, 0.01);
    }

    [Fact]
    public void Bullets_LineUp_WhateverTheEntriesStartWith()
    {
        var content = Text("Unity : moteur\nBlender : 3D").WithStyle(0, 5, s => s with { Weight = 700, Color = Red, Size = 26 }).WithBullet(0, 20, "–");
        var layout = TextLayout.Create(content);
        Assert.Equal(layout.Lines[0].X, layout.Lines[1].X);
        Assert.Equal(0, layout.Frame.Left);
        Assert.Equal(20, layout.Lines[0].X, 0.01);
        // A mark that the font does not have, wider than usual.
        Assert.True(TextLayout.Create(Text("ok").WithBullet(0, 0, "✓✓✓")).Lines[0].X > 40);
        // An empty entry shows its bullet, and the caret after it.
        var empty = TextLayout.Create(Text("").WithBullet(0, 0, "•"));
        Assert.False(empty.InkBounds.IsEmpty);
        Assert.Equal(20, empty.CaretAt(0).X, 0.01);
    }

    // --- Typing ---

    [Fact]
    public void Typing_TakesTheStyleBefore_OrTheOneChosen()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Mixed());
        edit.MoveCaret(11, false);
        edit.Insert("s");
        Assert.Equal("Eric [Martins] ici", Describe(edit.Content));
        edit.MoveEnd(true, false);
        float height = edit.CaretLine() is var (top, bottom) ? (float)(bottom.Y - top.Y) : 0;
        edit.Insert(" ");
        edit.SetStyle(s => Bold(s) with { Size = 40 });
        Assert.Equal("Eric [Martins] ici ", Describe(edit.Content)); // nothing to change yet
        Assert.Equal(700, Assert.Single(edit.CurrentStyles).Weight);
        Assert.Equal(height * 2, edit.CaretLine().Bottom.Y - edit.CaretLine().Top.Y, 0.1);
        edit.Insert("x");
        edit.Insert("y");
        Assert.Equal("Eric [Martins] ici [xy]", Describe(edit.Content));
        Assert.Equal(40, edit.Content.StyleAt(18).Size);

        // Turned on and off again, or left behind: no trace.
        edit.MoveCaret(4, false);
        edit.SetStyle(Bold);
        edit.MoveCaret(4, false);
        Assert.Equal(400, edit.TypingStyle.Weight);
    }

    [Fact]
    public void SetStyle_ChangesTheSelection_OrTheWordAroundTheCaret()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Text("Eric Martin\n\nici"));
        edit.SelectWordAt(6);
        edit.SetStyle(Bold);
        Assert.Equal("Eric [Martin]\n\nici", Describe(edit.Content));
        edit.MoveCaret(2, false);
        edit.SetStyle(Bold);
        Assert.Equal("[Eric] [Martin]\n\nici", Describe(edit.Content));
        edit.Undo();
        Assert.Equal("Eric [Martin]\n\nici", Describe(edit.Content));

        // An empty line takes the size of its line break.
        edit.MoveCaret(12, false);
        float before = edit.Layout.Lines[2].Baseline;
        edit.SetStyle(s => s with { Size = 60 });
        Assert.True(edit.Layout.Lines[2].Baseline > before + 30);
        Assert.Equal(20, edit.Content.StyleAt(13).Size);
    }

    [Fact]
    public void SetStyle_KeepsWhatElseDiffers_AndUndoesOneThingAtATime()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Mixed());
        edit.SelectAll();
        for (byte r = 1; r < 9; r++)
            edit.SetStyle(s => s with { Color = new TextColor(r, 0, 0) });
        edit.SetStyle(s => s with { Size = 30 });
        Assert.Equal("Eric [Martin] ici", Describe(edit.Content));
        Assert.All(edit.Content.Runs, r => Assert.Equal((8, 30f), (r.Style.Color.R, r.Style.Size)));
        edit.Undo();
        Assert.All(edit.Content.Runs, r => Assert.Equal((8, 20f), (r.Style.Color.R, r.Style.Size)));
        edit.Undo();
        Assert.Equal(Mixed(), edit.Content);
    }

    [Theory]
    [InlineData("Titre\nsuite", 0)]
    [InlineData("avant\nTitre\nsuite", 6)]
    [InlineData("avant\nTitre", 6)] // the last line has no line break of its own
    public void LineErasedAndTypedAgain_KeepsItsStyle(string text, int at)
    {
        using var ws = NewWorkspace();
        foreach (bool letterByLetter in new[] { false, true })
        {
            var edit = Edit(ws, Text(text));
            edit.SelectParagraphAt(at);
            edit.SetStyle(s => Bold(s) with { Size = 40 });
            if (letterByLetter)
            {
                edit.MoveCaret(at + 5, false);
                for (int i = 0; i < 5; i++) edit.Backspace();
            }
            else
            {
                edit.Delete();
            }
            Assert.Equal((700, 40f), (edit.TypingStyle.Weight, edit.TypingStyle.Size));
            edit.SetBullet("•"); // changes nothing to it
            edit.SetStyle(s => s with { Align = TextAlign.Right });
            Assert.Equal(TextAlign.Right, Assert.Single(edit.CurrentStyles).Align);
            edit.Insert("New");
            Assert.Equal(text.Replace("Titre", "[New]"), Describe(edit.Content).Replace("[New\n]", "[New]\n"));
            Assert.Equal(40, edit.Content.StyleAt(at).Size);
            ws.CancelTextEdit();
        }
    }

    [Fact]
    public void Enter_GoesOnInTheSameStyle_AlsoInTheMiddle()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Text("one\nend"));
        edit.SelectParagraphAt(0);
        edit.SetStyle(Bold);
        edit.MoveCaret(3, false);
        edit.NewParagraph();
        edit.Insert("two");
        Assert.Equal("[one\ntwo\n]end", Describe(edit.Content));
        edit.SetStyle(s => s with { Weight = 400 }); // for what comes next
        edit.NewParagraph();
        edit.NewParagraph();
        edit.Insert("three");
        Assert.Equal("[one\ntwo]\n\nthree\nend", Describe(edit.Content));

        // Lines without text keep their own height when the one above goes.
        edit = Edit(ws, Text("a\n\n\nb").WithStyle(3, 4, s => s with { Size = 60 }));
        edit.MoveCaret(3, false);
        edit.Backspace();
        Assert.Equal(60, edit.TypingStyle.Size);
    }

    [Fact]
    public void FontThenBold_AreTwoSteps()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Text("Eric"));
        edit.SelectAll();
        edit.SetStyle(s => s with { FontFamily = "Georgia" });
        edit.SetStyle(Bold);
        edit.Undo();
        Assert.Equal(("Georgia", 400), (edit.Content.Style.FontFamily, edit.Content.Style.Weight));
    }

    [Fact]
    public void PreviewStyle_StartsFromTheOriginalEachTime()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Mixed());
        var original = edit.Content;
        edit.EndStep();
        edit.PreviewStyle(original, s => s with { FontFamily = "Impact", Weight = 400 });
        edit.PreviewStyle(original, s => s with { FontFamily = "Georgia" });
        Assert.Equal("Eric [Martin] ici", Describe(edit.Content));
        Assert.All(edit.Content.Runs, r => Assert.Equal("Georgia", r.Style.FontFamily));
        edit.Undo();
        Assert.Equal(original, edit.Content);
    }

    [Fact]
    public void Lists_GoOnWithEnter_AndEndWithEnterOrBackspace()
    {
        using var ws = NewWorkspace();
        ws.BeginNewText(Style, 20, 30, 0);
        var edit = ws.ActiveTextEdit!;
        edit.SetBullet("•");
        edit.Insert("one");
        edit.NewParagraph();
        edit.Insert("two");
        Assert.Equal(["•", "•"], edit.Content.Bullets);
        edit.NewParagraph();
        edit.NewParagraph(); // in an empty entry
        Assert.Equal("one\ntwo\n", edit.Text);
        Assert.Equal(["•", "•", ""], edit.Content.Bullets);
        edit.NewParagraph();
        Assert.Equal("one\ntwo\n\n", edit.Text);

        edit.MoveCaret(4, false);
        edit.Backspace();
        Assert.Equal(["•", "", "", ""], edit.Content.Bullets);
        Assert.Equal("one\ntwo\n\n", edit.Text);
        edit.Backspace();
        Assert.Equal("onetwo\n\n", edit.Text);
        edit.Undo();
        edit.Undo();
        Assert.Equal(["•", "•", "", ""], edit.Content.Bullets);
    }

    [Fact]
    public void CopiedText_KeepsItsStyles()
    {
        using var ws = NewWorkspace();
        var edit = Edit(ws, Mixed());
        edit.MoveCaret(3, false);
        edit.MoveCaret(8, true);
        var copied = edit.CopySelection();
        Assert.Equal("c [Mar]", Describe(copied));
        edit.MoveEnd(true, false);
        edit.Insert(copied);
        Assert.Equal("Eric [Martin] icic [Mar]", Describe(edit.Content));
        Assert.Equal(edit.Text.Length, edit.Caret);
    }

    // --- Layers ---

    [Fact]
    public void WholeLayer_IsRestyled_AndUndone()
    {
        using var ws = NewWorkspace();
        Edit(ws, Mixed());
        ws.CommitTextEdit();
        var layer = ws.Document.ActiveLayer!;
        ws.SetTextStyle(layer, s => s with { Size = 32 });
        Assert.Equal("Eric [Martin] ici", Describe(layer.Text!.Content));
        Assert.All(layer.Text.Content.Runs, r => Assert.Equal(32, r.Style.Size));
        ws.SetTextBullet(layer, "▪");
        Assert.Equal(["▪"], layer.Text!.Content.Bullets);
        ws.History.Undo();
        ws.History.Undo();
        Assert.Equal(Mixed(), layer.Text!.Content);
        ws.SetTextBullet(layer, ""); // nothing to do: no step
        Assert.True(ws.History.CanRedo);
    }

    [Fact]
    public void FreeTransform_ScalesEveryStyle()
    {
        using var ws = NewWorkspace();
        Edit(ws, Text("Big small").WithStyle(0, 3, s => s with { Size = 30, LetterSpacing = 2 })).SetBullet("•");
        ws.CommitTextEdit();
        var layer = ws.Document.ActiveLayer!;
        ws.BeginTransform();
        ws.ActiveTransform!.ScaleX = ws.ActiveTransform.ScaleY = 2;
        ws.CommitTransform();
        var content = layer.Text!.Content;
        Assert.Equal([60, 40], content.Runs.Select(r => r.Style.Size));
        Assert.Equal(4, content.Runs[0].Style.LetterSpacing);
        Assert.Equal(["•"], content.Bullets);
        Assert.True(layer.Text.Matrix.IsIdentity);
        Assert.Null(content.Scaled(0.02)); // one of them would be too small
    }

    [Fact]
    public void OneMissingFont_KeepsTheSavedPixels()
    {
        using var ws = NewWorkspace();
        Edit(ws, Mixed().WithStyle(12, 15, s => s with { FontFamily = "No Such Font" }));
        ws.CommitTextEdit();
        var layer = ws.Document.ActiveLayer!;
        Assert.False(layer.Text!.Content.HasItsFonts);
        using var scaled = PixelOps.ScaleBuffer(layer.Pixels, layer.Pixels.Width * 2, layer.Pixels.Height * 2);
        DocumentResize.ResizeImage(ws.Document, 800, 600);
        Assert.Equal(scaled.PixelsReadOnly.ToArray(), layer.Pixels.PixelsReadOnly.ToArray());
        using var stream = new MemoryStream();
        Assert.Equal(new PdfExportResult(0, 1), PdfExport.Write(ws.Document, stream, "CV"));
    }

    // --- Files ---

    private static string TempProject() => Path.Combine(Path.GetTempPath(), $"minipaint_rich_{Guid.NewGuid():N}.minipaint");

    [Fact]
    public void Project_KeepsStylesAndBullets_InVersion7()
    {
        var path = TempProject();
        try
        {
            using var ws = NewWorkspace();
            Edit(ws, Mixed().Replace(15, 15, "\nsuite", Style with { Color = Red, Italic = true, LetterSpacing = 1.5f, FontFamily = "Georgia" }).WithBullet(16, 16, "✓"), 150);
            ws.CommitTextEdit();
            ws.SaveProject(path);
            using (var zip = ZipFile.OpenRead(path))
            using (var stream = zip.GetEntry("manifest.json")!.Open())
                Assert.Equal(7, System.Text.Json.JsonDocument.Parse(stream).RootElement.GetProperty("version").GetInt32());

            using var loaded = ProjectSerializer.Load(path);
            var content = loaded.Layers[1].Text!.Content;
            Assert.Equal(ws.Document.Layers[1].Text!.Content, content);
            Assert.Equal(4, content.Runs.Count);
            Assert.Equal(["", "✓"], content.Bullets);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Project_IsNamedAfterItsFile()
    {
        string path = TempProject(), renamed = TempProject();
        try
        {
            using var ws = NewWorkspace();
            ws.SaveProject(path);
            using (var loaded = ProjectSerializer.Load(path))
                Assert.Equal(Path.GetFileNameWithoutExtension(path), loaded.Name);
            File.Move(path, renamed);
            using var again = ProjectSerializer.Load(renamed);
            Assert.Equal(Path.GetFileNameWithoutExtension(renamed), again.Name);
        }
        finally
        {
            File.Delete(path);
            File.Delete(renamed);
        }
    }

    [Fact]
    public void Pdf_KeepsMixedTextAsText_WithItsBullets()
    {
        using var ws = new DocumentWorkspace(PaintDocument.CreateBlank("CV", 620, 400, transparent: false, dpi: 75));
        Edit(ws, Text("Unity : moteur\nBlender").WithStyle(0, 5, s => Bold(s) with { Color = Red }).WithStyle(15, 22, s => s with { FontFamily = "Georgia", Size = 30 })
            .WithBullet(0, 10, "•").WithBullet(16, 16, "✓"));
        ws.CommitTextEdit();
        using var stream = new MemoryStream();
        Assert.Equal(new PdfExportResult(1, 0), PdfExport.Write(ws.Document, stream, "CV"));
        using var pdf = PdfDocument.Open(stream.ToArray());
        var page = pdf.GetPage(1);
        Assert.Equal("• Unity : moteur✓ Blender", page.Text);
        Assert.Empty(page.GetImages());

        var letters = page.Letters;
        Assert.Contains("Bold", letters[2].FontName);
        Assert.DoesNotContain("Bold", letters[8].FontName);
        Assert.Contains("Georgia", letters[^1].FontName);
        Assert.Equal((220 / 255.0, 0.0, 0.0), RgbOf(letters[2]));
        Assert.Equal((0.0, 0.0, 0.0), RgbOf(letters[8]));
        Assert.True(letters[2].Location.X - letters[0].Location.X > 15); // text starts beside the bullet

        static (double, double, double) RgbOf(UglyToad.PdfPig.Content.Letter letter)
        {
            var (r, g, b) = letter.Color.ToRGBValues();
            return (Math.Round(r * 255) / 255, g, b);
        }
    }
}
