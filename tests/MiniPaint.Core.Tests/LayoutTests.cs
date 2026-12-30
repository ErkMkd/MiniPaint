using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Project;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Tests;

/// <summary>Guides, rulers, snapping and alignment.</summary>
public class LayoutTests
{
    private static readonly ShapeStyle Filled = new() { Fill = new TextColor(200, 0, 0) };

    private static DocumentWorkspace NewWorkspace(int width = 300, int height = 200) =>
        new(PaintDocument.CreateBlank("Test", width, height));

    private static Layer AddBox(DocumentWorkspace ws, double x, double y, double width, double height)
    {
        ws.BeginNewShape(new PlacedShape(new ShapeContent(ShapeKind.Rectangle, width, height, Filled), x, y, TextMatrix.Identity));
        ws.EndShapeEdit();
        return ws.Document.ActiveLayer!;
    }

    private static Layer AddText(DocumentWorkspace ws, string text, double x, double y)
    {
        ws.BeginNewText(new TextStyle(), x, y, 0);
        ws.ActiveTextEdit!.Insert(text);
        ws.CommitTextEdit();
        return ws.Document.ActiveLayer!;
    }

    private static Guide V(int x) => new(true, x);
    private static Guide H(int y) => new(false, y);

    // --- Guides ---

    [Fact]
    public void Guides_AreUndoable_AndDoNotTouchTheImage()
    {
        using var ws = NewWorkspace();
        ws.GetComposite();
        int image = ws.CompositeVersion;
        ws.MarkSaved();
        ws.SetGuides([V(20), H(30)], "Add Guide");
        Assert.True(ws.Document.IsDirty);
        ws.GetComposite();
        Assert.Equal(image, ws.CompositeVersion);

        ws.SetGuides([H(30), V(20)], "Move Guide"); // the same ones: no step
        Assert.Equal("Add Guide", ws.History.UndoName);
        ws.SetGuides([V(25), H(30), V(25)], "Move Guide");
        Assert.Equal([V(25), H(30)], ws.Document.Guides);
        ws.History.Undo();
        Assert.Equal([V(20), H(30)], ws.Document.Guides);
        ws.History.Undo();
        Assert.Empty(ws.Document.Guides);
        ws.History.Redo();
        Assert.Equal([V(20), H(30)], ws.Document.Guides);
    }

    [Fact]
    public void Guides_FollowTheResizes()
    {
        using var ws = NewWorkspace();
        ws.SetGuides([V(20), V(290), H(100)], "Add Guide");
        ws.History.Execute(MiniPaint.Core.History.DocumentResizeCommand.ImageSize(ws.Document, 600, 100));
        Assert.Equal([V(40), V(580), H(50)], ws.Document.Guides);
        ws.History.Undo();
        Assert.Equal([V(20), V(290), H(100)], ws.Document.Guides);

        ws.History.Execute(MiniPaint.Core.History.DocumentResizeCommand.CanvasSize(ws.Document, 200, 300, CanvasAnchor.Center));
        Assert.Equal([H(150)], ws.Document.Guides); // the others are outside the page now
        ws.History.Undo();
        Assert.Equal([V(20), V(290), H(100)], ws.Document.Guides);
    }

