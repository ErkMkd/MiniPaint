using System.IO.Compression;
using MiniPaint.Core.Document;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Project;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Tests;

public class PhotoLayerTests
{
    private static readonly TextColor Red = new(255, 0, 0), Green = new(0, 255, 0), Blue = new(0, 0, 255), White = new(255, 255, 255);

    /// <summary>Upright test image: red | green over blue | white.</summary>
    private static TextColor QuadrantAt(int x, int y, int width, int height) =>
        y < height / 2 ? x < width / 2 ? Red : Green : x < width / 2 ? Blue : White;

    private static PixelBuffer Image(int width, int height, Func<int, int, TextColor> color)
    {
        var image = new PixelBuffer(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var c = color(x, y);
                new[] { c.R, c.G, c.B, c.A }.CopyTo(image.Pixels[image.Offset(x, y)..]);
            }
        }
        return image;
    }

    private static Photo Quadrants(int width, int height)
    {
        using var image = Image(width, height, (x, y) => QuadrantAt(x, y, width, height));
        return new Photo(ImageCodec.EncodePngBytes(image));
    }

    private static DocumentWorkspace NewWorkspace() => new(PaintDocument.CreateBlank("Test", 300, 200));

    private static TextColor At(DocumentWorkspace ws, double x, double y)
    {
        var image = ws.GetComposite();
        var px = image.PixelsReadOnly[image.Offset((int)x, (int)y)..];
        return new TextColor(px[0], px[1], px[2], px[3]);
    }

    /// <summary>The colors near the four corners of a layer: top-left, top-right, bottom-left, bottom-right.</summary>
    private static TextColor[] Corners(DocumentWorkspace ws, Layer layer)
    {
        var box = DocBox.Of(layer)!.Value;
        return [At(ws, box.Left + 3, box.Top + 3), At(ws, box.Right - 4, box.Top + 3),
            At(ws, box.Left + 3, box.Bottom - 4), At(ws, box.Right - 4, box.Bottom - 4)];
    }

    private static TextMatrix Rotation(double degrees)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        return new TextMatrix(cos, sin, -sin, cos);
    }

    // --- Reading files ---

    /// <summary>A JPEG with the note of a camera (EXIF orientation) that says how it was held.</summary>
    private static byte[] Jpeg(PixelBuffer image, int orientation)
    {
        var jpeg = ImageCodec.EncodeJpegBytes(image, 100);
        byte[] exif =
        [
            0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8, .. "II"u8, 42, 0, 8, 0, 0, 0,
            1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0
        ];
        return [jpeg[0], jpeg[1], .. exif, .. jpeg[2..]];
    }

    /// <summary>EXIF: which side of the scene the first row of the file is, then its first column.</summary>
    [Theory]
    [InlineData(1, "top", "left")]
    [InlineData(2, "top", "right")]
    [InlineData(3, "bottom", "right")]
    [InlineData(4, "bottom", "left")]
    [InlineData(5, "left", "top")]
    [InlineData(6, "right", "top")]
    [InlineData(7, "right", "bottom")]
    [InlineData(8, "left", "bottom")]
    public void CameraPhotos_AreUpright(int orientation, string firstRow, string firstColumn)
    {
        const int width = 96, height = 64;
        bool sideways = firstRow is "left" or "right";
        using var saved = Image(sideways ? height : width, sideways ? width : height, (column, row) =>
        {
            int x = 0, y = 0;
            foreach (var (side, distance) in new[] { (firstRow, row), (firstColumn, column) })
            {
                if (side == "left") x = distance;
                if (side == "right") x = width - 1 - distance;
                if (side == "top") y = distance;
                if (side == "bottom") y = height - 1 - distance;
            }
            return QuadrantAt(x, y, width, height);
        });
        var file = Jpeg(saved, orientation);

        using var opened = ImageCodec.Load(new MemoryStream(file));
        Assert.Equal((width, height), (opened.Width, opened.Height));
        var photo = new Photo(file);
        Assert.Equal((width, height, ".jpg"), (photo.Width, photo.Height, photo.Extension));
        foreach (int shrink in new[] { 1, 4 })
        {
            using var ws = NewWorkspace();
            var layer = ws.PlacePhoto(photo)!;
            ws.ChangeShape(layer, "Smaller", s => s with { Content = s.Content with { Width = width / shrink, Height = height / shrink } });
            foreach (var (expected, placed) in new[] { Red, Green, Blue, White }.Zip(Corners(ws, layer)))
                AssertClose(expected, placed);
        }
        foreach (var (x, y) in new[] { (10, 10), (85, 10), (10, 53), (85, 53) })
        {
            var px = opened.PixelsReadOnly[opened.Offset(x, y)..];
            AssertClose(QuadrantAt(x, y, width, height), new TextColor(px[0], px[1], px[2]));
        }

        static void AssertClose(TextColor expected, TextColor actual)
        {
            Assert.InRange(actual.R, expected.R - 12, expected.R + 12);
            Assert.InRange(actual.G, expected.G - 12, expected.G + 12);
            Assert.InRange(actual.B, expected.B - 12, expected.B + 12);
        }
    }

    [Fact]
    public void NotAnImage_IsRefused() => Assert.Throws<InvalidOperationException>(() => new Photo([1, 2, 3, 4, 5, 6, 7, 8]));

    // --- Placing ---

    [Fact]
    public void Place_SmallPhoto_KeepsItsPixels_InTheMiddle()
    {
        using var ws = NewWorkspace();
        using var image = Image(61, 41, (x, y) => new TextColor((byte)(x * 4), (byte)(y * 6), (byte)((x * 7 + y * 13) % 256)));
        var layer = ws.PlacePhoto(new Photo(ImageCodec.EncodePngBytes(image)))!;
        Assert.Equal("Photo 1", layer.Name);
        Assert.Same(layer, ws.Document.ActiveLayer);
        Assert.Equal(new DocBox(119, 79, 180, 120), DocBox.Of(layer));
        for (int y = 0; y < 41; y++)
        {
            for (int x = 0; x < 61; x++)
                Assert.Equal(new TextColor((byte)(x * 4), (byte)(y * 6), (byte)((x * 7 + y * 13) % 256)), At(ws, 119 + x, 79 + y));
        }

        ws.History.Undo();
        Assert.Single(ws.Document.Layers);
        ws.History.Redo();
        Assert.Equal(new TextColor(0, 0, 0), At(ws, 119, 79));
        Assert.Equal("portrait", ws.PlacePhoto(Quadrants(20, 20), "portrait")!.Name);
    }

    [Fact]
    public void Place_LargePhoto_IsWhole_OnHalfThePage()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(1200, 1600))!;
        Assert.Equal(new DocBox(112, 50, 187, 150), DocBox.Of(layer));
        Assert.Equal([Red, Green, Blue, White], Corners(ws, layer));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(16)]
    public void Shrunk_FineDetail_BecomesAnEvenGray(int shrink)
    {
        using var ws = NewWorkspace();
        using var image = Image(960, 960, (x, y) => (x + y) % 2 == 0 ? White : TextColor.Black);
        var layer = ws.PlacePhoto(new Photo(ImageCodec.EncodePngBytes(image)))!;
        int size = 960 / shrink;
        ws.ChangeShape(layer, "Size", s => s with { X = 0, Y = 0, Content = s.Content with { Width = size, Height = size } });
        for (int i = 5; i < Math.Min(size, 200) - 5; i++)
            Assert.InRange(At(ws, i, i / 2 + 3).R, 120, 135);
    }

    // --- Frame ---

    [Fact]
    public void Frame_Circle_HidesTheCorners_AndWholeBringsThemBack()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(60, 80))!;
        var whole = DocBox.Of(layer);
        Assert.Equal(new DocBox(120, 60, 180, 140), whole);

        ws.SetPhotoFrame(layer, PhotoFrame.Circle);
        Assert.Equal(new DocBox(120, 70, 180, 130), DocBox.Of(layer)); // the shorter side and the middle stay
        Assert.Equal(new TextColor(0, 0, 0, 0), At(ws, 123, 73));
        Assert.Equal([Red, Green, Blue, White], [At(ws, 140, 90), At(ws, 160, 90), At(ws, 140, 110), At(ws, 160, 110)]);
        Assert.InRange(At(ws, 128, 79).A, 1, 254); // smooth edge

        ws.SetPhotoFrame(layer, PhotoFrame.Square);
        Assert.Equal([Red, Green, Blue, White], Corners(ws, layer));
        ws.SetPhotoFrame(layer, PhotoFrame.Whole);
        Assert.Equal(whole, DocBox.Of(layer));
        ws.History.Undo(); // quick successive changes are one step
        Assert.Equal(whole, DocBox.Of(layer));
        Assert.Equal("Place Photo", ws.History.Latest!.Name);
    }

    [Fact]
    public void Photo_FillsItsFrame_Undistorted_WhateverTheFrame()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(80, 80))!;
        foreach (var (width, height) in new[] { (200, 20), (20, 150), (133, 77) })
        {
            ws.ChangeShape(layer, "Size", s => s with { X = 40, Y = 20, Content = s.Content with { Width = width, Height = height } });
            Assert.Equal(new DocBox(40, 20, 40 + width, 20 + height), DocBox.Of(layer));
            Assert.Equal([Red, Green, Blue, White], Corners(ws, layer));
            // The middle of the photo is the middle of the frame.
            Assert.Equal((Red, White), (At(ws, 40 + width / 2 - 3, 20 + height / 2 - 3), At(ws, 40 + width / 2 + 3, 20 + height / 2 + 3)));
        }
    }

    [Fact]
    public void Reframe_MovesThePhoto_NotTheFrame_AndNeverLeavesAGap()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(80, 80))!; // 110–190 × 60–140
        var frame = DocBox.Of(layer);
        Assert.False(layer.Shape!.Content.Photo!.CanMoveIn(80, 80));
        ws.SetPhotoFill(layer, p => p with { Zoom = 2 });
        Assert.True(layer.Shape!.Content.Photo!.CanMoveIn(80, 80));

        Assert.True(ws.BeginShapeEdit(layer));
        var start = PlacedShape.Of(layer)!;
        ws.UpdateShape(start.MovePhoto(12, -7));
        ws.EndShapeEdit();
        Assert.Equal(frame, DocBox.Of(layer));
        Assert.Equal((Red, Green), (At(ws, 159, 80), At(ws, 164, 80))); // the middle went 12 to the right…
        Assert.Equal((Red, Blue), (At(ws, 120, 90), At(ws, 120, 95))); // …and 7 up

        ws.ChangeShape(layer, "Far", s => s.MovePhoto(-1000, -1000));
        Assert.Equal([White, White, White, White], Corners(ws, layer));
        Assert.Equal(White, At(ws, 189, 139));
        ws.ChangeShape(layer, "Far", s => s.MovePhoto(1000, 1000));
        Assert.Equal([Red, Red, Red, Red], Corners(ws, layer));

        ws.SetPhotoFill(layer, p => p with { Zoom = 0.2 });
        Assert.Equal(1, layer.Shape!.Content.Photo!.Zoom);
        Assert.Equal([Red, Green, Blue, White], Corners(ws, layer));
    }

    [Fact]
    public void Whole_ShowsAllOfAZoomedPhoto()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(60, 80))!;
        ws.SetPhotoFrame(layer, PhotoFrame.Circle);
        ws.SetPhotoFill(layer, p => p with { Zoom = 4, CenterX = 0.9 });
        ws.SetPhotoFrame(layer, PhotoFrame.Whole);
        Assert.Equal(new DocBox(120, 60, 180, 140), DocBox.Of(layer));
        Assert.Equal([Red, Green, Blue, White], Corners(ws, layer));
        Assert.Equal(1, layer.Shape!.Content.Photo!.Zoom);
    }

    [Fact]
    public void Click_ChangesNothing_AndDrawsNothingAgain()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(60, 80))!;
        ws.Document.IsDirty = false;
        var (step, pixels) = (ws.History.Latest, layer.Pixels);
        Assert.True(ws.BeginShapeEdit(layer));
        ws.EndShapeEdit();
        Assert.False(ws.IsEditingShape);
        Assert.Same(step, ws.History.Latest);
        Assert.Same(pixels, layer.Pixels);

        // Moved, then back: no step either.
        Assert.True(ws.BeginShapeEdit(layer));
        var start = PlacedShape.Of(layer)!;
        ws.UpdateShape(start.MovedBy(15, 0));
        ws.UpdateShape(start);
        ws.EndShapeEdit();
        Assert.Same(step, ws.History.Latest);
        Assert.False(ws.Document.IsDirty);
        Assert.Equal(Red, At(ws, 121, 61));
    }

    [Fact]
    public void Outline_IsPaintedOverThePhoto()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(80, 80))!;
        ws.SetPhotoFrame(layer, PhotoFrame.Circle);
        ws.SetShapeStyle(layer, new ShapeStyle { HasStroke = true, Stroke = TextColor.Black, StrokeWidth = 4 });
        Assert.Equal((TextColor.Black, Red), (At(ws, 112, 99), At(ws, 116, 97)));
    }

    [Fact]
    public void ZoomSlider_IsOneStep_AndOtherChangesAreTheirs()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(80, 80))!;
        for (int i = 1; i <= 5; i++)
            ws.SetPhotoFill(layer, p => p with { Zoom = 1 + i * 0.1 });
        ws.SetPhotoFrame(layer, PhotoFrame.Circle);
        ws.History.Undo();
        Assert.Equal((ShapeKind.Rectangle, 1.5), (layer.Shape!.Content.Kind, layer.Shape.Content.Photo!.Zoom));
        ws.History.Undo();
        Assert.Equal(1, layer.Shape!.Content.Photo!.Zoom);
    }

    [Fact]
    public void Replace_KeepsTheFrame()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(80, 80))!;
        ws.SetPhotoFrame(layer, PhotoFrame.Circle);
        ws.SetPhotoFill(layer, p => p with { Zoom = 3 });
        using var blue = Image(30, 90, (_, _) => Blue);
        ws.ReplacePhoto(layer, new Photo(ImageCodec.EncodePngBytes(blue)));
        Assert.Equal(new DocBox(110, 60, 190, 140), DocBox.Of(layer));
        Assert.Equal((ShapeKind.Ellipse, 1.0, Blue), (layer.Shape!.Content.Kind, layer.Shape.Content.Photo!.Zoom, At(ws, 150, 100)));
        ws.History.Undo();
        Assert.Equal(3, layer.Shape!.Content.Photo!.Zoom);
    }

    // --- Ellipses, clicks ---

    [Fact]
    public void Ellipse_IsHitInside_NotAtTheCorners()
    {
        var disc = new PlacedShape(new ShapeContent(ShapeKind.Ellipse, 100, 60, new ShapeStyle()), 20, 30, TextMatrix.Identity);
        Assert.True(disc.IsHit(70, 60, 0));
        Assert.True(disc.IsHit(21, 60, 0));
        Assert.False(disc.IsHit(25, 34, 0));
        var ring = disc with { Content = disc.Content with { Style = new ShapeStyle { HasFill = false, HasStroke = true, StrokeWidth = 4 } } };
        Assert.False(ring.IsHit(70, 60, 1));
        Assert.True(ring.IsHit(22, 60, 1));
        Assert.True(ring.IsHit(70, 89, 1));
    }

    [Fact]
    public void Ellipse_Turned_TakesTheRoomItShows()
    {
        using var layer = new Layer("Disc", 1, 1);
        layer.SetShape(new PlacedShape(new ShapeContent(ShapeKind.Ellipse, 80, 80, new ShapeStyle()), 100, 20, TextMatrix.Identity)
            .Transformed(Rotation(45)));
        var box = DocBox.Of(layer)!.Value;
        Assert.Equal((80.0, 80.0), (Math.Round(box.Right - box.Left, 6), Math.Round(box.Bottom - box.Top, 6)));
        Assert.True(PixelOps.TryGetOpaqueBounds(layer.Pixels, out int x, out _, out int width, out _));
        Assert.InRange(layer.OffsetX + x, box.Left - 1.01, box.Left + 1.01);
        Assert.InRange(width, 80, 82);
    }

    [Fact]
    public void ShapeLayerAt_FindsPhotosApart()
    {
        using var ws = NewWorkspace();
        var photo = ws.PlacePhoto(Quadrants(80, 80))!;
        Assert.Same(photo, ws.ShapeLayerAt(150, 100, 0, photos: true));
        Assert.Null(ws.ShapeLayerAt(150, 100, 0));
        Assert.Null(ws.ShapeLayerAt(20, 20, 0, photos: true));
    }

    // --- Turned, resized ---

    [Fact]
    public void QuarterTurnsAndMirrors_TurnThePhoto_AndItsEdgesStaySharp()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(80, 40))!;
        var straight = PlacedShape.Of(layer)! with { X = 150, Y = 100 };

        Check(Rotation(90), new DocBox(110, 100, 150, 180), [Blue, Red, White, Green]);
        Check(Rotation(180), new DocBox(70, 60, 150, 100), [White, Blue, Green, Red]);
        Check(Rotation(270), new DocBox(150, 20, 190, 100), [Green, White, Red, Blue]);
        Check(TextMatrix.Scale(-1, 1), new DocBox(70, 100, 150, 140), [Green, Red, White, Blue]);

        // The handles of a turned photo follow the pointer, on whole pixels.
        var turned = straight.Transformed(Rotation(90));
        layer.SetShape(turned.DragHandle(5, 0, 170.4, false));
        Assert.Equal(new DocBox(110, 100, 150, 170), DocBox.Of(layer));
        Assert.Equal((SnapAxes.Y, SnapAxes.X), (turned.AxesOf(5), turned.AxesOf(6)));

        void Check(TextMatrix change, DocBox box, TextColor[] corners)
        {
            layer.SetShape(straight.Transformed(change));
            ws.InvalidateComposite();
            Assert.Equal(box, DocBox.Of(layer));
            Assert.Equal(corners, Corners(ws, layer));
            Assert.Equal((corners[0], 0), (At(ws, box.Left, box.Top), At(ws, box.Left - 1, box.Top).A)); // no soft edge
            // Back to where it was.
            var (sin, cos) = (change.B, change.A);
            var back = change.Determinant < 0 ? change : new TextMatrix(cos, -sin, sin, cos);
            Assert.Equal(straight, PlacedShape.Of(layer)!.Transformed(back));
        }
    }

    [Fact]
    public void FreeTransformAndImageSize_DrawFromTheOriginal()
    {
        using var ws = NewWorkspace();
        var layer = ws.PlacePhoto(Quadrants(1600, 1600))!; // 100 × 100
        Assert.True(ws.BeginTransform());
        ws.ActiveTransform!.ScaleX = ws.ActiveTransform.ScaleY = 0.1;
        ws.CommitTransform();
        DocumentResize.ResizeImage(ws.Document, 3000, 2000);
        var box = DocBox.Of(layer)!.Value;
        Assert.InRange(box.Right - box.Left, 99, 101);
        int middle = (int)Math.Round(box.CenterX), y = (int)box.Top + 20;
        // From the 10 pixels it had, the limit between the colors would be wide.
        Assert.Equal((Red, Green), (At(ws, middle - 3, y), At(ws, middle + 3, y)));
    }

    // --- Files ---

    [Fact]
    public void Project_KeepsPhotos_OnceEach()
    {
        var path = Path.Combine(Path.GetTempPath(), $"minipaint_photo_{Guid.NewGuid():N}.minipaint");
        try
        {
            using var ws = NewWorkspace();
            var layer = ws.PlacePhoto(Quadrants(80, 120))!;
            ws.SetPhotoFrame(layer, PhotoFrame.Circle);
            ws.SetPhotoFill(layer, p => new PhotoFill(p.Photo, 2.5, 0.25, 0.75));
            var copy = (Layer)ws.DuplicateNode(layer)!;
            ws.PlacePhoto(Quadrants(30, 30));
            ws.SaveProject(path);

            using (var zip = ZipFile.OpenRead(path))
            {
                Assert.Equal(["photos/photo_000.png", "photos/photo_001.png"],
                    zip.Entries.Select(e => e.FullName).Where(n => n.StartsWith("photos/")).Order());
                using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open());
                Assert.Contains("\"version\": 6", reader.ReadToEnd());
            }

            using (var loaded = ProjectSerializer.Load(path))
            {
                var (a, b) = (loaded.Layers[1].Shape!.Content.Photo!, loaded.Layers[2].Shape!.Content.Photo!);
                Assert.Same(a.Photo, b.Photo);
                Assert.Equal((2.5, 0.25, 0.75), (a.Zoom, a.CenterX, a.CenterY));
                Assert.Equal(layer.Shape!.Content.Photo!.Photo.File.ToArray(), a.Photo.File.ToArray());
                var drawnAgain = loaded.Layers[1];
                drawnAgain.SetShape(PlacedShape.Of(drawnAgain)!);
                Assert.Equal(layer.Pixels.PixelsReadOnly.ToArray(), drawnAgain.Pixels.PixelsReadOnly.ToArray());
            }

            // Without its file, a photo stays as the image it was.
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
                zip.GetEntry("photos/photo_000.png")!.Delete();
            using (var loaded = ProjectSerializer.Load(path))
            {
                Assert.False(loaded.Layers[1].IsDrawn);
                Assert.Equal(copy.Pixels.PixelsReadOnly.ToArray(), loaded.Layers[2].Pixels.PixelsReadOnly.ToArray());
                Assert.True(loaded.Layers[3].IsPhoto);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Pdf_HoldsThePhoto_AtTheSizeOfThePage()
    {
        using var ws = new DocumentWorkspace(PaintDocument.CreateBlank("CV", 620, 877, transparent: false, dpi: 75));
        var layer = ws.PlacePhoto(Quadrants(1200, 1200))!;
        ws.SetPhotoFrame(layer, PhotoFrame.Circle);
        using var stream = new MemoryStream();
        PdfExport.Write(ws.Document, stream, "CV");
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(stream.ToArray());
        var image = Assert.Single(pdf.GetPage(1).GetImages());
        Assert.Equal(75 / 72f, layer.Shape!.Content.Style.StrokeWidth); // 1 point
        Assert.Equal((310, 310), (image.WidthInSamples, image.HeightInSamples));
        Assert.Equal(310 * 72 / 75.0, image.Bounds.Width, 1);
    }
}
