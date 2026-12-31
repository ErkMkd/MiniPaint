using MiniPaint.Core.Document;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Tests;

/// <summary>Auto-Select of the Move tool.</summary>
public class LayerPickerTests
{
    private static DocumentWorkspace NewPage() =>
        new(PaintDocument.CreateBlank("Test", 300, 200, transparent: false));

    private static Layer AddShape(DocumentWorkspace ws, ShapeKind kind, double x, double y, double width, double height, ShapeStyle? style = null)
    {
        ws.BeginNewShape(new PlacedShape(new ShapeContent(kind, width, height, style ?? new ShapeStyle()), x, y, TextMatrix.Identity));
        ws.EndShapeEdit();
        return ws.Document.ActiveLayer!;
    }

    private static Layer AddText(DocumentWorkspace ws, string text, double x, double y, float size = 40)
    {
        ws.BeginNewText(new TextStyle { FontFamily = "Arial", Size = size }, x, y, 0);
        ws.ActiveTextEdit!.Insert(text);
        ws.CommitTextEdit();
        return ws.Document.ActiveLayer!;
    }

    private static LayerNode? At(DocumentWorkspace ws, double x, double y, double reach = 0, bool groups = false) =>
        LayerPicker.At(ws.Document, x, y, reach, groups);

    [Fact]
    public void TopmostSeenLayer_IsPicked()
    {
        using var ws = NewPage();
        var below = AddShape(ws, ShapeKind.Rectangle, 20, 20, 100, 100);
        var above = AddShape(ws, ShapeKind.Rectangle, 60, 60, 100, 100);
        Assert.Same(above, At(ws, 80, 80));
        Assert.Same(below, At(ws, 40, 40));
        above.IsVisible = false;
        Assert.Same(below, At(ws, 80, 80));
        above.IsVisible = true;
        above.Opacity = 0;
        Assert.Same(below, At(ws, 80, 80));
    }

    [Fact]
    public void Page_IsNotPicked_UnlessAlone()
    {
        using var ws = NewPage();
        Assert.False(LayerPicker.IsBackdrop(ws.Document, ws.Document.Layers[0]));
        Assert.Same(ws.Document.Layers[0], At(ws, 250, 150)); // one image: it can be moved
        AddShape(ws, ShapeKind.Rectangle, 20, 20, 50, 50);
        Assert.Null(At(ws, 250, 150));
        Assert.True(LayerPicker.IsBackdrop(ws.Document, ws.Document.Layers[0]));
        Assert.False(LayerPicker.IsBackdrop(ws.Document, ws.Document.Layers[1]));
        Assert.Null(At(ws, -10, 500));
    }

    [Fact]
    public void Text_IsPickedBetweenItsLetters()
    {
        using var ws = NewPage();
        var text = AddText(ws, "I     I", 50, 50);
        Assert.Same(text, At(ws, 90, 72));
        Assert.Null(At(ws, 250, 72));
        Assert.Null(At(ws, 90, 150));
    }

    [Fact]
    public void ThinThings_AreReachedFromNearby_LargeOnesAreNot()
    {
        using var ws = NewPage();
        var line = AddShape(ws, ShapeKind.Line, 20, 150, 200, 0, new ShapeStyle { StrokeWidth = 2 });
        var box = AddShape(ws, ShapeKind.Rectangle, 20, 20, 100, 100);
        Assert.Same(line, At(ws, 100, 157, reach: 10));
        Assert.Null(At(ws, 100, 157));
        Assert.Same(box, At(ws, 119, 60, reach: 10));
        Assert.Null(At(ws, 127, 60, reach: 10));
    }

    [Fact]
    public void Image_IsPickedWhereItHasPixels_AndItsMaskShowsThem()
    {
        using var ws = NewPage();
        var image = new Layer("Image", 100, 100) { OffsetX = 50, OffsetY = 50 };
        for (int y = 0; y < 100; y++)
            for (int x = 0; x < 50; x++)
                image.Pixels.Pixels[image.Pixels.Offset(x, y) + 3] = 255;
        ws.Document.AddLayer(image);
        Assert.Same(image, At(ws, 70, 100));
        Assert.Null(At(ws, 130, 100));
        var mask = LayerMask.Filled(100, 100, LayerMask.Reveal);
        Array.Clear(mask, 0, 100 * 50); // hides the upper half
        image.SetMask(mask);
        Assert.Null(At(ws, 70, 70));
        Assert.Same(image, At(ws, 70, 130));
    }

    [Fact]
    public void Groups_GiveTheOutermostOne_AndSelectLayerTakesIt()
    {
        using var ws = NewPage();
        var box = AddShape(ws, ShapeKind.Rectangle, 20, 20, 50, 50);
        var inner = ws.GroupNode(box, "Inner")!;
        var outer = ws.GroupNode(inner, "Outer")!;
        Assert.Same(box, At(ws, 40, 40));
        Assert.Same(outer, At(ws, 40, 40, groups: true));
        ws.SelectLayer(outer);
        Assert.Same(outer, ws.Document.ActiveNode);
        outer.IsVisible = false;
        Assert.Null(At(ws, 40, 40));
    }
}