    [Fact]
    public void Project_KeepsGuides()
    {
        string path = Path.Combine(Path.GetTempPath(), $"guides-{Guid.NewGuid():N}.minipaint");
        try
        {
            using var ws = NewWorkspace();
            ws.SetGuides([V(20), H(30), V(120)], "Add Guide");
            ws.SaveProject(path);
            using var loaded = ProjectSerializer.Load(path);
            Assert.Equal(ws.Document.Guides.ToHashSet(), loaded.Guides.ToHashSet());
            Assert.False(loaded.IsDirty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GuideLayout_PlacesMarginsAndColumns()
    {
        Assert.Equal(
            new HashSet<Guide> { V(20), V(280), H(10), H(190), V(140), V(160) },
            GuideLayout.Create(300, 200, 20, 10, 2, 20)!.ToHashSet());
        Assert.Equal([V(100), V(200)], GuideLayout.Create(300, 200, 0, 0, 3, 0)!);
        Assert.Empty(GuideLayout.Create(300, 200, 0, 0, 1, 50)!);
        Assert.Null(GuideLayout.Create(300, 200, 150, 0, 1, 0)); // no room left
        Assert.Null(GuideLayout.Create(300, 200, 0, 100, 1, 0));
        Assert.Null(GuideLayout.Create(300, 200, 0, 0, 4, 100));
    }

    // --- Snapping ---

    [Fact]
    public void Move_SnapsEdgesAndCenters()
    {
        using var ws = NewWorkspace();
        ws.SetGuides([V(37)], "Add Guide");
        var other = AddBox(ws, 200, 20, 60, 30);
        var moving = AddBox(ws, 60, 100, 40, 20);
        var snapper = Snapper.Create(ws.Document, moving);
        var box = DocBox.Of(moving)!.Value;
        Assert.Equal(new DocBox(60, 100, 100, 120), box);

        Assert.Equal((-23, -2), snapper.Move(box, -20, -2, 5)); // left edge on the guide
        Assert.Equal((-43, -2), snapper.Move(box, -41, -2, 5)); // center on the guide
        Assert.Equal((-60, -10), snapper.Move(box, -58, -7, 5)); // page edge, and middle of the page
        Assert.Equal((70, 0), snapper.Move(box, 68, 0, 5)); // page middle, center on center
        Assert.Equal((140, -80), snapper.Move(box, 138, -78, 5)); // corner of the other box
        Assert.Equal((160, -70), snapper.Move(box, 161, -72, 5)); // right on right, bottom on bottom
        Assert.Equal((120, -30), snapper.Move(box, 120, -30, 5)); // nothing near
        Assert.Equal((-20, 80), snapper.Move(box, -20, 77, 5, SnapAxes.Y)); // free across
        Assert.NotNull(other);
    }

    [Fact]
    public void Move_DoesNotMixEdgesAndCenters()
    {
        using var ws = NewWorkspace(1000, 1000);
        AddBox(ws, 300, 300, 100, 100); // center 350
        var moving = AddBox(ws, 600, 600, 40, 40);
        var box = DocBox.Of(moving)!.Value;
        Assert.Equal((-252, 77), Snapper.Create(ws.Document, moving).Move(box, -252, 77, 5)); // left edge at 348
    }

    [Fact]
    public void Lines_ShowWhatIsLinedUp()
    {
        using var ws = NewWorkspace();
        AddBox(ws, 200, 20, 60, 30);
        var moving = AddBox(ws, 60, 100, 40, 20);
        var snapper = Snapper.Create(ws.Document, moving);
        var lines = snapper.LinesOf(DocBox.Of(moving)!.Value.MovedBy(140, 20)); // left on left
        Assert.Equal([new SnapLine(true, 200, 20, 140)], lines);
        Assert.Empty(snapper.LinesOf(DocBox.Of(moving)!.Value));
    }

    [Fact]
    public void Point_SnapsToGuidesAndEdges_NotToHiddenLayers()
    {
        using var ws = NewWorkspace();
        ws.SetGuides([V(37), H(81)], "Add Guide");
        var box = AddBox(ws, 200, 20, 60, 30);
        Assert.Equal((37, 81), Snapper.Create(ws.Document, null).Point(35.2, 83.9, 5));
        Assert.Equal((200, 50), Snapper.Create(ws.Document, null).Point(198, 52, 5));
        Assert.Equal((228.0, 33.0), Snapper.Create(ws.Document, null).Point(228, 33, 5)); // not to the center
        Assert.Equal((198, 52), Snapper.Create(ws.Document, null, layers: false).Point(198, 52, 5));
        Assert.Equal((35.2, 300), Snapper.Create(ws.Document, null, guides: false).Point(35.2, 300, 5));
        box.IsVisible = false;
        Assert.Equal((198, 52), Snapper.Create(ws.Document, null).Point(198, 52, 5));
        Assert.Equal(230, Snapper.Create(ws.Document, null).Guide(true, 230, 5) ?? 230);
        box.IsVisible = true;
        Assert.Equal(230, Snapper.Create(ws.Document, null).Guide(true, 227, 5)); // a guide goes to centers too
        Assert.Null(Snapper.Create(ws.Document, null).Guide(true, 100, 5));
    }

    // --- What a layer covers ---

    [Fact]
    public void Box_IsWhatIsSeen()
    {
        using var ws = NewWorkspace();
        Assert.Null(DocBox.Of(ws.Document.ActiveLayer!)); // transparent background

        var text = AddText(ws, "Title", 40, 30);
        var box = DocBox.Of(text)!.Value;
        Assert.Equal(40, box.Left);
        Assert.InRange(box.Top, 30, 31); // lines are placed on whole pixels by their baseline
        Assert.InRange(box.Right, 45, 150);

        var shape = AddBox(ws, 60, 100, 40, 20);
        ws.Selection.Set(70, 0, 100, 200);
        ws.AddLayerMask();
        Assert.Equal(new DocBox(70, 100, 100, 120), DocBox.Of(shape));

        var line = new Layer("Line", 1, 1);
        line.SetShape(new PlacedShape(new ShapeContent(ShapeKind.Line, 80, 0, new ShapeStyle { StrokeWidth = 4 }), 10, 50, TextMatrix.Identity));
        Assert.Equal(new DocBox(10, 48, 90, 52), DocBox.Of(line));
        line.Dispose();
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(6, 4, 1, 1)]
    [InlineData(2, 1, 3, 2)]
    [InlineData(0, 0, 7, 5)]
    public void OpaqueBounds_FindTheContent(int x, int y, int width, int height)
    {
        using var pixels = new PixelBuffer(7, 5);
        Assert.False(PixelOps.TryGetOpaqueBounds(pixels, out _, out _, out _, out _));
        // Only two opposite corners: the other sides must be found from them.
        pixels.Pixels[pixels.Offset(x, y + height - 1) + 3] = 1;
        pixels.Pixels[pixels.Offset(x + width - 1, y) + 3] = 1;
        Assert.True(PixelOps.TryGetOpaqueBounds(pixels, out int left, out int top, out int w, out int h));
        Assert.Equal((x, y, width, height), (left, top, w, h));
    }

    // --- Align and arrow keys ---

    [Theory]
    [InlineData(AlignEdge.Left, 0, 100)]
    [InlineData(AlignEdge.CenterX, 130, 100)]
    [InlineData(AlignEdge.Right, 260, 100)]
    [InlineData(AlignEdge.Top, 60, 0)]
    [InlineData(AlignEdge.CenterY, 60, 90)]
    [InlineData(AlignEdge.Bottom, 60, 180)]
    public void Align_ToThePage(AlignEdge edge, int left, int top)
    {
        using var ws = NewWorkspace();
        var layer = AddBox(ws, 60, 100, 40, 20);
        Assert.True(ws.Align(edge));
        var box = DocBox.Of(layer)!.Value;
        Assert.Equal((left, top), (box.Left, box.Top));
        Assert.Equal((left, top), (PlacedShape.Of(layer)!.X, PlacedShape.Of(layer)!.Y));
        ws.History.Undo();
        Assert.Equal(new DocBox(60, 100, 100, 120), DocBox.Of(layer));
    }

    [Fact]
    public void Align_ToTheSelection_AndGroupsTogether()
    {
        using var ws = NewWorkspace();
        var a = AddBox(ws, 60, 100, 40, 20);
        var group = ws.GroupNode(a, "Group")!;
        ws.SelectLayer(a);
        var b = AddBox(ws, 120, 130, 20, 20);
        Assert.Same(group, b.Parent);
        ws.Document.ActiveLayerId = group.Id;
        ws.Selection.Set(10, 10, 200, 100);
        Assert.True(ws.Align(AlignEdge.Right));
        Assert.Equal((130, 190), (DocBox.Of(a)!.Value.Left, DocBox.Of(b)!.Value.Left));
        Assert.True(ws.Align(AlignEdge.Right)); // already there: no step
        ws.History.Undo();
        Assert.Equal((60, 120), (DocBox.Of(a)!.Value.Left, DocBox.Of(b)!.Value.Left));

        ws.Selection.Clear();
        ws.Document.ActiveLayerId = ws.Document.Layers[0].Id;
        Assert.False(ws.Align(AlignEdge.Left)); // nothing to see on it
    }

    [Fact]
    public void Nudge_QuickMovesAreOneStep()
    {
        using var ws = NewWorkspace();
        var layer = AddBox(ws, 60, 100, 40, 20);
        for (int i = 0; i < 5; i++) Assert.True(ws.Nudge(1, 0));
        ws.Nudge(0, -10);
        Assert.Equal((65, 90), (layer.OffsetX + layer.Shape!.AnchorX, layer.OffsetY + layer.Shape.AnchorY));
        ws.History.Undo();
        Assert.Equal((60, 100), (layer.OffsetX + layer.Shape!.AnchorX, layer.OffsetY + layer.Shape.AnchorY));
        ws.Nudge(1, 0); // after an undo: a step of its own
        ws.History.Undo();
        Assert.Equal(60, layer.OffsetX + layer.Shape!.AnchorX);
    }

    // --- Rulers ---

    [Theory]
    [InlineData(300, 0.26, 20, 10)] // A4 to fit: a number every 2 cm
    [InlineData(300, 1, 5, 10)]
    [InlineData(300, 10, 0.5, 10)]
    [InlineData(72, 1, 50, 10)] // pixels
    [InlineData(72, 0.05, 1000, 10)]
    [InlineData(72, 64, 1, 1)] // never less than a pixel
    public void Ruler_HasReadableSteps(double dpi, double zoom, double step, int divisions)
    {
        var scale = RulerScale.For(dpi, zoom);
        Assert.Equal((step, divisions), (Math.Round(scale.Step, 6), scale.Divisions));
        var numbers = scale.Marks(0, 3 * step * scale.PixelsPerUnit + 1e-6).Where(m => m.Number is not null).ToList();
        Assert.Equal([0, step, 2 * step, 3 * step], numbers.Select(m => Math.Round(m.Number!.Value, 6)));
        Assert.Equal(step * scale.PixelsPerUnit, numbers[1].Position, 6);
    }

    [Fact]
    public void Ruler_RoundsGuidesToMillimeters()
    {
        Assert.Equal(236, RulerScale.For(300, 0.26).RoundForGuide(240)); // 20 mm
        Assert.Equal(242, RulerScale.For(300, 2).RoundForGuide(240)); // 20.5 mm, zoomed in
        Assert.Equal(17, RulerScale.For(72, 0.5).RoundForGuide(17.3));
    }
}
