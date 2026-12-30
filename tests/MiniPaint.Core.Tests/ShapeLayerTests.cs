using System.IO.Compression;
using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Project;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Tests;

public class ShapeLayerTests
{
    private static readonly TextColor Red = new(200, 0, 0), Blue = new(0, 0, 200);
    private static readonly ShapeStyle Filled = new() { Fill = Red };
    private static readonly ShapeStyle Thin = new() { Stroke = Blue, StrokeWidth = 1 };

    private static DocumentWorkspace NewWorkspace() => new(PaintDocument.CreateBlank("Test", 300, 200));

    /// <summary>What the Shape tool does for a drag from one point to another.</summary>
    private static Layer Draw(
        DocumentWorkspace ws, ShapeKind kind, ShapeStyle style, double x1, double y1, double x2, double y2, bool shift = false)
    {
        var start = PlacedShape.StartAt(kind, style, x1, y1);
        ws.BeginNewShape(start);
        ws.UpdateShape(start.DragHandle(PlacedShape.NewShapeHandle(kind), (x1 + x2) / 2, (y1 + y2) / 2, shift));
        ws.UpdateShape(start.DragHandle(PlacedShape.NewShapeHandle(kind), x2, y2, shift));
        ws.EndShapeEdit();
        return ws.Document.ActiveLayer!;
    }

    private static (int X, int Y, int Width, int Height) InkOf(Layer layer)
    {
        Assert.True(PixelOps.TryGetOpaqueBounds(layer.Pixels, out int x, out int y, out int w, out int h));
        return (layer.OffsetX + x, layer.OffsetY + y, w, h);
    }

    private static TextColor At(DocumentWorkspace ws, int x, int y)
    {
        var image = ws.GetComposite();
        var px = image.PixelsReadOnly[image.Offset(x, y)..];
        return new TextColor(px[0], px[1], px[2], px[3]);
    }

    private static void AssertClose((double X, double Y) expected, (double X, double Y) actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
    }

    // --- Drawing ---

