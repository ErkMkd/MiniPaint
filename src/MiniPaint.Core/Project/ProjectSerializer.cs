using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiniPaint.Core.ColorMode;
using MiniPaint.Core.Composition;
using MiniPaint.Core.Document;
using MiniPaint.Core.Filters;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Project;

/// <summary>
/// Native .minipaint format: ZIP containing manifest.json + layer_N.png files (+ mask_N.png,
/// grayscale, for layers with a mask). Preserves layers, offsets, opacity, blend mode,
/// visibility, layer masks, groups, filters, editable text and shapes, and document dimensions. The photos
/// of photo layers are in photos/, as the files they came from; fonts that came with the document (from a PDF)
/// are in fonts/.
/// </summary>
public static class ProjectSerializer
{
    public const string Extension = ".minipaint";

    /// <summary>
    /// Version 2 adds layer masks, version 3 groups and filters (a "nodes" tree instead of the flat
    /// "layers" list), version 4 text layers, version 5 shape layers, version 6 photos and ellipses, version 7 texts with
    /// several styles or bullets, version 8 fonts that are not installed. A file is written with the lowest version that holds it, so projects that do not use
    /// the newer features still open in older MiniPaint builds.
    /// </summary>
    private const int FormatVersion = 8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static void Save(PaintDocument document, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = path + ".tmp";
        if (File.Exists(temp)) File.Delete(temp);

        using (var fs = File.Create(temp))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var cs = document.ColorSettings;
            cs.Sanitize();
            var layers = document.Layers;
            var allNodes = document.AllNodes.ToList();
            bool text = layers.Any(l => l.IsText);
            bool richText = layers.Any(l => l.Text?.Content.IsRich == true);
            bool shape = layers.Any(l => l.IsShape);
            bool photo = layers.Any(l => l.IsPhoto || l.Shape?.Content.Kind == ShapeKind.Ellipse);
            // One file for a photo, however many layers show it.
            var photos = layers.Select(l => l.Shape?.Content.Photo?.Photo).OfType<Photo>().Distinct()
                .Select((p, i) => (Photo: p, File: $"photos/photo_{i:D3}{p.Extension}"))
                .ToDictionary(p => p.Photo, p => p.File);
            var fonts = layers.Select(l => l.Text?.Content).OfType<TextContent>()
                .SelectMany(t => t.AllRuns.Select(r => r.Style.FontFamily)).Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(FontCatalog.EmbeddedFiles)
                .Select((f, i) => (Font: f, File: $"fonts/font_{i:D3}.ttf")).ToList();
            bool tree = text || shape || allNodes.Any(n => n is LayerGroup || n.Filters.Count > 0);
            var manifest = new ProjectManifest
            {
                Version = fonts.Count > 0 ? 8 : richText ? 7 : photo ? 6 : shape ? 5 : text ? 4 : tree ? 3 : layers.Any(l => l.HasMask) ? 2 : 1,
                Name = Path.GetFileNameWithoutExtension(path),
                Width = document.Width,
                Height = document.Height,
                Dpi = document.Dpi == PrintSize.DefaultDpi ? null : document.Dpi,
                VerticalGuides = GuidePositions(document, vertical: true),
                HorizontalGuides = GuidePositions(document, vertical: false),
                Fonts = fonts.Count > 0 ? fonts.Select(f => FontManifest.From(f.Font, f.File)).ToList() : null,
                ActiveLayerIndex = tree
                    ? allNodes.FindIndex(n => n.Id == document.ActiveLayerId)
                    : IndexOf(layers, document.ActiveLayerId),
                ColorMode = cs.Mode.ToString(),
                ColorCount = cs.ColorCount,
                HalfBright = cs.HalfBright,
                Quantizer = cs.Quantizer.ToString(),
                Dither = cs.Dither.ToString(),
                PaletteCustomized = cs.PaletteCustomized,
                Palette = cs.Palette?.Select(c => $"{c.R:X2}{c.G:X2}{c.B:X2}").ToList(),
                Layers = tree ? null : layers.Select((l, i) => new LayerManifest
                {
                    Name = l.Name,
                    Visible = l.IsVisible,
                    Opacity = l.Opacity,
                    BlendMode = l.BlendMode.ToString(),
                    OffsetX = l.OffsetX,
                    OffsetY = l.OffsetY,
                    File = LayerFile(i),
                    Mask = l.HasMask ? MaskFile(i) : null
                }).ToList(),
                Nodes = tree ? NodesOf(document.Root, layers, photos) : null
            };

            var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                writer.Write(JsonSerializer.Serialize(manifest, JsonOptions));
            }

            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                var entry = zip.CreateEntry(LayerFile(i), CompressionLevel.Optimal);
                using (var entryStream = entry.Open())
                    ImageCodec.SavePng(layer.Pixels, entryStream);

