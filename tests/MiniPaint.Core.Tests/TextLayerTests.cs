using System.IO.Compression;
using MiniPaint.Core.Clipboard;
using MiniPaint.Core.Document;
using MiniPaint.Core.History;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Project;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Tests;

public class TextLayerTests
{
    private static readonly TextStyle Style = new() { FontFamily = "Arial", Size = 24, Color = new TextColor(10, 20, 30) };

    private static DocumentWorkspace NewWorkspace() => new(PaintDocument.CreateBlank("Test", 300, 200));

    private static Layer AddText(DocumentWorkspace ws, string text, double x = 20, double y = 30, float boxWidth = 0)
    {
        ws.BeginNewText(Style, x, y, boxWidth);
        ws.ActiveTextEdit!.Insert(text);
        ws.CommitTextEdit();
        return ws.Document.ActiveLayer!;
    }

    private static (double X, double Y) AnchorOf(Layer layer) => (layer.OffsetX + layer.Text!.AnchorX, layer.OffsetY + layer.Text.AnchorY);

    // --- Adding, editing, undo ---

    [Fact]
    public void NewText_IsOneUndoStep_AndNamesItsLayer()
    {
        using var ws = NewWorkspace();
        var background = ws.Document.ActiveLayer!;
        ws.BeginNewText(Style, 20, 30, 0);
        foreach (char c in "Eric Martin") ws.ActiveTextEdit!.Insert(c.ToString());
        Assert.Equal(2, ws.Document.Layers.Count); // shown while typing
        Assert.False(ws.History.CanUndo);
        ws.CommitTextEdit();

        var layer = ws.Document.ActiveLayer!;
        Assert.Equal("Eric Martin", layer.Name);
        Assert.Equal((20, 30), AnchorOf(layer));
        Assert.True(PixelOps.TryGetOpaqueBounds(layer.Pixels, out _, out _, out int w, out _));
        Assert.True(w > 80);

        ws.History.Undo();
        Assert.Same(background, Assert.Single(ws.Document.Layers));
        Assert.Equal(background.Id, ws.Document.ActiveLayerId);
        ws.History.Redo();
        Assert.Equal("Eric Martin", ws.Document.ActiveLayer!.Text!.Content.Text);
    }

    [Fact]
    public void NewText_LeftEmptyOrCancelled_LeavesNoTrace()
    {
        using var ws = NewWorkspace();
        ws.Document.IsDirty = false;
        ws.BeginNewText(Style, 20, 30, 0);
        ws.CommitTextEdit();
        Assert.Single(ws.Document.Layers);

        ws.BeginNewText(Style, 20, 30, 0);
        ws.ActiveTextEdit!.Insert("draft");
        ws.CancelTextEdit();
        Assert.Single(ws.Document.Layers);
        Assert.False(ws.History.CanUndo);
        Assert.False(ws.Document.IsDirty);
    }

    [Fact]
    public void EditText_UndoRedo_AndCancel()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Before");
        var pixels = layer.Pixels.PixelsReadOnly.ToArray();

        Assert.True(ws.BeginTextEdit(layer));
        ws.ActiveTextEdit!.SelectAll();
        ws.ActiveTextEdit.Insert("After the change");
        ws.CancelTextEdit();
        Assert.Equal("Before", layer.Text!.Content.Text);
        Assert.Equal(pixels, layer.Pixels.PixelsReadOnly.ToArray());

