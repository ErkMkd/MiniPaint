using MiniPaint.Core.Document;
using MiniPaint.Core.History;
using MiniPaint.Core.Project;

namespace MiniPaint.Core.Tests;

public class PrintSizeTests
{
    [Fact]
    public void Units_ConvertAtAResolution()
    {
        Assert.Equal(2480, Math.Round(PrintSize.ToPixels(210, LengthUnit.Millimeters, 300)));
        Assert.Equal(3508, Math.Round(PrintSize.ToPixels(29.7, LengthUnit.Centimeters, 300)));
        Assert.Equal(2550, PrintSize.ToPixels(8.5, LengthUnit.Inches, 300));
        Assert.Equal(640, PrintSize.ToPixels(640, LengthUnit.Pixels, 300));
        foreach (var unit in Enum.GetValues<LengthUnit>())
            Assert.Equal(12.5, PrintSize.FromPixels(PrintSize.ToPixels(12.5, unit, 150), unit, 150), 6);
        Assert.Equal("210 × 297 mm", PrintSize.Describe(2480, 3508, 300));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(99999, 2400)]
    [InlineData(double.NaN, 72)]
    [InlineData(double.PositiveInfinity, 72)]
    [InlineData(300, 300)]
    public void Resolution_StaysUsable(double asked, double kept)
    {
        using var doc = PaintDocument.CreateBlank("d", 4, 4);
        doc.Dpi = asked;
        Assert.Equal(kept, doc.Dpi);
    }

    [Fact]
    public void NewDocument_HasItsResolutionAndBackground()
    {
        using var manager = new WorkspaceManager();
        var page = manager.NewDocument("CV", 30, 40, transparent: false, dpi: 300).Document;
        Assert.Equal(300, page.Dpi);
        Assert.All(page.Layers[0].Pixels.PixelsReadOnly.ToArray(), b => Assert.Equal(255, b));

        var image = manager.NewDocument("Image", 30, 40).Document;
        Assert.Equal(PrintSize.DefaultDpi, image.Dpi);
        Assert.All(image.Layers[0].Pixels.PixelsReadOnly.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Project_KeepsTheResolution()
    {
        var path = Path.Combine(Path.GetTempPath(), $"minipaint_dpi_{Guid.NewGuid():N}.minipaint");
        try
        {
            foreach (double dpi in new[] { 72, 300, 96.5 })
            {
                using var doc = PaintDocument.CreateBlank("d", 8, 8, dpi: dpi);
                ProjectSerializer.Save(doc, path);
                using var loaded = ProjectSerializer.Load(path);
                Assert.Equal(dpi, loaded.Dpi);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Resolution_IsUndoable_AloneOrWithAResize()
    {
        using var doc = PaintDocument.CreateBlank("d", 40, 20);
        var history = new HistoryStack();

        history.Execute(new ResolutionCommand(doc, 300));
        Assert.Equal(300, doc.Dpi);

        history.Record(DocumentResizeCommand.ImageSize(doc, 80, 40, newDpi: 600));
        Assert.Equal((80, 40, 600), (doc.Width, doc.Height, doc.Dpi));
        history.Record(DocumentResizeCommand.CanvasSize(doc, 100, 50, CanvasAnchor.Center, newDpi: 150));
        Assert.Equal((100, 50, 150), (doc.Width, doc.Height, doc.Dpi));
        history.Record(DocumentResizeCommand.ImageSize(doc, 10, 5));
        Assert.Equal(150, doc.Dpi);

        history.Undo();
        history.Undo();
        Assert.Equal((80, 40, 600), (doc.Width, doc.Height, doc.Dpi));
        history.Undo();
        Assert.Equal((40, 20, 300), (doc.Width, doc.Height, doc.Dpi));
        history.Undo();
        Assert.Equal(72, doc.Dpi);
        history.Redo();
        history.Redo();
        Assert.Equal((80, 40, 600), (doc.Width, doc.Height, doc.Dpi));
    }
}