                if (layer.Mask is { } mask)
                {
                    var maskEntry = zip.CreateEntry(MaskFile(i), CompressionLevel.Optimal);
                    using var maskStream = maskEntry.Open();
                    using var gray = MaskToGray(mask, layer.Pixels.Width, layer.Pixels.Height);
                    ImageCodec.SavePng(gray, maskStream);
                }
            }

            foreach (var (font, file) in fonts)
            {
                using var fontStream = zip.CreateEntry(file, CompressionLevel.Optimal).Open();
                fontStream.Write(font.File.Span);
            }

            foreach (var (image, file) in photos)
            {
                using var photoStream = zip.CreateEntry(file, CompressionLevel.NoCompression).Open(); // already compressed
                photoStream.Write(image.File.Span);
            }
        }

        if (File.Exists(path)) File.Delete(path);
        File.Move(temp, path);

        document.ProjectPath = path;
        document.Name = Path.GetFileNameWithoutExtension(path);
        document.IsDirty = false;
    }

    public static PaintDocument Load(string path)
    {
        using var fs = File.OpenRead(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidOperationException("Invalid MiniPaint project: missing manifest.json");

        ProjectManifest manifest;
        using (var reader = new StreamReader(manifestEntry.Open()))
        {
            var json = reader.ReadToEnd();
            manifest = JsonSerializer.Deserialize<ProjectManifest>(json, JsonOptions)
                ?? throw new InvalidOperationException("Invalid MiniPaint project: bad manifest.");
        }

        if (manifest.Version > FormatVersion)
            throw new InvalidOperationException($"Unsupported project version {manifest.Version}.");

        // Named after its file, which may have been renamed since it was saved.
        var doc = new PaintDocument(Path.GetFileNameWithoutExtension(path), manifest.Width, manifest.Height)
        {
            ProjectPath = path,
            Dpi = manifest.Dpi ?? PrintSize.DefaultDpi,
            Guides = (manifest.VerticalGuides ?? []).Select(p => new Guide(true, p))
                .Concat((manifest.HorizontalGuides ?? []).Select(p => new Guide(false, p)))
                .ToList()
        };

        if (manifest.Nodes is { } nodes)
        {
            var media = new Media(LoadFonts(zip, manifest.Fonts));
            foreach (var node in nodes)
                doc.AddNode(LoadNode(zip, node, media), doc.Root);
        }
        else
        {
            foreach (var layerInfo in manifest.Layers ?? [])
            {
                doc.AddLayer(LoadLayer(zip, new NodeManifest
                {
                    Name = layerInfo.Name,
                    Visible = layerInfo.Visible,
                    Opacity = layerInfo.Opacity,
                    BlendMode = layerInfo.BlendMode,
                    OffsetX = layerInfo.OffsetX,
                    OffsetY = layerInfo.OffsetY,
                    File = layerInfo.File,
                    Mask = layerInfo.Mask
                }, new Media(new Dictionary<string, string>())));
            }
        }

        if (doc.Layers.Count == 0)
            throw new InvalidOperationException("Project contains no layers.");

        var active = manifest.Nodes is not null
            ? doc.AllNodes.ElementAtOrDefault(manifest.ActiveLayerIndex)
            : manifest.ActiveLayerIndex >= 0 && manifest.ActiveLayerIndex < doc.Layers.Count
                ? doc.Layers[manifest.ActiveLayerIndex]
                : null;
        doc.ActiveLayerId = (active ?? doc.Layers[^1]).Id;

        if (Enum.TryParse<ColorModeKind>(manifest.ColorMode, ignoreCase: true, out var mode))
            doc.ColorSettings.Mode = mode;
        if (manifest.ColorCount is int cc)
            doc.ColorSettings.ColorCount = cc;
        doc.ColorSettings.HalfBright = manifest.HalfBright ?? false;
        if (Enum.TryParse<QuantizerKind>(manifest.Quantizer, ignoreCase: true, out var q))
            doc.ColorSettings.Quantizer = q;
        if (Enum.TryParse<DitherKind>(manifest.Dither, ignoreCase: true, out var d))
            doc.ColorSettings.Dither = d;
        doc.ColorSettings.Sanitize();
        if (manifest.Palette is { Count: > 0 })
        {
            var colors = new List<PaletteRgb>(manifest.Palette.Count);
            foreach (var hex in manifest.Palette)
            {
                if (hex is null || hex.Length < 6) continue;
                if (byte.TryParse(hex.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) &&
                    byte.TryParse(hex.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) &&
                    byte.TryParse(hex.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                    colors.Add(new PaletteRgb(r, g, b));
            }
            if (colors.Count > 0)
                doc.ColorSettings.SetPalette(colors, manifest.PaletteCustomized ?? true);
        }

        doc.IsDirty = false;
        return doc;
    }

    public static void ExportPng(PaintDocument document, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var composite = CompositeForExport(document);
        ImageCodec.SavePng(composite, path);
    }

    public static void ExportPng(PaintDocument document, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(stream);
        using var composite = CompositeForExport(document);
        ImageCodec.SavePng(composite, stream);
    }

    /// <summary>Merged JPEG; transparency is flattened onto white (JPEG has no alpha).</summary>
    public static void ExportJpeg(PaintDocument document, string path, int quality = ImageCodec.DefaultJpegQuality)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var composite = CompositeForExport(document);
        ImageCodec.SaveJpeg(composite, path, quality);
    }

    public static void ExportJpeg(PaintDocument document, Stream stream, int quality = ImageCodec.DefaultJpegQuality)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(stream);
        using var composite = CompositeForExport(document);
        ImageCodec.SaveJpeg(composite, stream, quality);
    }

    /// <summary>Merged layers with the document's image mode applied, as shown on the canvas.</summary>
    internal static PixelBuffer CompositeForExport(PaintDocument document)
    {
        var composite = Composition.CompositionEngine.Composite(document);
        if (document.ColorSettings.Mode != ColorModeKind.Rgba)
            ColorModePipeline.ApplyInPlace(composite, document.ColorSettings);
        return composite;
    }

    private static string LayerFile(int index) => $"layers/layer_{index:D3}.png";
    private static string MaskFile(int index) => $"layers/mask_{index:D3}.png";

    private static List<NodeManifest> NodesOf(
        LayerGroup group, IReadOnlyList<Layer> layers, IReadOnlyDictionary<Photo, string> photos)
    {
        var list = new List<NodeManifest>(group.Children.Count);
        foreach (var node in group.Children)
        {
            var info = new NodeManifest
            {
                Name = node.Name,
                Visible = node.IsVisible,
                Opacity = node.Opacity,
                BlendMode = node.BlendMode.ToString(),
                Filters = node.Filters.Count > 0 ? node.Filters.Select(FilterManifest.From).ToList() : null
            };
            if (node is Layer layer)
            {
                int i = IndexOf(layers, layer.Id);
                info.OffsetX = layer.OffsetX;
                info.OffsetY = layer.OffsetY;
                info.File = LayerFile(i);
                info.Mask = layer.HasMask ? MaskFile(i) : null;
                info.Text = layer.Text is { } text ? TextManifest.From(text) : null;
                info.Shape = layer.Shape is { } shape ? ShapeManifest.From(shape, photos) : null;
            }
            else if (node is LayerGroup child)
            {
                info.Type = "group";
                info.Expanded = child.IsExpanded;
                info.Children = NodesOf(child, layers, photos);
            }
            list.Add(info);
        }
        return list;
    }

    /// <summary>What layers share while a project is read.</summary>
    /// <param name="FontNames">The names its fonts go by here (see <see cref="FontCatalog.AddEmbedded"/>).</param>
    private sealed record Media(IReadOnlyDictionary<string, string> FontNames)
    {
        /// <summary>Photos already read, by file.</summary>
        public Dictionary<string, Photo?> Photos { get; } = new();
    }

    private static IReadOnlyDictionary<string, string> LoadFonts(ZipArchive zip, List<FontManifest>? fonts)
    {
        var files = new List<EmbeddedFont>();
        foreach (var font in fonts ?? [])
        {
            if (string.IsNullOrWhiteSpace(font.Family) || zip.GetEntry(font.File) is not { } entry) continue;
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            files.Add(new EmbeddedFont(font.Family, new FontFace(font.Weight, font.Width, font.Italic), ms.ToArray()));
        }
        return FontCatalog.AddEmbedded(files);
    }

    private static LayerNode LoadNode(ZipArchive zip, NodeManifest info, Media media)
    {
        if (info.Type != "group")
            return LoadLayer(zip, info, media);

        BlendModeNames.TryParse(info.BlendMode, out var blendMode);
        var group = new LayerGroup(info.Name)
        {
            IsVisible = info.Visible,
            Opacity = info.Opacity,
            BlendMode = blendMode,
            IsExpanded = info.Expanded ?? true,
            Filters = LoadFilters(info.Filters)
        };
        foreach (var child in info.Children ?? [])
            group.Insert(group.Children.Count, LoadNode(zip, child, media));
        return group;
    }

    private static Layer LoadLayer(ZipArchive zip, NodeManifest info, Media media)
    {
        if (info.File is not { } file)
            throw new InvalidOperationException($"Layer '{info.Name}' has no image file.");
        var pixels = LoadImage(zip, file, "layer");
        BlendModeNames.TryParse(info.BlendMode, out var blendMode);
        var layer = new Layer(info.Name, pixels, info.OffsetX, info.OffsetY)
        {
            IsVisible = info.Visible,
            Opacity = info.Opacity,
            BlendMode = blendMode,
            Filters = LoadFilters(info.Filters)
        };
        if (info.Mask is { } maskFile)
        {
            using var gray = LoadImage(zip, maskFile, "mask");
            if (gray.Width != pixels.Width || gray.Height != pixels.Height)
                throw new InvalidOperationException($"Mask {maskFile} does not match its layer size.");
            layer.SetMask(GrayToMask(gray));
        }
        // The saved image is shown as is (the font may be missing here); it is drawn again when edited.
        var text = info.Text?.ToLayerText();
        if (text is not null)
            text = text with { Content = text.Content.WithFontNames(media.FontNames) };
        layer.RestoreDrawing((LayerDrawing?)text ?? info.Shape?.ToLayerShape(file => LoadPhoto(zip, file, media.Photos)));
        return layer;
    }

    /// <summary>Null when the file is missing or cannot be read.</summary>
    private static Photo? LoadPhoto(ZipArchive zip, string file, Dictionary<string, Photo?> photos)
    {
        if (photos.TryGetValue(file, out var photo)) return photo;
        if (zip.GetEntry(file) is { } entry)
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            try
            {
                photo = new Photo(ms.ToArray());
            }
            catch (InvalidOperationException)
            {
                // Not an image: the layer stays as it was drawn.
            }
        }
        return photos[file] = photo;
    }

    /// <summary>Filters of a kind this build does not know are left out.</summary>
    private static LayerFilter[] LoadFilters(List<FilterManifest>? filters) =>
        filters?.Select(f => f.ToFilter()).OfType<LayerFilter>().ToArray() ?? [];

    private static PixelBuffer LoadImage(ZipArchive zip, string file, string kind)
    {
        var entry = zip.GetEntry(file)
            ?? throw new InvalidOperationException($"Missing {kind} file: {file}");
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.Position = 0;
        return ImageCodec.Load(ms);
    }

    /// <summary>Opaque gray image of a mask (white shows, black hides), readable in any viewer.</summary>
    private static PixelBuffer MaskToGray(byte[] mask, int width, int height)
    {
        var gray = new PixelBuffer(width, height);
        var px = gray.Pixels;
        for (int i = 0; i < mask.Length; i++)
        {
            int o = i * 4;
            px[o] = px[o + 1] = px[o + 2] = mask[i];
            px[o + 3] = 255;
        }
        return gray;
    }

    private static byte[] GrayToMask(PixelBuffer gray)
    {
        var px = gray.PixelsReadOnly;
        var mask = new byte[gray.Width * gray.Height];
        for (int i = 0; i < mask.Length; i++)
            mask[i] = px[i * 4];
        return mask;
    }

    private static int IndexOf(IReadOnlyList<Layer> layers, Guid? id)
    {
        if (id is null) return -1;
        for (int i = 0; i < layers.Count; i++)
            if (layers[i].Id == id) return i;
        return -1;
    }

    private static List<int>? GuidePositions(PaintDocument document, bool vertical)
    {
        var positions = document.Guides.Where(g => g.IsVertical == vertical).Select(g => g.Position).ToList();
        return positions.Count > 0 ? positions : null;
    }

    private sealed class ProjectManifest
    {
        public int Version { get; set; }
        public string? Name { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

        /// <summary>Left out at the default 72 dpi. Not a new version: older builds open the project without it.</summary>
        public double? Dpi { get; set; }

        /// <summary>Pixels from the left and from the top; left out when there are none. Older builds ignore them.</summary>
        public List<int>? VerticalGuides { get; set; }
        public List<int>? HorizontalGuides { get; set; }

        /// <summary>Fonts that are not installed, with the characters the document came with.</summary>
        public List<FontManifest>? Fonts { get; set; }

        public int ActiveLayerIndex { get; set; }
        public string? ColorMode { get; set; }
        public int? ColorCount { get; set; }
        public bool? HalfBright { get; set; }
        public string? Quantizer { get; set; }
        public string? Dither { get; set; }
        public bool? PaletteCustomized { get; set; }
        public List<string>? Palette { get; set; }

        /// <summary>Versions 1–2: the layers, bottom → top.</summary>
        public List<LayerManifest>? Layers { get; set; }

        /// <summary>Version 3 on: the layer tree, bottom → top (ActiveLayerIndex counts its entries depth-first).</summary>
        public List<NodeManifest>? Nodes { get; set; }
    }

    private sealed class FontManifest
    {
        public string Family { get; set; } = "";
        public int Weight { get; set; } = 400;
        public int Width { get; set; } = 5;
        public bool Italic { get; set; }
        public string File { get; set; } = "";

        public static FontManifest From(EmbeddedFont font, string file) => new()
        {
            Family = font.Family,
            Weight = font.Face.Weight,
            Width = font.Face.Width,
            Italic = font.Face.Italic,
            File = file
        };
    }

    private sealed class NodeManifest
    {
        /// <summary>"layer" or "group".</summary>
        public string Type { get; set; } = "layer";
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public float Opacity { get; set; } = 1f;
        public string? BlendMode { get; set; }
        public List<FilterManifest>? Filters { get; set; }
        public int OffsetX { get; set; }
        public int OffsetY { get; set; }
        public string? File { get; set; }
        public string? Mask { get; set; }
        public TextManifest? Text { get; set; }
        public ShapeManifest? Shape { get; set; }
        public bool? Expanded { get; set; }
        public List<NodeManifest>? Children { get; set; }
    }

    /// <summary>The text of a text layer (the layer's image is its rendering).</summary>
    private sealed class TextManifest
    {
        public string Content { get; set; } = "";
        public string Font { get; set; } = "";
        public int Weight { get; set; } = 400;
        public int Width { get; set; } = 5;
        public bool Italic { get; set; }
        public float Size { get; set; } = 32;
        /// <summary>RRGGBBAA.</summary>
        public string? Color { get; set; }
        public string? Align { get; set; }
        public float LineSpacing { get; set; } = 1;
        public float LetterSpacing { get; set; }
        public bool AntiAlias { get; set; } = true;
        /// <summary>Width the text wraps in; 0 = no wrapping.</summary>
        public float BoxWidth { get; set; }
        /// <summary>Anchor from the top-left pixel of the layer image.</summary>
        public double AnchorX { get; set; }
        public double AnchorY { get; set; }
        /// <summary>Rotation / stretch (A, B, C, D); absent when there is none.</summary>
        public double[]? Matrix { get; set; }
        /// <summary>The styles along the text when there are several; the values above are then those of the first one.</summary>
        public List<TextRunManifest>? Runs { get; set; }
        /// <summary>The bullet of each paragraph ("" = none); absent without bullets.</summary>
        public List<string?>? Bullets { get; set; }

        public static TextManifest From(LayerText text)
        {
            var style = text.Content.Style;
            return new TextManifest
            {
                Content = text.Content.Text,
                Font = style.FontFamily,
                Weight = style.Weight,
                Width = style.Width,
                Italic = style.Italic,
                Size = style.Size,
                Color = style.Color.ToHex(),
                Align = style.Align.ToString(),
                LineSpacing = style.LineSpacing,
                LetterSpacing = style.LetterSpacing,
                AntiAlias = style.AntiAlias,
                BoxWidth = text.Content.BoxWidth,
                AnchorX = text.AnchorX,
                AnchorY = text.AnchorY,
                Matrix = FromMatrix(text.Matrix),
                Runs = text.Content.Runs.Count > 0 ? text.Content.Runs.Select(TextRunManifest.From).ToList() : null,
                Bullets = text.Content.Bullets.Count > 0 ? [.. text.Content.Bullets] : null
            };
        }

        public LayerText ToLayerText()
        {
            Enum.TryParse<TextAlign>(Align, ignoreCase: true, out var align);
            var style = new TextStyle
            {
                FontFamily = Font,
                Weight = Weight,
                Width = Width,
                Italic = Italic,
                Size = Size,
                Color = TextColor.FromHex(Color),
                Align = align,
                LineSpacing = LineSpacing,
                LetterSpacing = LetterSpacing,
                AntiAlias = AntiAlias
            };
            return new LayerText(
                TextContent.Create(Content, style, Runs?.Select(r => r.ToRun()), Bullets, Math.Max(0, BoxWidth)), AnchorX, AnchorY,
                ToMatrix(Matrix));
        }
    }

    /// <summary>Characters in one style; what holds for the whole text is in <see cref="TextManifest"/>.</summary>
    private sealed class TextRunManifest
    {
        public int Length { get; set; }
        public string Font { get; set; } = "";
        public int Weight { get; set; } = 400;
        public int Width { get; set; } = 5;
        public bool Italic { get; set; }
        public float Size { get; set; } = 32;
        /// <summary>RRGGBBAA.</summary>
        public string? Color { get; set; }
        public float LetterSpacing { get; set; }

        public static TextRunManifest From(TextRun run) => new()
        {
            Length = run.Length,
            Font = run.Style.FontFamily,
            Weight = run.Style.Weight,
            Width = run.Style.Width,
            Italic = run.Style.Italic,
            Size = run.Style.Size,
            Color = run.Style.Color.ToHex(),
            LetterSpacing = run.Style.LetterSpacing
        };

        public TextRun ToRun() => new(Length, new TextStyle
        {
            FontFamily = Font,
            Weight = Weight,
            Width = Width,
            Italic = Italic,
            Size = Size,
            Color = TextColor.FromHex(Color),
            LetterSpacing = LetterSpacing
        });
    }

    /// <summary>The shape of a shape layer (the layer's image is its rendering).</summary>
    private sealed class ShapeManifest
    {
        /// <summary>"Line", "Rectangle" or "Ellipse".</summary>
        public string Kind { get; set; } = "";
        public double Width { get; set; }
        public double Height { get; set; }
        /// <summary>RRGGBBAA; the color is kept when it is not in use.</summary>
        public string? Fill { get; set; }
        public bool HasFill { get; set; }
        public string? Stroke { get; set; }
        public bool HasStroke { get; set; }
        public float StrokeWidth { get; set; } = 1;
        public float CornerRadius { get; set; }
        public bool AntiAlias { get; set; } = true;
        /// <summary>Anchor from the top-left pixel of the layer image.</summary>
        public double AnchorX { get; set; }
        public double AnchorY { get; set; }
        /// <summary>Rotation / stretch (A, B, C, D); absent when there is none.</summary>
        public double[]? Matrix { get; set; }
        /// <summary>The photo that fills the shape; absent for a plain shape.</summary>
        public PhotoManifest? Photo { get; set; }

        public static ShapeManifest From(LayerShape shape, IReadOnlyDictionary<Photo, string> photos)
        {
            var style = shape.Content.Style;
            return new ShapeManifest
            {
                Kind = shape.Content.Kind.ToString(),
                Width = shape.Content.Width,
                Height = shape.Content.Height,
                Fill = style.Fill.ToHex(),
                HasFill = style.HasFill,
                Stroke = style.Stroke.ToHex(),
                HasStroke = style.HasStroke,
                StrokeWidth = style.StrokeWidth,
                CornerRadius = style.CornerRadius,
                AntiAlias = style.AntiAlias,
                AnchorX = shape.AnchorX,
                AnchorY = shape.AnchorY,
                Matrix = FromMatrix(shape.Matrix),
                Photo = shape.Content.Photo is { } fill
                    ? new PhotoManifest { File = photos[fill.Photo], Zoom = fill.Zoom, CenterX = fill.CenterX, CenterY = fill.CenterY }
                    : null
            };
        }

        /// <summary>
        /// Null for a kind this build does not know, or a photo that cannot be read: the layer then stays as its image.
        /// </summary>
        public LayerShape? ToLayerShape(Func<string, Photo?> loadPhoto)
        {
            if (!Enum.TryParse<ShapeKind>(Kind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind)) return null;
            var style = new ShapeStyle
            {
                Fill = TextColor.FromHex(Fill),
                HasFill = HasFill,
                Stroke = TextColor.FromHex(Stroke),
                HasStroke = HasStroke,
                StrokeWidth = StrokeWidth,
                CornerRadius = CornerRadius,
                AntiAlias = AntiAlias
            };
            var content = new ShapeContent(kind, Width, Height, style.Sanitized());
            if (Photo is { } fill)
            {
                if (loadPhoto(fill.File) is not { } photo) return null;
                content = content with { Photo = new PhotoFill(photo, fill.Zoom, fill.CenterX, fill.CenterY).Sanitized() };
            }
            return new LayerShape(content, AnchorX, AnchorY, ToMatrix(Matrix));
        }
    }

    /// <summary>A photo and how it sits in its frame (see <see cref="PhotoFill"/>).</summary>
    private sealed class PhotoManifest
    {
        public string File { get; set; } = "";
        public double Zoom { get; set; } = 1;
        public double CenterX { get; set; } = 0.5;
        public double CenterY { get; set; } = 0.5;
    }

    private static double[]? FromMatrix(TextMatrix m) => m.IsIdentity ? null : [m.A, m.B, m.C, m.D];

    private static TextMatrix ToMatrix(double[]? values) =>
        values is { Length: 4 } m ? new TextMatrix(m[0], m[1], m[2], m[3]) : TextMatrix.Identity;

    private sealed class FilterManifest
    {
        /// <summary>"brightnessContrast", "hueSaturation" or "colorBalance".</summary>
        public string Type { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public int? Brightness { get; set; }
        public int? Contrast { get; set; }
        public int? Hue { get; set; }
        public int? Saturation { get; set; }
        public int? Value { get; set; }
        /// <summary>Color balance per range: cyan–red, magenta–green, yellow–blue.</summary>
        public int[]? Shadows { get; set; }
        public int[]? Midtones { get; set; }
        public int[]? Highlights { get; set; }
        public bool? PreserveLuminosity { get; set; }

        public static FilterManifest From(LayerFilter filter) => filter switch
        {
            BrightnessContrastFilter f => new() { Type = "brightnessContrast", Enabled = f.Enabled, Brightness = f.Brightness, Contrast = f.Contrast },
            HueSaturationFilter f => new() { Type = "hueSaturation", Enabled = f.Enabled, Hue = f.Hue, Saturation = f.Saturation, Value = f.Value },
            ColorBalanceFilter f => new()
            {
                Type = "colorBalance",
                Enabled = f.Enabled,
                Shadows = Shift(f.Shadows),
                Midtones = Shift(f.Midtones),
                Highlights = Shift(f.Highlights),
                PreserveLuminosity = f.PreserveLuminosity
            },
            _ => throw new NotSupportedException($"Cannot save filter {filter.GetType().Name}.")
        };

        public LayerFilter? ToFilter() => Type switch
        {
            "brightnessContrast" => new BrightnessContrastFilter(Brightness ?? 0, Contrast ?? 0, Enabled),
            "hueSaturation" => new HueSaturationFilter(Hue ?? 0, Saturation ?? 0, Value ?? 0, Enabled),
            "colorBalance" => new ColorBalanceFilter(Shift(Shadows), Shift(Midtones), Shift(Highlights), PreserveLuminosity ?? true, Enabled),
            _ => null
        };

        private static int[] Shift(ToneShift shift) => [shift.CyanRed, shift.MagentaGreen, shift.YellowBlue];

        private static ToneShift Shift(int[]? values) =>
            values is { Length: 3 } ? new ToneShift(values[0], values[1], values[2]) : default;
    }

    private sealed class LayerManifest
    {
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public float Opacity { get; set; } = 1f;
        public string? BlendMode { get; set; }
        public int OffsetX { get; set; }
        public int OffsetY { get; set; }
        public string File { get; set; } = "";
        public string? Mask { get; set; }
    }
}