        ws.BeginTextEdit(layer);
        ws.ActiveTextEdit!.Insert(" and after");
        ws.CommitTextEdit();
        Assert.Equal("Before and after", layer.Name);
        ws.History.Undo();
        Assert.Equal("Before", layer.Text!.Content.Text);
        Assert.Equal("Before", layer.Name);
        Assert.Equal(pixels, layer.Pixels.PixelsReadOnly.ToArray());
        ws.History.Redo();
        Assert.Equal("Before and after", layer.Text!.Content.Text);
    }

    [Fact]
    public void EditText_WithoutChange_RecordsNothing()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Same");
        var last = ws.History.Latest;
        ws.BeginTextEdit(layer);
        ws.ActiveTextEdit!.MoveHome(true, false);
        ws.CommitTextEdit();
        Assert.Same(last, ws.History.Latest);
    }

    [Fact]
    public void EmptyingAText_DeletesItsLayer_AndUndoBringsItBack()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Gone");
        ws.BeginTextEdit(layer);
        ws.ActiveTextEdit!.SelectAll();
        ws.ActiveTextEdit.DeleteSelection();
        ws.CommitTextEdit();
        Assert.Single(ws.Document.Layers);
        ws.History.Undo();
        Assert.Equal("Gone", ws.Document.Layers[1].Text!.Content.Text);
    }

    [Fact]
    public void ChosenName_IsKept_CopyFollowsItsText()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Title");
        var copy = (Layer)ws.DuplicateNode(layer)!;
        Assert.Equal("Title copy", copy.Name);
        ws.BeginTextEdit(copy);
        ws.ActiveTextEdit!.Insert(" 2");
        ws.CommitTextEdit();
        Assert.Equal("Title 2", copy.Name);
        Assert.Equal("Title", layer.Text!.Content.Text);

        layer.Name = "Header";
        ws.BeginTextEdit(layer);
        ws.ActiveTextEdit!.Insert("!");
        ws.CommitTextEdit();
        Assert.Equal("Header", layer.Name);
    }

    public static TheoryData<string> OtherActions => ["add layer", "opacity", "duplicate", "undo", "transform", "mask"];

    [Theory]
    [MemberData(nameof(OtherActions))]
    public void AnyOtherAction_EndsTheEditFirst(string action)
    {
        using var ws = NewWorkspace();
        ws.BeginNewText(Style, 20, 30, 0);
        ws.ActiveTextEdit!.Insert("Typed");
        var layer = ws.ActiveTextEdit.Layer;
        switch (action)
        {
            case "add layer": ws.AddLayerAboveActive("Next"); break;
            case "opacity": ws.History.Execute(LayerPropertyCommand.Opacity(layer, 0.5f)); break;
            case "duplicate": ws.DuplicateNode(layer); break;
            case "undo": ws.History.Undo(); break;
            case "transform": ws.BeginTransform(); break;
            case "mask": ws.AddLayerMask(); break;
        }
        Assert.False(ws.IsEditingText);
        if (action == "undo")
        {
            Assert.Single(ws.Document.Layers);
            return;
        }
        Assert.Equal("Typed", layer.Text!.Content.Text);
        if (ws.IsTransforming) ws.CancelTransform();
        while (ws.History.CanUndo) ws.History.Undo();
        Assert.Single(ws.Document.Layers);
    }

    // --- Session ---

    [Fact]
    public void Session_UndoesByWord()
    {
        using var ws = NewWorkspace();
        ws.BeginNewText(Style, 0, 0, 0);
        var edit = ws.ActiveTextEdit!;
        foreach (char c in "un deux") edit.Insert(c.ToString());
        edit.Undo();
        Assert.Equal("un ", edit.Text);
        edit.Undo();
        edit.Undo();
        Assert.Equal("", edit.Text);
        Assert.False(edit.CanUndo);
        edit.Redo();
        Assert.Equal("un", edit.Text);
    }

    [Fact]
    public void Session_KeysAndSelection()
    {
        using var ws = NewWorkspace();
        ws.BeginNewText(Style, 0, 0, 0);
        var edit = ws.ActiveTextEdit!;
        edit.Insert("Chef de projet\r\nLyon\u0007");
        Assert.Equal("Chef de projet\nLyon", edit.Text);
        edit.MoveLeft(word: true, extend: false);
        Assert.Equal(15, edit.Caret);
        edit.MoveLine(-1, false);
        Assert.Equal(0, edit.Caret);
        edit.MoveRight(word: true, extend: true);
        Assert.Equal("Chef ", edit.SelectedText);
        edit.Insert("Cheffe ");
        Assert.Equal("Cheffe de projet\nLyon", edit.Text);
        edit.MoveEnd(false, false);
        edit.Backspace(word: true);
        Assert.Equal("Cheffe de \nLyon", edit.Text);
        edit.SelectWordAt(1);
        Assert.Equal("Cheffe", edit.SelectedText);
        edit.SelectParagraphAt(12);
        Assert.Equal("Lyon", edit.SelectedText);
        edit.MoveHome(true, false);
        edit.Delete();
        Assert.Equal("heffe de \nLyon", edit.Text);
    }

    [Fact]
    public void Session_DragEdge_WrapsAndKeepsTheOtherEdge()
    {
        using var ws = NewWorkspace();
        ws.BeginNewText(Style with { Align = TextAlign.Center }, 150, 20, 0);
        var edit = ws.ActiveTextEdit!;
        edit.Insert("one two three four");
        double left = edit.EdgeHandle(right: false).X;
        edit.DragEdge(right: true, left + 90, 0);
        Assert.True(edit.Content.IsBox);
        Assert.True(edit.Layout.Lines.Count > 1);
        Assert.Equal(left, edit.EdgeHandle(right: false).X, 0.01);
        double right = edit.EdgeHandle(right: true).X;
        edit.DragEdge(right: false, left - 40, 0);
        Assert.Equal(right, edit.EdgeHandle(right: true).X, 0.01);
        Assert.Equal(130, edit.Content.BoxWidth, 0.01);
    }

    // --- Style outside an edit ---

    [Fact]
    public void SetTextStyle_QuickChangesAreOneStep()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Color");
        for (byte r = 50; r < 60; r++)
            ws.SetTextStyle(layer, s => s with { Color = new TextColor(r, 0, 0) });
        Assert.Equal(59, layer.Text!.Content.Style.Color.R);
        ws.History.Undo();
        Assert.Equal(Style.Color, layer.Text!.Content.Style.Color);
        ws.SetTextStyle(layer, s => s with { Size = 40 }); // after an undo: a step of its own
        ws.History.Undo();
        Assert.Equal(24, layer.Text!.Content.Style.Size);
        ws.History.Undo();
        Assert.Single(ws.Document.Layers);
    }

    // --- Transform and resize ---

    [Fact]
    public void FreeTransform_Scale_ChangesTheFontSize_AndStaysEditable()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Scale me");
        var before = layer.Text!;
        ws.BeginTransform();
        ws.ActiveTransform!.ScaleX = ws.ActiveTransform.ScaleY = 2;
        ws.CommitTransform();
        Assert.Equal(48, layer.Text!.Content.Style.Size);
        Assert.True(layer.Text.Matrix.IsIdentity);
        ws.History.Undo();
        Assert.Equal(before, layer.Text);
        ws.History.Redo();
        Assert.Equal(48, layer.Text!.Content.Style.Size);
    }

    [Fact]
    public void FreeTransform_Rotation_IsKept_AndEditingGoesOnInPlace()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Sideways", 100, 100);
        int length = layer.Pixels.Width;
        ws.BeginTransform();
        ws.ActiveTransform!.RotationDegrees = 90;
        ws.CommitTransform();
        Assert.Equal(24, layer.Text!.Content.Style.Size, 0.02);
        Assert.InRange(layer.Pixels.Height, length - 3, length + 3);

        ws.BeginTextEdit(layer);
        var edit = ws.ActiveTextEdit!;
        var (top, bottom) = edit.CaretLine();
        Assert.Equal(top.Y, bottom.Y, 0.01); // the caret lies down with the text
        Assert.Equal(edit.Text.Length, edit.HitTest((top.X + bottom.X) / 2, top.Y));
        edit.Insert("!!!");
        ws.CommitTextEdit();
        Assert.True(layer.Pixels.Height > length);
    }

    [Fact]
    public void FreeTransform_Cancel_RestoresTheText()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Stay");
        var before = layer.Text;
        ws.BeginTransform();
        ws.ActiveTransform!.ScaleX = 3;
        ws.RefreshTransformPreview();
        Assert.NotEqual(before, layer.Text);
        ws.CancelTransform();
        Assert.Equal(before, layer.Text);
    }

    [Fact]
    public void ImageSize_ScalesText_AndUndoRestoresIt()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Resize", 40, 60, boxWidth: 100);
        ws.History.Record(DocumentResizeCommand.ImageSize(ws.Document, 600, 400, ws.NotifyChanged));
        Assert.Equal(48, layer.Text!.Content.Style.Size);
        Assert.Equal(200, layer.Text.Content.BoxWidth, 0.01);
        Assert.Equal((80, 120), AnchorOf(layer));
        ws.History.Undo();
        Assert.Equal(24, layer.Text!.Content.Style.Size);
        Assert.Equal((40, 60), AnchorOf(layer));
    }

    [Fact]
    public void MissingFont_KeepsTheSavedPixels_WhenResized()
    {
        using var ws = NewWorkspace();
        ws.BeginNewText(Style with { FontFamily = "No Such Font" }, 20, 30, 0);
        ws.ActiveTextEdit!.Insert("Font");
        ws.CommitTextEdit();
        var layer = ws.Document.ActiveLayer!;
        using var scaled = PixelOps.ScaleBuffer(layer.Pixels, layer.Pixels.Width * 2, layer.Pixels.Height * 2);
        DocumentResize.ResizeImage(ws.Document, 600, 400);
        Assert.Equal(scaled.PixelsReadOnly.ToArray(), layer.Pixels.PixelsReadOnly.ToArray());
        Assert.Equal(48, layer.Text!.Content.Style.Size);
        Assert.Equal((40, 60), AnchorOf(layer));
    }

    // --- Ending an edit ---

    [Fact]
    public void ChangesUndoneWhileTyping_LeaveTheLayerExactlyAsItWas()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Saved");
        // Pixels that drawing the text again does not give, like those of a font that is not installed.
        var saved = new byte[40 * 20 * 4];
        Array.Fill(saved, (byte)77);
        layer.ReplacePixels(new PixelBuffer(40, 20, (byte[])saved.Clone()), new byte[40 * 20]);
        ws.History.Clear();
        ws.Document.IsDirty = false;

        Assert.True(ws.BeginTextEdit(layer));
        ws.ActiveTextEdit!.Insert("x");
        Assert.NotEqual(saved, layer.Pixels.PixelsReadOnly.ToArray());
        ws.ActiveTextEdit.Undo();
        ws.CommitTextEdit();

        Assert.Equal(saved, layer.Pixels.PixelsReadOnly.ToArray());
        Assert.Equal(40 * 20, layer.Mask!.Length);
        Assert.False(ws.History.CanUndo);
        Assert.False(ws.Document.IsDirty);
    }

    [Fact]
    public void MoreChangesThanTheEditCanUndo_AreStillRecorded()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "A");
        ws.History.Clear();
        ws.BeginTextEdit(layer);
        for (int i = 0; i < 205; i++) ws.ActiveTextEdit!.Insert(" ");
        while (ws.ActiveTextEdit!.CanUndo) ws.ActiveTextEdit.Undo();
        ws.CommitTextEdit();
        Assert.Equal("A     ", layer.Text!.Content.Text);
        ws.History.Undo();
        Assert.Equal("A", layer.Text!.Content.Text);
    }

    [Fact]
    public void EditingInAClosedGroup_OpensIt()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Inside");
        var inner = ws.GroupNode(layer, "Inner")!;
        var outer = ws.GroupNode(inner, "Outer")!;
        inner.IsExpanded = outer.IsExpanded = false;
        Assert.True(ws.BeginTextEdit(layer));
        Assert.True(inner.IsExpanded && outer.IsExpanded);
        ws.CommitTextEdit();

        inner.IsExpanded = false;
        ws.Document.ActiveLayerId = inner.Id;
        ws.BeginNewText(Style, 20, 30, 0);
        Assert.True(inner.IsExpanded);
        Assert.Same(inner, ws.ActiveTextEdit!.Layer.Parent);
    }

    [Fact]
    public void ChangeThatCannotBeDrawn_IsReported_AndChangesNothing()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Text");
        ws.BeginTextEdit(layer);
        var edit = ws.ActiveTextEdit!;
        layer.Dispose(); // every drawing fails from here
        Assert.Throws<ObjectDisposedException>(() => edit.Insert("x")); // nobody listens

        Exception? reported = null;
        ws.DrawingFailed += ex => reported = ex;
        edit.Insert("x");
        Assert.IsType<ObjectDisposedException>(reported);
        Assert.Equal("Text", edit.Text);
        Assert.False(edit.CanUndo);
        Assert.False(edit.IsModified);
        ws.Document.DetachNode(layer.Id);
    }

    // --- Pixels are protected ---

    [Fact]
    public void PixelTools_LeaveTextAlone_UntilRasterized()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Protected");
        var pixels = layer.Pixels.PixelsReadOnly.ToArray();
        ws.SelectAll();
        ws.Cut(new ImageClipboard());
        Assert.Equal(pixels, layer.Pixels.PixelsReadOnly.ToArray());
        ws.BeginTransform();
        Assert.False(ws.IsSelectionTransform);
        ws.CancelTransform();
        ws.Deselect();
        ws.AddLayerMask();
        Assert.False(ws.ApplyLayerMask());

        Assert.True(ws.RasterizeLayer());
        Assert.False(layer.IsText);
        Assert.Equal(pixels, layer.Pixels.PixelsReadOnly.ToArray());
        Assert.True(ws.ApplyLayerMask());
        ws.History.Undo();
        ws.History.Undo();
        Assert.True(layer.IsText);
    }

    [Fact]
    public void Mask_StaysInPlace_WhenTheTextGrows()
    {
        using var ws = NewWorkspace();
        var layer = AddText(ws, "Mask");
        ws.Selection.Set(0, 0, 50, 200);
        ws.AddLayerMask();
        byte At(int docX, int docY) => layer.Mask![(docY - layer.OffsetY) * layer.Pixels.Width + docX - layer.OffsetX];
        int row = layer.OffsetY + 5;
        Assert.Equal((255, 0), (At(45, row), At(55, row)));
        ws.BeginTextEdit(layer);
        ws.ActiveTextEdit!.Insert(" and more");
        ws.CommitTextEdit();
        Assert.Equal((255, 0), (At(45, row), At(55, row)));
        Assert.Equal(0, At(layer.OffsetX + layer.Pixels.Width - 1, row)); // the hidden side stays hidden

        // Typed again from a single letter, narrower than what the mask shows.
        ws.BeginTextEdit(layer);
        ws.ActiveTextEdit!.SelectAll();
        ws.ActiveTextEdit.Insert("i");
        ws.ActiveTextEdit.SelectAll();
        ws.ActiveTextEdit.Insert("Mask again");
        ws.CommitTextEdit();
        Assert.Equal((255, 0), (At(45, row), At(55, row)));
    }

    [Fact]
    public void TextLayerAt_FindsTheTopmostVisibleText()
    {
        using var ws = NewWorkspace();
        var low = AddText(ws, "Underneath");
        var high = AddText(ws, "On top", 30, 32);
        Assert.Same(high, ws.TextLayerAt(45, 45));
        high.IsVisible = false;
        Assert.Same(low, ws.TextLayerAt(45, 45));
        Assert.Null(ws.TextLayerAt(290, 190));
    }

    // --- Saving ---

    [Fact]
    public void Project_KeepsTextEditable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"minipaint_text_{Guid.NewGuid():N}.minipaint");
        try
        {
            using var ws = NewWorkspace();
            var style = Style with
            {
                Weight = 700, Italic = true, Align = TextAlign.Right, LineSpacing = 1.4f, LetterSpacing = 1.5f,
                Color = new TextColor(1, 2, 3, 200), AntiAlias = false
            };
            ws.BeginNewText(style, 20, 30, 150);
            ws.ActiveTextEdit!.Insert("Expérience\n« été » 👍");
            var layer = ws.ActiveTextEdit.Layer;
            ws.CommitTextEdit();
            ws.BeginTransform();
            ws.ActiveTransform!.RotationDegrees = 15;
            ws.CommitTransform();
            ws.SaveProject(path);

            using var loaded = ProjectSerializer.Load(path);
            var read = loaded.Layers[1];
            Assert.Equal(layer.Text!.Content, read.Text!.Content);
            Assert.Equal(layer.Text.Matrix.B, read.Text.Matrix.B, 1e-9);
            Assert.Equal(AnchorOf(layer).X, AnchorOf(read).X, 1e-9);
            Assert.Equal(layer.Pixels.Width, read.Pixels.Width);
            Assert.False(loaded.Layers[0].IsText);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Project_NeedsTheNewFormat_OnlyWithText()
    {
        using var ws = NewWorkspace();
        Assert.Equal(1, SavedVersion(ws.Document));
        AddText(ws, "v4");
        Assert.Equal(4, SavedVersion(ws.Document));
        ws.RasterizeLayer();
        Assert.Equal(1, SavedVersion(ws.Document));
    }

    private static int SavedVersion(PaintDocument document)
    {
        var path = Path.Combine(Path.GetTempPath(), $"minipaint_text_{Guid.NewGuid():N}.minipaint");
        try
        {
            ProjectSerializer.Save(document, path);
            using var zip = ZipFile.OpenRead(path);
            using var stream = zip.GetEntry("manifest.json")!.Open();
            return System.Text.Json.JsonDocument.Parse(stream).RootElement.GetProperty("version").GetInt32();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