    [Theory]
    [InlineData(20, 30, 120, 80)]
    [InlineData(120, 80, 20, 30)] // from any corner
    [InlineData(20.4, 79.6, 119.7, 30.2)]
    public void Rectangle_CoversWholePixels(double x1, double y1, double x2, double y2)
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, x1, y1, x2, y2);
        Assert.Equal((20, 30, 100, 50), InkOf(layer));
        foreach (var (x, y) in new[] { (20, 30), (119, 79), (70, 50) })
            Assert.Equal(Red, At(ws, x, y)); // no soft edge
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void StraightLines_AreSharp(int thickness)
    {
        using var ws = NewWorkspace();
        var style = Thin with { StrokeWidth = thickness };
        var across = Draw(ws, ShapeKind.Line, style, 20, 50, 200, 50);
        Assert.Equal((180, thickness), (InkOf(across).Width, InkOf(across).Height));
        Assert.Equal(Blue, At(ws, 100, InkOf(across).Y));
        var down = Draw(ws, ShapeKind.Line, style, 30, 180, 30, 100);
        Assert.Equal((thickness, 80), (InkOf(down).Width, InkOf(down).Height));
        Assert.Equal(Blue, At(ws, InkOf(down).X, 150));
    }

    [Fact]
    public void StraightLines_ReachEveryRowAndColumn()
    {
        using var ws = NewWorkspace();
        foreach (int at in new[] { 50, 51, 52 })
        {
            Assert.Equal((20, at, 100, 1), InkOf(Draw(ws, ShapeKind.Line, Thin, 20, at, 120, at)));
            Assert.Equal((at, 20, 1, 100), InkOf(Draw(ws, ShapeKind.Line, Thin, at, 20, at, 120)));
        }
    }

    /// <summary>The Move tool moves the pixels; drawing the shape again there must give the same ones.</summary>
    [Theory]
    [InlineData(ShapeKind.Line, 20, 50, 100, 0, 1)]
    [InlineData(ShapeKind.Line, 20, 50, 100, 0, 4)]
    [InlineData(ShapeKind.Line, 20, 50, 0, 80, 3)]
    [InlineData(ShapeKind.Rectangle, 10.5, 20.5, 3, 7, 1)]
    public void MovedByAPixel_IsDrawnTheSame(ShapeKind kind, double x, double y, double width, double height, int thickness)
    {
        var style = Filled with { StrokeWidth = thickness };
        using var layer = new Layer("Shape", 1, 1);
        layer.SetShape(new PlacedShape(new ShapeContent(kind, width, height, style), x, y, TextMatrix.Identity));
        for (int i = 0; i < 2; i++)
        {
            layer.OffsetX++;
            layer.OffsetY++;
            var moved = (InkOf(layer), layer.Pixels.Width, layer.Pixels.Height);
            layer.SetShape(PlacedShape.Of(layer)!);
            Assert.Equal(moved, (InkOf(layer), layer.Pixels.Width, layer.Pixels.Height));
        }
    }

    [Fact]
    public void Shift_MakesSquares_AndStraightLines()
    {
        using var ws = NewWorkspace();
        Assert.Equal((20, 30, 90, 90), InkOf(Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 110, 60, shift: true)));
        Assert.Equal((10, 60, 90, 90), InkOf(Draw(ws, ShapeKind.Rectangle, Filled, 100, 150, 60, 60, shift: true)));
        var disc = Draw(ws, ShapeKind.Ellipse, Filled, 20, 30, 110, 60, shift: true);
        Assert.Equal(("Ellipse 1", (20, 30, 90, 90)), (disc.Name, InkOf(disc)));

        var flat = Draw(ws, ShapeKind.Line, Thin, 20, 30, 120, 41, shift: true).Shape!.Content;
        Assert.Equal((100, 0), (flat.Width, flat.Height));
        var diagonal = Draw(ws, ShapeKind.Line, Thin, 20, 30, 80, 100, shift: true).Shape!.Content;
        Assert.Equal((65, 65), (diagonal.Width, diagonal.Height));
    }

    [Fact]
    public void Outline_StaysInsideTheEdges()
    {
        using var ws = NewWorkspace();
        var style = Filled with { HasStroke = true, Stroke = Blue, StrokeWidth = 4 };
        var layer = Draw(ws, ShapeKind.Rectangle, style, 20, 30, 120, 80);
        Assert.Equal((20, 30, 100, 50), InkOf(layer));
        Assert.Equal(Blue, At(ws, 20, 50));
        Assert.Equal(Blue, At(ws, 23, 50));
        Assert.Equal(Red, At(ws, 24, 50));

        ws.SetShapeStyle(layer, style with { HasFill = false });
        Assert.Equal(0, At(ws, 70, 50).A);
        ws.SetShapeStyle(layer, style with { StrokeWidth = 500 }); // thicker than the rectangle
        Assert.Equal((20, 30, 100, 50), InkOf(layer));
        Assert.Equal(Blue, At(ws, 70, 50));
    }

    [Fact]
    public void Corners_AreRounded_UpToHalfTheSide()
    {
        using var ws = NewWorkspace();
        Draw(ws, ShapeKind.Rectangle, Filled with { CornerRadius = 500 }, 20, 30, 120, 80);
        Assert.Equal(0, At(ws, 21, 31).A);
        Assert.Equal(Red, At(ws, 70, 30));
        Assert.Equal(Red, At(ws, 22, 55));
    }

    // --- Undo ---

    [Fact]
    public void NewShape_IsOneUndoStep()
    {
        using var ws = NewWorkspace();
        var background = ws.Document.ActiveLayer!;
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 120, 80);
        Assert.Equal("Rectangle 1", layer.Name);
        Assert.Equal("Rectangle 2", Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 120, 80).Name);
        Assert.Equal("Line 1", Draw(ws, ShapeKind.Line, Thin, 20, 30, 120, 80).Name);
        for (int i = 0; i < 3; i++) ws.History.Undo();
        Assert.Same(background, Assert.Single(ws.Document.Layers));
        Assert.False(ws.History.CanUndo);
        ws.History.Redo();
        Assert.Equal((20, 30, 100, 50), InkOf(ws.Document.ActiveLayer!));
    }

    [Fact]
    public void NothingDrawn_OrCancelled_LeavesNoTrace()
    {
        using var ws = NewWorkspace();
        ws.Document.IsDirty = false;
        Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 20, 80);
        Draw(ws, ShapeKind.Line, Thin, 20, 30, 20, 30);
        ws.BeginNewShape(PlacedShape.StartAt(ShapeKind.Rectangle, Filled, 5, 5));
        ws.CancelShapeEdit();
        Assert.Single(ws.Document.Layers);
        Assert.False(ws.History.CanUndo);
        Assert.False(ws.Document.IsDirty);
    }

    [Fact]
    public void DraggingAShape_IsOneStep_AndNoneWhenItComesBack()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 120, 80);
        var before = PlacedShape.Of(layer)!;
        ws.Document.IsDirty = false;

        Assert.True(ws.BeginShapeEdit(layer));
        ws.UpdateShape(before.MovedBy(40, 0));
        ws.UpdateShape(before);
        ws.EndShapeEdit();
        Assert.False(ws.Document.IsDirty);
        Assert.Equal("Add Rectangle", ws.History.Latest!.Name);

        ws.BeginShapeEdit(layer);
        ws.UpdateShape(before.DragHandle(2, 150, 100, constrain: false));
        ws.UpdateShape(before.DragHandle(2, 160, 110, constrain: false));
        ws.EndShapeEdit();
        Assert.Equal((20, 30, 140, 80), InkOf(layer));
        ws.History.Undo();
        Assert.Equal((20, 30, 100, 50), InkOf(layer));
        Assert.Equal(before, PlacedShape.Of(layer));
        ws.History.Redo();
        Assert.Equal((20, 30, 140, 80), InkOf(layer));
    }

    [Fact]
    public void Undo_WhileDragging_EndsTheDrag()
    {
        using var ws = NewWorkspace();
        var start = PlacedShape.StartAt(ShapeKind.Rectangle, Filled, 20, 30);
        ws.BeginNewShape(start);
        ws.UpdateShape(start.DragHandle(2, 60, 60, false));
        ws.History.Undo();
        Assert.False(ws.IsEditingShape);
        Assert.Single(ws.Document.Layers);
        ws.UpdateShape(start.DragHandle(2, 90, 90, false)); // the pointer still moves
        ws.EndShapeEdit();
        Assert.Single(ws.Document.Layers);
        ws.History.Redo();
        Assert.Equal((20, 30, 40, 30), InkOf(ws.Document.ActiveLayer!));
    }

    [Fact]
    public void Style_QuickChangesAreOneStep_AndKeepTheMask()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 120, 80);
        ws.Selection.Set(20, 30, 50, 50);
        ws.AddLayerMask(); // shows the left half
        ws.SetShapeStyle(layer, Filled with { Fill = Blue });
        ws.SetShapeStyle(layer, Filled with { Fill = Blue, CornerRadius = 3 });
        Assert.Equal(Blue, At(ws, 40, 50));
        Assert.Equal(0, At(ws, 100, 50).A);
        ws.History.Undo();
        Assert.Equal(Red, At(ws, 40, 50));
        Assert.Equal(0, At(ws, 100, 50).A);
        ws.History.Redo();
        Assert.Equal(Blue, At(ws, 40, 50));
        Assert.Equal(0, At(ws, 100, 50).A);
    }

    [Fact]
    public void Dragging_KeepsTheMaskWhole()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 20, 30, 120, 80);
        ws.Selection.Set(0, 0, 70, 200);
        ws.AddLayerMask(); // shows the left half
        var shape = PlacedShape.Of(layer)!;
        Assert.True(ws.BeginShapeEdit(layer));
        ws.UpdateShape(shape.DragHandle(2, 40, 50, constrain: false)); // only the part that shows
        ws.UpdateShape(shape.DragHandle(2, 130, 90, constrain: false));
        ws.EndShapeEdit();
        Assert.Equal(Red, At(ws, 60, 85));
        Assert.Equal(0, At(ws, 100, 50).A);

        // The same with one step made of several style changes.
        var line = Draw(ws, ShapeKind.Line, Thin with { StrokeWidth = 21 }, 150, 100, 250, 100);
        ws.Selection.Set(140, 80, 120, 15);
        ws.AddLayerMask(); // shows the top part
        Assert.Equal((Blue, 0), (At(ws, 200, 92), At(ws, 200, 106).A));
        ws.SetShapeStyle(line, Thin with { StrokeWidth = 22 });
        ws.SetShapeStyle(line, Thin with { StrokeWidth = 1 });
        ws.SetShapeStyle(line, Thin with { StrokeWidth = 21 });
        Assert.Equal((Blue, 0), (At(ws, 200, 92), At(ws, 200, 106).A));
    }

    // --- Handles and clicks ---

    [Fact]
    public void Handles_MoveTheirSide_AndTheOppositeOneStays()
    {
        var box = new PlacedShape(new ShapeContent(ShapeKind.Rectangle, 100, 50, Filled), 20, 30, TextMatrix.Identity);
        Assert.Equal((20, 30, 80, 50), Box(box.DragHandle(5, 100, 999, false))); // right side
        Assert.Equal((10, 30, 110, 50), Box(box.DragHandle(7, 10, 0, false))); // left side
        Assert.Equal((20, 40, 100, 40), Box(box.DragHandle(4, 0, 40, false))); // top
        Assert.Equal((10, 10, 110, 70), Box(box.DragHandle(0, 10, 10, false))); // top-left corner
        Assert.Equal((120, 80, 30, 20), Box(box.DragHandle(0, 150, 100, false))); // past the opposite corner
        Assert.Equal((20, 30, 200, 100), Box(box.DragHandle(2, 220, 60, true))); // same proportions

        var line = new PlacedShape(new ShapeContent(ShapeKind.Line, 100, 50, Thin), 20, 30, TextMatrix.Identity);
        AssertClose((120, 80), line.DragHandle(0, 5, 5, false).Outline[1]);
        AssertClose((5, 5), line.DragHandle(0, 5, 5, false).Outline[0]);
        AssertClose((20, 30), line.DragHandle(1, 60, 70, false).Outline[0]);

        static (double, double, double, double) Box(PlacedShape s) => (s.X, s.Y, s.Content.Width, s.Content.Height);
    }

    [Fact]
    public void Handles_OfARotatedRectangle_KeepTheOppositeCorner()
    {
        var turned = new PlacedShape(new ShapeContent(ShapeKind.Rectangle, 100, 50, Filled), 150, 20, TextMatrix.Identity)
            .Transformed(Rotation(30));
        for (int handle = 0; handle < 4; handle++)
        {
            var fixedCorner = turned.Outline[(handle + 2) % 4];
            var dragged = turned.DragHandle(handle, 170, 80, false);
            AssertClose((170, 80), dragged.Outline[handle]);
            AssertClose(fixedCorner, dragged.Outline[(handle + 2) % 4]);
        }
    }

    [Fact]
    public void Click_FindsTheTopmostPaintedShape()
    {
        using var ws = NewWorkspace();
        var column = Draw(ws, ShapeKind.Rectangle, Filled, 0, 0, 100, 200);
        var frame = Draw(ws, ShapeKind.Rectangle, new ShapeStyle { HasFill = false, HasStroke = true, StrokeWidth = 2 }, 10, 10, 290, 190);
        var line = Draw(ws, ShapeKind.Line, Thin, 20, 100, 280, 100);
        Assert.Same(line, ws.ShapeLayerAt(50, 102, 3));
        Assert.Same(column, ws.ShapeLayerAt(50, 50, 3)); // inside the frame, which has no fill
        Assert.Same(frame, ws.ShapeLayerAt(289, 50, 3));
        Assert.Null(ws.ShapeLayerAt(200, 50, 3));
        column.IsVisible = false;
        Assert.Null(ws.ShapeLayerAt(50, 50, 3));
    }

    // --- Transform and resize ---

    private static TextMatrix Rotation(double degrees)
    {
        double a = degrees * Math.PI / 180;
        return new TextMatrix(Math.Cos(a), Math.Sin(a), -Math.Sin(a), Math.Cos(a));
    }

    [Fact]
    public void Transform_FoldsIntoTheShape()
    {
        var style = Filled with { HasStroke = true, StrokeWidth = 2, CornerRadius = 5 };
        var box = new PlacedShape(new ShapeContent(ShapeKind.Rectangle, 100, 50, style), 20, 30, TextMatrix.Identity);

        var doubled = box.Transformed(TextMatrix.Scale(2, 2));
        Assert.Equal((200, 100, 4f, 10f), (doubled.Content.Width, doubled.Content.Height, doubled.Content.Style.StrokeWidth, doubled.Content.Style.CornerRadius));
        Assert.True(doubled.Matrix.IsIdentity);

        var wider = box.Transformed(TextMatrix.Scale(3, 1));
        Assert.Equal((300, 50, 2f, 5f), (wider.Content.Width, wider.Content.Height, wider.Content.Style.StrokeWidth, wider.Content.Style.CornerRadius));

        var mirrored = box.Transformed(TextMatrix.Scale(-1, 1));
        Assert.Equal((-80, 30, 100), (mirrored.X, mirrored.Y, mirrored.Content.Width));
        Assert.True(mirrored.Matrix.IsIdentity);

        var there = box.Transformed(Rotation(30));
        Assert.Equal(100, there.Content.Width, 6);
        var back = there.Transformed(Rotation(-30));
        Assert.True(back.Matrix.IsIdentity || Math.Abs(back.Matrix.B) < 1e-9);
        AssertClose((120, 80), back.Outline[2]);

        // Turned, then stretched: slanted, but the corners are where they must be.
        var slanted = there.Transformed(TextMatrix.Scale(2, 1));
        var (x, y) = (there.Outline[2].X - 20, there.Outline[2].Y - 30);
        AssertClose((20 + 2 * x, 30 + y), slanted.Outline[2]);

        var line = new PlacedShape(new ShapeContent(ShapeKind.Line, 100, 0, Thin), 20, 30, TextMatrix.Identity).Transformed(Rotation(90));
        AssertClose((20, 130), line.Outline[1]);
        Assert.True(line.Matrix.IsIdentity);
        Assert.Equal(0, line.Content.Width); // exactly straight, so it is sharp
    }

    [Theory]
    [InlineData(90, -30, 30)]
    [InlineData(-90, 20, -70)]
    [InlineData(270, 20, -70)]
    public void QuarterTurn_IsAStraightRectangle(double degrees, double x, double y)
    {
        var box = new PlacedShape(new ShapeContent(ShapeKind.Rectangle, 100, 50, Filled), 20, 30, TextMatrix.Identity);
        var turned = box.Transformed(Rotation(degrees));
        Assert.True(turned.Matrix.IsIdentity);
        Assert.Equal((50, 100), (turned.Content.Width, turned.Content.Height));
        AssertClose((x, y), (turned.X, turned.Y));
    }

    [Fact]
    public void Shortened_KeepsTheThickness()
    {
        var line = new PlacedShape(new ShapeContent(ShapeKind.Line, 100, 0, Thin), 20, 30, TextMatrix.Identity);
        Assert.Equal((50, 1f), (line.Transformed(TextMatrix.Scale(0.5, 1)).Content.Width, line.Transformed(TextMatrix.Scale(0.5, 1)).Content.Style.StrokeWidth));
        var box = new PlacedShape(new ShapeContent(ShapeKind.Rectangle, 100, 50, Filled with { CornerRadius = 5 }), 20, 30, TextMatrix.Identity);
        Assert.Equal(5f, box.Transformed(TextMatrix.Scale(1, 0.5)).Content.Style.CornerRadius);
        Assert.Equal(2.5f, box.Transformed(TextMatrix.Scale(0.5, 0.5)).Content.Style.CornerRadius);
    }

    [Fact]
    public void FreeTransform_RedrawsTheShape_AndUndoes()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 100, 50, 200, 100);
        var before = PlacedShape.Of(layer);
        Assert.True(ws.BeginTransform());
        ws.ActiveTransform!.ScaleX = 0.5;
        ws.ActiveTransform.ScaleY = 0.5;
        ws.CommitTransform();
        Assert.Equal(50, layer.Shape!.Content.Width, 6);
        var (_, _, w, h) = InkOf(layer);
        Assert.InRange(w, 50, 51);
        Assert.InRange(h, 25, 26);
        ws.History.Undo();
        Assert.Equal(before, PlacedShape.Of(layer));
        Assert.Equal((100, 50, 100, 50), InkOf(layer));
    }

    [Fact]
    public void ImageSize_ScalesTheShape()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 100, 50, 200, 100);
        DocumentResize.ResizeImage(ws.Document, 900, 600);
        Assert.Equal((300, 150, 300, 150), InkOf(layer));
        Assert.Equal((300, 150), (layer.Shape!.Content.Width, layer.Shape.Content.Height));
    }

    [Fact]
    public void Rasterize_AndPixelTools()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 100, 50, 200, 100);
        ws.Selection.Set(100, 50, 20, 20);
        ws.Cut(new Clipboard.ImageClipboard());
        Assert.Equal(Red, At(ws, 105, 55)); // a shape keeps its pixels
        Assert.True(ws.RasterizeLayer());
        Assert.False(layer.IsDrawn);
        Assert.Equal(Red, At(ws, 105, 55));
        Assert.False(ws.RasterizeLayer());
        ws.History.Undo();
        Assert.Equal(Filled, layer.Shape!.Content.Style);
        Assert.Equal((100, 50, 100, 50), InkOf(layer));
    }

    [Fact]
    public void Duplicate_IsAShapeOfItsOwn()
    {
        using var ws = NewWorkspace();
        var layer = Draw(ws, ShapeKind.Rectangle, Filled, 100, 50, 200, 100);
        using var copy = layer.Clone();
        copy.SetShape(PlacedShape.Of(copy)!.MovedBy(10, 0));
        Assert.Equal((100, 50, 100, 50), InkOf(layer));
        Assert.Equal((110, 50, 100, 50), InkOf(copy));
    }

    // --- Files ---

    [Fact]
    public void Project_KeepsShapes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"minipaint_shape_{Guid.NewGuid():N}.minipaint");
        try
        {
            using var ws = NewWorkspace();
            var style = new ShapeStyle
            {
                HasFill = false, Fill = Red, HasStroke = true, Stroke = Blue with { A = 90 }, StrokeWidth = 2.5f, CornerRadius = 7, AntiAlias = false
            };
            var box = Draw(ws, ShapeKind.Rectangle, style, 100, 50, 200, 100);
            box.SetShape(PlacedShape.Of(box)!.Transformed(Rotation(20)));
            var line = Draw(ws, ShapeKind.Line, Thin, 200, 150, 20, 30);
            ws.SaveProject(path);
            Assert.Equal(5, VersionOf(path));

            using var loaded = ProjectSerializer.Load(path);
            Assert.Equal(PlacedShape.Of(box), PlacedShape.Of(loaded.Layers[1]));
            Assert.Equal(PlacedShape.Of(line), PlacedShape.Of(loaded.Layers[2]));
            Assert.Equal(box.Pixels.PixelsReadOnly.ToArray(), loaded.Layers[1].Pixels.PixelsReadOnly.ToArray());
            Assert.False(loaded.Layers[0].IsDrawn);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static int VersionOf(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var json = System.Text.Json.JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
        return json.RootElement.GetProperty("version").GetInt32();
    }
}
