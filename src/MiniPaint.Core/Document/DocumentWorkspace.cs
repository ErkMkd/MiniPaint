using MiniPaint.Core.Clipboard;
using MiniPaint.Core.ColorMode;
using MiniPaint.Core.Composition;
using MiniPaint.Core.Filters;
using MiniPaint.Core.History;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Project;
using MiniPaint.Core.Selection;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Transform;
using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Document;

/// <summary>
/// One open document tab: document + selection + view transform + history + composite cache.
/// </summary>
public sealed class DocumentWorkspace : IDisposable
{
    private PixelBuffer? _compositeCache;
    private bool _compositeDirty = true;
    private bool _disposed;

    /// <summary>Source layer when Free Transform is lifting a selection (float is not in Layers).</summary>
    private Layer? _selectionTransformSource;
    private PixelBuffer? _selectionTransformBefore;
    private SelectionSnapshot? _selectionBeforeTransform;
    /// <summary>Selection coverage as an RGBA buffer, baked with the float so the marquee follows it.</summary>
    private PixelBuffer? _selectionTransformMask;

    /// <summary>Text edit in progress: the pending "Add Text" step of a new layer, or an existing layer as it was.</summary>
    private InsertNodeCommand? _newTextLayer;
    private LayerContent? _textBefore;
    private bool _dirtyBeforeText;

    /// <summary>
    /// A shape being drawn or dragged: the pending step that adds it, or (existing layer) its content before.
    /// </summary>
    private sealed record ShapeEdit(Layer Layer, InsertNodeCommand? Insert, LayerContent? Before, bool WasDirty);

    private ShapeEdit? _shapeEdit;

    /// <summary>Style changes, or moves with the arrow keys, closer together than this are one undo step.</summary>
    private const int StyleStepMilliseconds = 1000;
    private LayerContentCommand? _lastStyleStep;
    private long _lastStyleTime;
    private MoveLayersCommand? _lastNudge;
    private long _lastNudgeTime;

    public PaintDocument Document { get; }
    public SelectionState Selection { get; } = new();
    public HistoryStack History { get; } = new();
    public FreeTransformSession? ActiveTransform { get; private set; }
    public bool IsTransforming => ActiveTransform is not null;

    /// <summary>True when Free Transform is operating on lifted selection pixels (not the whole layer).</summary>
    public bool IsSelectionTransform => _selectionTransformSource is not null;

    public SelectionEditSession? ActiveSelectionEdit { get; private set; }
    public bool IsEditingSelection => ActiveSelectionEdit is not null;

    /// <summary>The text layer being typed in, if any. Any other change to the document ends it first.</summary>
    public TextEditSession? ActiveTextEdit { get; private set; }
    public bool IsEditingText => ActiveTextEdit is not null;

    /// <summary>A shape is being drawn or dragged with the Shape tool.</summary>
    public bool IsEditingShape => _shapeEdit is not null;

    public double Zoom { get; private set; } = 1.0;
    public double PanX { get; set; }
    public double PanY { get; set; }

    public string TabTitle => Document.IsDirty ? Document.Name + "*" : Document.Name;

    /// <summary>Incremented each time <see cref="GetComposite"/> recomputes the image (the canvas re-uploads only then).</summary>
    public int CompositeVersion { get; private set; }

    public event Action? Changed;

    public DocumentWorkspace(PaintDocument document)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        History.Changed += OnHistoryChanged;
        History.Changing += CommitTextEdit;
    }

    private void OnHistoryChanged()
    {
        // Selection-only steps leave pixels alone: no recomposite, document stays saved.
        if (History.LastAffected is GuidesCommand)
            Document.IsDirty = true; // saved with the project, but not in the image
        if (History.LastAffected is SelectionCommand or GuidesCommand)
            Changed?.Invoke();
        else
            NotifyChanged();
    }

    public void NotifyChanged()
    {
        _compositeDirty = true;
        Document.IsDirty = true;
        Changed?.Invoke();
    }

    public void MarkSaved()
    {
        Document.IsDirty = false;
        Changed?.Invoke();
    }

    public PixelBuffer GetComposite()
    {
        if (_compositeCache is null ||
            _compositeCache.Width != Document.Width ||
            _compositeCache.Height != Document.Height)
        {
            _compositeCache?.Dispose();
            _compositeCache = new PixelBuffer(Document.Width, Document.Height);
            _compositeDirty = true;
        }

        if (_compositeDirty)
        {
            CompositionEngine.CompositeInto(Document, _compositeCache);
            // Selection Free Transform floats above the document (hole already cut in source).
            if (IsSelectionTransform && ActiveTransform is { Layer: { } floatLayer })
            {
                PixelOps.BlendLayer(
                    _compositeCache,
                    floatLayer.Pixels,
                    floatLayer.OffsetX,
                    floatLayer.OffsetY,
                    floatLayer.Opacity,
                    floatLayer.BlendMode);
            }
            if (Document.ColorSettings.Mode != ColorModeKind.Rgba)
                ColorModePipeline.ApplyInPlace(_compositeCache, Document.ColorSettings);
            _compositeDirty = false;
            CompositeVersion++;
        }

        return _compositeCache;
    }

    public void InvalidateComposite() => _compositeDirty = true;

    public void SetZoomAt(double newZoom, double cursorScreenX, double cursorScreenY)
    {
        newZoom = Math.Clamp(newZoom, 0.05, 64.0);
        var (panX, panY) = PixelOps.ZoomAtCursor(Zoom, newZoom, cursorScreenX, cursorScreenY, PanX, PanY);
        Zoom = newZoom;
        PanX = panX;
        PanY = panY;
        Changed?.Invoke();
    }

    public void SetZoomAbsolute(double zoom)
    {
        Zoom = Math.Clamp(zoom, 0.05, 64.0);
        Changed?.Invoke();
    }

    public void FitToWindow(double viewportWidth, double viewportHeight, double margin = 16)
    {
        if (viewportWidth <= 0 || viewportHeight <= 0) return;
        double availW = Math.Max(1, viewportWidth - margin * 2);
        double availH = Math.Max(1, viewportHeight - margin * 2);
        double zx = availW / Document.Width;
        double zy = availH / Document.Height;
        Zoom = Math.Clamp(Math.Min(zx, zy), 0.05, 64.0);
        PanX = (viewportWidth - Document.Width * Zoom) / 2.0;
        PanY = (viewportHeight - Document.Height * Zoom) / 2.0;
        Changed?.Invoke();
    }

    public void Zoom100(double viewportWidth, double viewportHeight)
    {
        Zoom = 1.0;
        PanX = (viewportWidth - Document.Width) / 2.0;
        PanY = (viewportHeight - Document.Height) / 2.0;
        Changed?.Invoke();
    }

    public (int x, int y) ScreenToDocument(double screenX, double screenY) =>
        PixelOps.ScreenToDocument(screenX, screenY, PanX, PanY, Zoom);

    public void Copy(ImageClipboard clipboard)
    {
        var pixels = SelectionOps.CopyFromActiveLayer(Document, Selection);
        if (pixels is null) return;
        clipboard.Set(pixels, Selection.X, Selection.Y);
    }

    public void Cut(ImageClipboard clipboard)
    {
        var layer = Document.ActiveLayer;
        if (layer is null || layer.IsDrawn || !Selection.HasSelection) return;

        var before = layer.Pixels.Clone();
        var pixels = SelectionOps.CutFromActiveLayer(Document, Selection);
        if (pixels is null)
        {
            before.Dispose();
            return;
        }

        clipboard.Set(pixels, Selection.X, Selection.Y);
        var after = layer.Pixels.Clone();
        History.Record(new LayerPixelsCommand("Cut", layer, before, after, NotifyChanged));
        NotifyChanged();
    }

    /// <summary>
    /// Put <paramref name="node"/> just above <paramref name="below"/> (in the same group) and make
    /// it active, as one undo step named <paramref name="name"/>. False when <paramref name="below"/>
    /// is no longer in the document or a transform is in progress.
    /// </summary>
    public bool InsertNodeAbove(LayerNode below, LayerNode node, string name)
    {
        ArgumentNullException.ThrowIfNull(below);
        ArgumentNullException.ThrowIfNull(node);
        CommitTextEdit();
        if (IsTransforming || !IsInDocument(below)) return false;
        var (parent, index) = Document.PositionOf(below);
        History.Execute(new InsertNodeCommand(name, Document, node, parent, index + 1, NotifyChanged));
        return true;
    }

    // --- Layer stack: groups and order ---

    /// <summary>A new empty layer above the active layer, or on top inside the active group.</summary>
    public Layer AddLayerAboveActive(string name)
    {
        var layer = new Layer(name, Document.Width, Document.Height);
        AddAtActive(layer, "Add Layer");
        return layer;
    }

    /// <summary>A new empty group above the active layer, or on top inside the active group.</summary>
    public LayerGroup AddGroupAboveActive(string name)
    {
        var group = new LayerGroup(name);
        AddAtActive(group, "New Group");
        return group;
    }

    private void AddAtActive(LayerNode node, string name)
    {
        CommitTextEdit();
        History.Execute(InsertAtActive(node, name));
    }

    private InsertNodeCommand InsertAtActive(LayerNode node, string name)
    {
        var (parent, index) = Document.ActiveNode switch
        {
            LayerGroup group => (group, group.Children.Count),
            { } active => (Document.PositionOf(active).Parent, Document.PositionOf(active).Index + 1),
            null => (Document.Root, Document.Root.Children.Count)
        };
        return new InsertNodeCommand(name, Document, node, parent, index, NotifyChanged);
    }

    /// <summary>Layer → Group Layer: put <paramref name="node"/> into a new group at its place (one undo step).</summary>
    public LayerGroup? GroupNode(LayerNode node, string groupName)
    {
        CommitTextEdit();
        if (IsTransforming || !IsInDocument(node)) return null;
        var (parent, index) = Document.PositionOf(node);
        var group = new LayerGroup(groupName);
        var insert = new InsertNodeCommand("Group Layer", Document, group, parent, index + 1);
        insert.Execute();
        var move = new MoveNodeCommand("Group Layer", Document, node, group, 0);
        move.Execute();
        History.Record(new CompoundCommand("Group Layer", insert, move)); // the group is active
        return group;
    }

    /// <summary>Layer → Ungroup: the group's content takes its place, the group goes (one undo step).</summary>
    public bool Ungroup(LayerGroup group)
    {
        CommitTextEdit();
        if (IsTransforming || !IsInDocument(group)) return false;
        var (parent, index) = Document.PositionOf(group);
        var steps = new List<IEditCommand>();
        var children = group.Children.ToList();
        for (int i = 0; i < children.Count; i++)
        {
            var move = new MoveNodeCommand("Ungroup", Document, children[i], parent, index + i);
            move.Execute();
            steps.Add(move);
        }
        var delete = new DeleteNodeCommand(Document, group);
        delete.Execute();
        steps.Add(delete);
        if (children.Count > 0)
            Document.ActiveLayerId = children[^1].Id;
        History.Record(new CompoundCommand("Ungroup", steps.ToArray()));
        return true;
    }

    /// <summary>Move Up / Move Down through the stack, in and out of open groups. False at the end.</summary>
    public bool MoveNode(LayerNode node, bool up)
    {
        CommitTextEdit();
        if (IsTransforming || !IsInDocument(node)) return false;
        if ((up ? Document.StepUp(node) : Document.StepDown(node)) is not { } target) return false;
        History.Execute(new MoveNodeCommand(up ? "Move Layer Up" : "Move Layer Down", Document, node, target.Parent, target.Index, NotifyChanged));
        return true;
    }

    /// <summary>Delete a layer or a group with its content. False for the document's last layer.</summary>
    public bool DeleteNode(LayerNode node)
    {
        CommitTextEdit();
        if (IsTransforming || !IsInDocument(node)) return false;
        int inside = node.SelfAndDescendants().OfType<Layer>().Count();
        if (inside > 0 && inside >= Document.Layers.Count) return false;
        History.Execute(new DeleteNodeCommand(Document, node, NotifyChanged));
        return true;
    }

    /// <summary>A copy (with its content) just above the entry, made active.</summary>
    public LayerNode? DuplicateNode(LayerNode node)
    {
        CommitTextEdit();
        if (IsTransforming || !IsInDocument(node)) return null;
        var copy = node.CloneNode();
        InsertNodeAbove(node, copy, node is LayerGroup ? "Duplicate Group" : "Duplicate Layer");
        return copy;
    }

    // --- Filters ---

    /// <summary>Replace the filters of an entry, as one undo step named <paramref name="name"/>.</summary>
    public void SetFilters(LayerNode node, IReadOnlyList<LayerFilter> filters, string name)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(filters);
        History.Execute(new NodeFiltersCommand(name, node, node.Filters, filters, NotifyChanged));
    }

    /// <summary>Show other filters on an entry without recording anything (filter dialog preview).</summary>
    public void PreviewFilters(LayerNode node, IReadOnlyList<LayerFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(filters);
        node.Filters = filters;
        InvalidateComposite();
        Changed?.Invoke();
    }

    private bool IsInDocument(LayerNode node) =>
        node.Parent is not null && Document.Root.Contains(node);

    // --- Layer masks ---

    /// <summary>The mask brush stroke in progress on the active layer, if any.</summary>
    public MaskStroke? ActiveMaskStroke { get; private set; }

    /// <summary>
    /// Layer → Add Layer Mask on the active layer: shows the selection when there is one, else
    /// everything. False when there is no layer, it already has a mask, or a transform runs.
    /// </summary>
    public bool AddLayerMask()
    {
        CommitTextEdit();
        var layer = Document.ActiveLayer;
        if (layer is null || layer.HasMask || IsTransforming) return false;
        var mask = Selection.HasSelection
            ? LayerMask.FromSelection(Selection, layer)
            : LayerMask.Filled(layer.Pixels.Width, layer.Pixels.Height, LayerMask.Reveal);
        History.Execute(new LayerMaskCommand("Add Layer Mask", layer, null, mask, NotifyChanged));
        return true;
    }

    /// <summary>Layer → Delete Layer Mask: the layer shows whole again.</summary>
    public bool DeleteLayerMask()
    {
        CommitTextEdit();
        var layer = Document.ActiveLayer;
        if (layer?.Mask is not { } mask || IsTransforming) return false;
        History.Execute(new LayerMaskCommand("Delete Layer Mask", layer, (byte[])mask.Clone(), null, NotifyChanged));
        return true;
    }

    /// <summary>
    /// Layer → Apply Layer Mask: bake it into the layer's transparency, then remove it. Not for a
    /// text layer: its pixels are drawn from the text.
    /// </summary>
    public bool ApplyLayerMask()
    {
        CommitTextEdit();
        var layer = Document.ActiveLayer;
        if (layer?.Mask is not { } mask || layer.IsDrawn || IsTransforming) return false;
        var before = layer.Pixels.Clone();
        var after = layer.Pixels.Clone();
        LayerMask.ApplyTo(after, mask);
        History.Execute(new CompoundCommand(
            "Apply Layer Mask",
            new LayerMaskCommand("Apply Layer Mask", layer, (byte[])mask.Clone(), null),
            new LayerPixelsCommand("Apply Layer Mask", layer, before, after, NotifyChanged)));
        return true;
    }

    /// <summary>Start a mask brush stroke on the active layer (a mask is added when it has none).</summary>
    public bool BeginMaskStroke(MaskBrushOptions options)
    {
        CommitTextEdit();
        var layer = Document.ActiveLayer;
        if (layer is null || IsTransforming || ActiveMaskStroke is not null) return false;
        if (IsEditingSelection)
            CommitSelectionEdit();
        ActiveMaskStroke = new MaskStroke(layer, options);
        return true;
    }

    /// <summary>Paint the stroke on to document point x, y.</summary>
    public void ContinueMaskStroke(double docX, double docY)
    {
        if (ActiveMaskStroke is null) return;
        if (ActiveMaskStroke.LineTo(docX, docY))
            NotifyChanged();
    }

    /// <summary>End the stroke: one undo step (none when it painted nothing).</summary>
    public void EndMaskStroke()
    {
        var stroke = ActiveMaskStroke;
        if (stroke is null) return;
        ActiveMaskStroke = null;
        if (stroke.Finish(NotifyChanged) is { } command)
            History.Record(command);
        else
            NotifyChanged();
    }

    // --- Text layers ---

    /// <summary>The topmost visible text layer whose text block holds a document point.</summary>
    public Layer? TextLayerAt(double docX, double docY)
    {
        for (int i = Document.Layers.Count - 1; i >= 0; i--)
        {
            var layer = Document.Layers[i];
            if (layer.Text is not { } text || !IsShown(layer)) continue;
            var (x, y) = text.Matrix.Unmap(docX - layer.OffsetX - text.AnchorX, docY - layer.OffsetY - text.AnchorY);
            var frame = TextLayout.Create(text.Content).Frame;
            if (x >= frame.Left && x <= frame.Right && y >= frame.Top && y <= frame.Bottom)
                return layer;
        }
        return null;
    }

    /// <summary>Visible, as are all the groups around it.</summary>
    public static bool IsShown(LayerNode node)
    {
        for (LayerNode? n = node; n is not null; n = n.Parent)
        {
            if (!n.IsVisible) return false;
        }
        return true;
    }

    /// <summary>
    /// Start typing a new text layer above the active one, anchored at a document point
    /// (<paramref name="boxWidth"/> 0 = no wrapping). It is added for good, as one undo step, when the
    /// edit is committed with some text.
    /// </summary>
    public void BeginNewText(TextStyle style, double x, double y, float boxWidth)
    {
        ArgumentNullException.ThrowIfNull(style);
        CommitTextEdit();
        if (IsTransforming) return;
        if (IsEditingSelection)
            CommitSelectionEdit();

        var layer = new Layer("Text", 1, 1);
        var session = new TextEditSession(layer, new TextContent("", style.Sanitized(), boxWidth), x, y, TextMatrix.Identity, OnTextEdited, OnDrawingFailed);
        Reveal(Document.ActiveNode);
        _dirtyBeforeText = Document.IsDirty;
        _newTextLayer = InsertAtActive(layer, "Add Text");
        ActiveTextEdit = session;
        _newTextLayer.Execute();
        session.Render();
    }

    /// <summary>Edit the text of a text layer, which becomes the active layer. False for another layer.</summary>
    public bool BeginTextEdit(Layer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        CommitTextEdit();
        if (layer.Text is not { } text || IsTransforming || !IsInDocument(layer)) return false;
        if (IsEditingSelection)
            CommitSelectionEdit();

        var session = new TextEditSession(layer, text.Content,
            layer.OffsetX + text.AnchorX, layer.OffsetY + text.AnchorY, text.Matrix, OnTextEdited, OnDrawingFailed);
        Reveal(layer.Parent);
        _dirtyBeforeText = Document.IsDirty;
        _textBefore = LayerContent.Capture(layer);
        Document.ActiveLayerId = layer.Id;
        ActiveTextEdit = session;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Open the groups around an entry (and the entry itself): what is being edited shows in the layers panel.</summary>
    private static void Reveal(LayerNode? node)
    {
        for (; node is not null; node = node.Parent)
        {
            if (node is LayerGroup group)
                group.IsExpanded = true;
        }
    }

    /// <summary>
    /// A change of a text or shape could not be drawn (unusable font, not enough memory). It stays as it
    /// was before that change. Without a handler the exception goes on to the caller.
    /// </summary>
    public event Action<Exception>? DrawingFailed;

    private bool OnDrawingFailed(Exception exception)
    {
        if (DrawingFailed is not { } handler) return false;
        handler(exception);
        return true;
    }

    private void OnTextEdited()
    {
        if (ActiveTextEdit is { } session)
            _textBefore?.RefitMaskInto(session.Layer);
        InvalidateComposite();
        Changed?.Invoke();
    }

    /// <summary>
    /// End the text edit and keep it, as one undo step (none when the text is as before). A new text
    /// left empty is dropped; an existing one that was emptied is deleted (or kept as it was when it is
    /// the only layer). A shape being dragged is kept too: call this before any other change.
    /// </summary>
    public void CommitTextEdit()
    {
        EndShapeEdit();
        if (ActiveTextEdit is not { } session) return;
        if (_newTextLayer is null && !session.IsModified)
        {
            // Also after changes that were undone: they drew the text again, which is not the same
            // image when its font is missing.
            CancelTextEdit();
            return;
        }
        var layer = session.Layer;
        bool empty = string.IsNullOrWhiteSpace(session.Text);
        if (empty && (_newTextLayer is not null || Document.Layers.Count == 1))
        {
            CancelTextEdit();
            return;
        }

        var insert = _newTextLayer;
        var before = _textBefore;
        ClearTextEdit();

        if (insert is not null)
        {
            layer.Name = LayerText.NameFor(session.Content);
            History.Record(insert);
        }
        else if (empty)
        {
            before!.RestoreInto(layer);
            History.Execute(new DeleteNodeCommand(Document, layer, NotifyChanged));
        }
        else
        {
            if (LayerText.IsAutoName(layer.Name, session.InitialContent))
                layer.Name = LayerText.NameFor(session.Content);
            History.Record(new LayerContentCommand("Edit Text", layer, before!, LayerContent.Capture(layer), NotifyChanged));
        }
    }

    /// <summary>End the text edit and put everything back as it was before it.</summary>
    public void CancelTextEdit()
    {
        if (ActiveTextEdit is not { } session) return;
        var insert = _newTextLayer;
        var before = _textBefore;
        bool dirty = _dirtyBeforeText;
        ClearTextEdit();

        if (insert is not null)
        {
            insert.Undo();
            session.Layer.Dispose();
        }
        else
        {
            before!.RestoreInto(session.Layer);
        }
        InvalidateComposite();
        Document.IsDirty = dirty;
        Changed?.Invoke();
    }

    private void ClearTextEdit()
    {
        ActiveTextEdit = null;
        _newTextLayer = null;
        _textBefore = null;
    }

    /// <summary>
    /// Restyle a text layer: what is selected in the edit in progress (see <see cref="TextEditSession.SetStyle"/>),
    /// else the whole text as one undo step.
    /// </summary>
    public void SetTextStyle(Layer layer, Func<TextStyle, TextStyle> change)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(change);
        if (ActiveTextEdit is { } session && ReferenceEquals(session.Layer, layer))
            session.SetStyle(change);
        else
            ChangeText(layer, "Text Style", t => t.WithStyle(0, t.Text.Length, change));
    }

    /// <summary>Give the selected paragraphs of the edit in progress, else all paragraphs, a bullet or none ("").</summary>
    public void SetTextBullet(Layer layer, string bullet)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (ActiveTextEdit is { } session && ReferenceEquals(session.Layer, layer))
            session.SetBullet(bullet);
        else
            ChangeText(layer, "Bullets", t => t.WithBullet(0, t.Text.Length, bullet));
    }

    private void ChangeText(Layer layer, string name, Func<TextContent, TextContent> change)
    {
        if (layer.Text is not { } text || IsTransforming) return;
        var content = change(text.Content);
        if (content != text.Content)
            Restyle(layer, name, () => layer.SetText(content, layer.OffsetX + text.AnchorX, layer.OffsetY + text.AnchorY, text.Matrix));
    }

    /// <summary>
    /// Change how a text or shape layer is drawn, as one undo step. Quick successive changes (dragging in
    /// the color picker) count as one step.
    /// </summary>
    private void Restyle(Layer layer, string name, Action draw)
    {
        long now = Environment.TickCount64;
        var step = History.Latest as LayerContentCommand;
        bool extend = step is not null && ReferenceEquals(step, _lastStyleStep) && ReferenceEquals(step.Layer, layer) &&
                      step.Name == name &&
                      !History.CanRedo && now - _lastStyleTime < StyleStepMilliseconds;
        var before = extend ? null : LayerContent.Capture(layer);
        try
        {
            draw();
            (before ?? step!.Before).RefitMaskInto(layer);
        }
        catch (Exception ex) when (OnDrawingFailed(ex))
        {
            return;
        }
        var after = LayerContent.Capture(layer);
        if (extend)
        {
            step!.Extend(after);
            NotifyChanged();
        }
        else
        {
            _lastStyleStep = new LayerContentCommand(name, layer, before!, after, NotifyChanged);
            History.Record(_lastStyleStep);
        }
        _lastStyleTime = now;
    }

    // --- Shape layers ---

    /// <summary>
    /// The topmost visible shape layer painted at a document point, or within <paramref name="tolerance"/> of it.
    /// </summary>
    /// <param name="photos">Look for photos instead of plain shapes.</param>
    public Layer? ShapeLayerAt(double docX, double docY, double tolerance, bool photos = false)
    {
        for (int i = Document.Layers.Count - 1; i >= 0; i--)
        {
            var layer = Document.Layers[i];
            if (layer.IsPhoto == photos && IsShown(layer) && PlacedShape.Of(layer)?.IsHit(docX, docY, tolerance) == true)
                return layer;
        }
        return null;
    }

    /// <summary>Make a layer or group the active one, and show it in the layers panel.</summary>
    public void SelectLayer(LayerNode layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        CommitTextEdit();
        if (!IsInDocument(layer)) return;
        Reveal(layer.Parent);
        Document.ActiveLayerId = layer.Id;
        Changed?.Invoke();
    }

    /// <summary>
    /// Start drawing a new shape layer above the active one. It follows <see cref="UpdateShape"/>, and is
    /// added for good, as one undo step, by <see cref="EndShapeEdit"/>.
    /// </summary>
    public void BeginNewShape(PlacedShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        CommitTextEdit();
        if (IsTransforming) return;
        if (IsEditingSelection)
            CommitSelectionEdit();

        var layer = new Layer(NextName(shape.Content.Kind.ToString()), 1, 1);
        layer.SetShape(shape);
        Reveal(Document.ActiveNode);
        bool dirty = Document.IsDirty;
        var insert = InsertAtActive(layer, "Add " + shape.Content.Kind);
        _shapeEdit = new ShapeEdit(layer, insert, Before: null, dirty);
        insert.Execute();
    }

    /// <summary>Start changing (dragging) the shape of a shape layer. False for another layer.</summary>
    public bool BeginShapeEdit(Layer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        CommitTextEdit();
        if (!layer.IsShape || IsTransforming || !IsInDocument(layer)) return false;
        if (IsEditingSelection)
            CommitSelectionEdit();
        SelectLayer(layer);
        _shapeEdit = new ShapeEdit(layer, Insert: null, LayerContent.Capture(layer), Document.IsDirty);
        return true;
    }

    /// <summary>The shape under the pointer changed. Ignored once the edit ended (by an undo, for one).</summary>
    public void UpdateShape(PlacedShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (_shapeEdit is not { } edit || PlacedShape.Of(edit.Layer) == shape) return;
        edit.Layer.SetShape(shape);
        edit.Before?.RefitMaskInto(edit.Layer);
        InvalidateComposite();
        Changed?.Invoke();
    }

    /// <summary>Keep the shape as it is now, as one undo step (none when nothing changed or was drawn).</summary>
    public void EndShapeEdit()
    {
        if (_shapeEdit is not { } edit) return;
        if (edit.Before?.Shows(edit.Layer) == true)
        {
            // Only a click, or back where it was: nothing to draw again.
            _shapeEdit = null;
            Document.IsDirty = edit.WasDirty;
            Changed?.Invoke();
            return;
        }
        if (edit.Layer.Shape!.Content.IsEmpty)
        {
            CancelShapeEdit();
            return;
        }
        _shapeEdit = null;
        History.Record((IEditCommand?)edit.Insert ??
            new LayerContentCommand("Edit Shape", edit.Layer, edit.Before!, LayerContent.Capture(edit.Layer), NotifyChanged));
    }

    /// <summary>Put everything back as it was before the shape was drawn or dragged.</summary>
    public void CancelShapeEdit()
    {
        if (_shapeEdit is not { } edit) return;
        _shapeEdit = null;
        if (edit.Insert is { } insert)
        {
            insert.Undo();
            edit.Layer.Dispose();
        }
        else
        {
            edit.Before!.RestoreInto(edit.Layer);
        }
        InvalidateComposite();
        Document.IsDirty = edit.WasDirty;
        Changed?.Invoke();
    }

    /// <summary>Restyle a shape layer, as one undo step.</summary>
    public void SetShapeStyle(Layer layer, ShapeStyle style)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(style);
        ChangeShape(layer, "Shape Style", s => s with { Content = s.Content with { Style = style.Sanitized() } });
    }

    /// <summary>
    /// Change a shape layer at once, as one undo step; quick successive changes of the same
    /// <paramref name="name"/> (a slider being dragged) count as one.
    /// </summary>
    public void ChangeShape(Layer layer, string name, Func<PlacedShape, PlacedShape> change)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(change);
        EndShapeEdit();
        if (PlacedShape.Of(layer) is not { } shape || IsTransforming) return;
        var changed = change(shape);
        if (changed != shape)
            Restyle(layer, name, () => layer.SetShape(changed));
    }

    /// <summary>"Line 1", "Rectangle 2": the first number not in use.</summary>
    private string NextName(string kind)
    {
        var names = Document.AllNodes.Select(n => n.Name).ToHashSet();
        for (int i = 1; ; i++)
        {
            if (!names.Contains($"{kind} {i}")) return $"{kind} {i}";
        }
    }

    // --- Photos (shape layers filled with an image) ---

    /// <summary>
    /// Put a photo in the middle of the page, on a new layer above the active one: whole, at its own size,
    /// or smaller when it would go past half the page. Null during a transform.
    /// </summary>
    public Layer? PlacePhoto(Photo photo, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(photo);
        CommitTextEdit();
        if (IsTransforming) return null;
        if (IsEditingSelection)
            CommitSelectionEdit();

        double scale = Math.Min(1, Math.Min(Document.Width / 2.0 / photo.Width, Document.Height / 2.0 / photo.Height));
        double width = Math.Max(1, Math.Round(photo.Width * scale)), height = Math.Max(1, Math.Round(photo.Height * scale));
        var style = new ShapeStyle { StrokeWidth = (float)(Document.Dpi / PrintSize.PointsPerInch) }; // 1 point, once the outline is on
        var frame = new ShapeContent(ShapeKind.Rectangle, width, height, style.Sanitized()) { Photo = new PhotoFill(photo) };
        var layer = new Layer(string.IsNullOrWhiteSpace(name) ? NextName("Photo") : name, 1, 1);
        try
        {
            layer.SetShape(new PlacedShape(
                frame, Math.Floor((Document.Width - width) / 2), Math.Floor((Document.Height - height) / 2), TextMatrix.Identity));
        }
        catch
        {
            layer.Dispose();
            throw;
        }
        Reveal(Document.ActiveNode);
        AddAtActive(layer, "Place Photo");
        return layer;
    }

    /// <summary>Another photo in the frame of a photo layer: as much of it as fits.</summary>
    public void ReplacePhoto(Layer layer, Photo photo)
    {
        ArgumentNullException.ThrowIfNull(photo);
        ChangeShape(layer, "Replace Photo", s => s with { Content = s.Content with { Photo = new PhotoFill(photo) } });
    }

    /// <summary>Change how the photo of a photo layer sits in its frame.</summary>
    public void SetPhotoFill(Layer layer, Func<PhotoFill, PhotoFill> change) => ChangeShape(layer, "Reframe Photo", s =>
        s.Content.Photo is { } photo ? s with { Content = s.Content with { Photo = change(photo).Sanitized() } } : s);

    /// <summary>Give the frame of a photo layer another form, or show the photo whole again.</summary>
    public void SetPhotoFrame(Layer layer, PhotoFrame frame) => ChangeShape(layer, "Photo Frame", s =>
        s.Content.Photo is not { } fill ? s : frame switch
        {
            PhotoFrame.Square => s.WithProportions(ShapeKind.Rectangle, 1),
            PhotoFrame.Circle => s.WithProportions(ShapeKind.Ellipse, 1),
            _ => (s with { Content = s.Content with { Photo = new PhotoFill(fill.Photo) } })
                .WithProportions(ShapeKind.Rectangle, (double)fill.Photo.Width / fill.Photo.Height)
        });

    // --- Guides, alignment, moves ---

    /// <summary>Replace the guides, as one undo step (none when they are the same).</summary>
    public void SetGuides(IEnumerable<Guide> guides, string name)
    {
        ArgumentNullException.ThrowIfNull(guides);
        var list = guides.Distinct().ToList();
        if (!list.ToHashSet().SetEquals(Document.Guides))
            History.Execute(new GuidesCommand(Document, list, name));
    }

    /// <summary>
    /// Line up the active layer or group with a side or the middle of the selection, or of the page when
    /// nothing is selected. False when it shows nothing, or cannot be moved now.
    /// </summary>
    public bool Align(AlignEdge edge)
    {
        CommitTextEdit();
        if (IsTransforming || Document.ActiveNode is not { } node || DocBox.Of(node) is not { } box) return false;
        var to = Selection.HasSelection
            ? new DocBox(Selection.X, Selection.Y, Selection.X + Selection.Width, Selection.Y + Selection.Height)
            : new DocBox(0, 0, Document.Width, Document.Height);
        double dx = edge switch
        {
            AlignEdge.Left => to.Left - box.Left,
            AlignEdge.CenterX => to.CenterX - box.CenterX,
            AlignEdge.Right => to.Right - box.Right,
            _ => 0
        };
        double dy = edge switch
        {
            AlignEdge.Top => to.Top - box.Top,
            AlignEdge.CenterY => to.CenterY - box.CenterY,
            AlignEdge.Bottom => to.Bottom - box.Bottom,
            _ => 0
        };
        var move = new MoveLayersCommand(node, "Align");
        move.MoveTo((int)Math.Floor(dx + 0.5), (int)Math.Floor(dy + 0.5));
        if ((move.Dx, move.Dy) != (0, 0))
            History.Record(move);
        return true;
    }

    /// <summary>
    /// Move the active layer or group by a few pixels (arrow keys). Quick successive moves are one undo step.
    /// </summary>
    public bool Nudge(int dx, int dy)
    {
        CommitTextEdit();
        if (IsTransforming || IsEditingSelection || Document.ActiveNode is not { } node) return false;
        long now = Environment.TickCount64;
        if (_lastNudge is { } last && ReferenceEquals(History.Latest, last) && ReferenceEquals(last.Node, node) &&
            !History.CanRedo && now - _lastNudgeTime < StyleStepMilliseconds)
        {
            last.MoveTo(last.Dx + dx, last.Dy + dy);
            NotifyChanged();
        }
        else
        {
            _lastNudge = new MoveLayersCommand(node, "Move Layer");
            _lastNudge.MoveTo(dx, dy);
            History.Record(_lastNudge);
        }
        _lastNudgeTime = now;
        return true;
    }

    /// <summary>Layer → Rasterize Layer: the active text or shape layer becomes ordinary pixels.</summary>
    public bool RasterizeLayer()
    {
        CommitTextEdit();
        var layer = Document.ActiveLayer;
        if (layer is null || !layer.IsDrawn || IsTransforming) return false;
        var before = LayerContent.Capture(layer);
        layer.RestoreDrawing(null);
        History.Record(new LayerContentCommand("Rasterize Layer", layer, before, LayerContent.Capture(layer), NotifyChanged));
        return true;
    }

    public Layer? Paste(ImageClipboard clipboard, int? atX = null, int? atY = null)
    {
        CommitTextEdit();
        var clone = clipboard.PeekClone();
        if (clone is null) return null;

        int x = atX ?? clipboard.OriginX;
        int y = atY ?? clipboard.OriginY;
        var cmd = PasteLayerCommand.CreatePending(
            Document, $"Pasted {Document.Layers.Count + 1}", clone, x, y, NotifyChanged);
        History.Execute(cmd);
        return cmd.LastLayer;
    }

    public void SelectAll()
    {
        var before = Selection.Capture();
        Selection.SelectAll(Document.Width, Document.Height);
        RecordSelectionChange("Select All", before);
    }

    public void Deselect()
    {
        if (IsTransforming) return;
        if (IsEditingSelection)
            CancelSelectionEdit();
        var before = Selection.Capture();
        Selection.Clear();
        RecordSelectionChange("Deselect", before);
    }

    public void InvertSelection()
    {
        if (IsTransforming || !Selection.HasSelection) return;
        if (IsEditingSelection)
            CancelSelectionEdit();
        var before = Selection.Capture();
        Selection.Invert(Document.Width, Document.Height);
        RecordSelectionChange("Inverse", before);
    }

    /// <summary>
    /// Magic Wand click at a document pixel, combined with the current selection (one undo step).
    /// </summary>
    public void MagicWandSelect(int docX, int docY, MagicWandOptions options, SelectionCombineMode mode)
    {
        if (IsTransforming) return;
        if ((uint)docX >= (uint)Document.Width || (uint)docY >= (uint)Document.Height) return;
        if (IsEditingSelection)
            CancelSelectionEdit();

        SelectionState picked;
        if (options.SampleVisibleImage)
        {
            picked = MagicWand.Select(GetComposite(), docX, docY, options);
        }
        else
        {
            var layer = Document.ActiveLayer;
            if (layer is null) return;
            using var layerOnCanvas = PixelOps.ExtractRegion(
                layer.Pixels, layer.OffsetX, layer.OffsetY, 0, 0, Document.Width, Document.Height);
            picked = MagicWand.Select(layerOnCanvas, docX, docY, options);
        }

        ApplySelection(picked, mode, "Magic Wand");
    }

    /// <summary>
    /// Select → Color Range on the visible image, combined with the current selection (one undo step).
    /// </summary>
    public void ColorRangeSelect(ColorRangeOptions options, SelectionCombineMode mode)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (IsTransforming) return;
        if (IsEditingSelection)
            CancelSelectionEdit();

        ApplySelection(ColorRange.Select(GetComposite(), options), mode, "Color Range");
    }

    /// <summary>
    /// Combine a computed selection (wand, color range, object selection…) into the current one
    /// as a single undo step named <paramref name="name"/>.
    /// </summary>
    public void ApplySelection(SelectionState picked, SelectionCombineMode mode, string name)
    {
        ArgumentNullException.ThrowIfNull(picked);
        if (IsTransforming) return;
        if (IsEditingSelection)
            CancelSelectionEdit();

        var before = Selection.Capture();
        Selection.Combine(picked, mode);
        Selection.ClampToDocument(Document.Width, Document.Height);
        RecordSelectionChange(name, before);
    }

    /// <summary>
    /// Record the selection change made since <paramref name="before"/> as one undo step
    /// (nothing is recorded when the selection did not actually change).
    /// </summary>
    public void RecordSelectionChange(string name, SelectionSnapshot before)
    {
        ArgumentNullException.ThrowIfNull(before);
        var after = Selection.Capture();
        if (after.SameAs(before))
        {
            Changed?.Invoke();
            return;
        }
        History.Record(new SelectionCommand(name, Selection, before, after));
    }

    public bool BeginSelectionEdit()
    {
        CommitTextEdit();
        if (IsTransforming) return false;
        if (ActiveSelectionEdit is not null) return true;
        if (!Selection.HasSelection) return false;
        ActiveSelectionEdit = new SelectionEditSession(Selection);
        Changed?.Invoke();
        return true;
    }

    public void CommitSelectionEdit()
    {
        if (ActiveSelectionEdit is null) return;
        Selection.ClampToDocument(Document.Width, Document.Height);
        var before = ActiveSelectionEdit.Original;
        ActiveSelectionEdit = null;
        RecordSelectionChange("Transform Selection", before);
    }

    public void CancelSelectionEdit()
    {
        if (ActiveSelectionEdit is null) return;
        ActiveSelectionEdit.RestoreOriginal();
        ActiveSelectionEdit = null;
        Changed?.Invoke();
    }

    public void ExportPng(string path)
    {
        ProjectSerializer.ExportPng(Document, path);
    }

    public void ExportJpeg(string path, int quality)
    {
        ProjectSerializer.ExportJpeg(Document, path, quality);
    }

    /// <summary>One-page PDF at the document's print size, with real text (see <see cref="PdfExport"/>).</summary>
    public PdfExportResult ExportPdf(string path) => PdfExport.Save(Document, path);

    public void SaveProject(string path)
    {
        CommitTextEdit();
        ProjectSerializer.Save(Document, path);
        MarkSaved();
    }

    public bool BeginTransform()
    {
        if (ActiveTransform is not null) return true;
        CommitTextEdit();
        if (IsEditingSelection)
            CancelSelectionEdit();
        var layer = Document.ActiveLayer;
        if (layer is null) return false;

        // The pixels of a text or shape layer cannot be lifted out of it: it is transformed whole.
        if (Selection.HasSelection && !layer.IsDrawn)
            return BeginSelectionTransform(layer);

        ActiveTransform = new FreeTransformSession(layer);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Lift selection pixels (like Move), free-transform the float, keep the marquee on the quad AABB.
    /// </summary>
    private bool BeginSelectionTransform(Layer sourceLayer)
    {
        var before = sourceLayer.Pixels.Clone();
        var mask = SelectionOps.MaskToPixelBuffer(Selection);
        var lifted = SelectionOps.CutFromActiveLayer(Document, Selection);
        if (lifted is null)
        {
            before.Dispose();
            mask.Dispose();
            return false;
        }

        _selectionBeforeTransform = Selection.Capture();
        _selectionTransformMask = mask;
        _selectionTransformSource = sourceLayer;
        _selectionTransformBefore = before;

        // Orphan layer: composited in GetComposite, not listed in Document.Layers.
        var floatLayer = new Layer("Selection", lifted, Selection.X, Selection.Y);
        ActiveTransform = new FreeTransformSession(floatLayer);
        SyncSelectionToTransformBounds();
        InvalidateComposite();
        Changed?.Invoke();
        return true;
    }

    /// <summary>Rebake layer pixels from the frozen original using current transform params.</summary>
    public void RefreshTransformPreview()
    {
        if (ActiveTransform is null) return;
        var (pixels, ox, oy) = ActiveTransform.Bake();
        ActiveTransform.Layer.ReplacePixels(pixels, ActiveTransform.BakeMask());
        ActiveTransform.Layer.OffsetX = ox;
        ActiveTransform.Layer.OffsetY = oy;
        if (ActiveTransform.OriginalDrawing is { } drawing)
        {
            var (x, y) = ActiveTransform.MapPoint(
                ActiveTransform.OriginalOffsetX + drawing.AnchorX, ActiveTransform.OriginalOffsetY + drawing.AnchorY);
            ActiveTransform.Layer.TransformDrawing(drawing, x, y, ActiveTransform.LinearPart);
        }
        if (IsSelectionTransform)
            SyncSelectionToTransformBounds();
        InvalidateComposite();
        Changed?.Invoke();
    }

    public void CancelTransform()
    {
        if (ActiveTransform is null) return;
        var session = ActiveTransform;

        if (IsSelectionTransform)
        {
            var source = _selectionTransformSource!;
            var before = _selectionTransformBefore!;
            source.ReplacePixels(before.Clone());
            Selection.Restore(_selectionBeforeTransform!);
            ActiveTransform = null;
            session.Layer.Dispose();
            session.Dispose();
            ClearSelectionTransformState(disposeBefore: true);
            InvalidateComposite();
            Changed?.Invoke();
            return;
        }

        session.Layer.ReplacePixels(session.OriginalPixels.Clone(), (byte[]?)session.OriginalMask?.Clone());
        session.Layer.OffsetX = session.OriginalOffsetX;
        session.Layer.OffsetY = session.OriginalOffsetY;
        session.Layer.RestoreDrawing(session.OriginalDrawing);
        ActiveTransform = null;
        session.Dispose();
        InvalidateComposite();
        Changed?.Invoke();
    }

    public void CommitTransform()
    {
        if (ActiveTransform is null) return;
        RefreshTransformPreview();
        var session = ActiveTransform;

        if (IsSelectionTransform)
        {
            var source = _selectionTransformSource!;
            var before = _selectionTransformBefore!;
            var floatLayer = session.Layer;

            PixelOps.PasteOver(
                source.Pixels,
                source.OffsetX,
                source.OffsetY,
                floatLayer.Pixels,
                floatLayer.OffsetX,
                floatLayer.OffsetY);
            var after = source.Pixels.Clone();

            // The marquee takes the transformed shape of the lifted selection.
            var (maskPixels, maskX, maskY) = session.Bake(_selectionTransformMask!);
            using (maskPixels)
                Selection.SetMask(maskX, maskY, maskPixels.Width, maskPixels.Height, AlphaChannel(maskPixels));
            Selection.ClampToDocument(Document.Width, Document.Height);
            var selectionBefore = _selectionBeforeTransform!;

            ActiveTransform = null;
            floatLayer.Dispose();
            session.Dispose();
            _selectionTransformBefore = null; // owned by history command
            ClearSelectionTransformState(disposeBefore: false);

            History.Record(new CompoundCommand(
                "Transform Selection",
                new LayerPixelsCommand("Transform Selection", source, before, after, NotifyChanged),
                new SelectionCommand("Transform Selection", Selection, selectionBefore, Selection.Capture())));
            Document.IsDirty = true;
            Changed?.Invoke();
            return;
        }

        var layer = session.Layer;
        var layerBefore = session.OriginalPixels.Clone();
        var maskBefore = (byte[]?)session.OriginalMask?.Clone();
        int beforeOx = session.OriginalOffsetX;
        int beforeOy = session.OriginalOffsetY;
        var drawingBefore = session.OriginalDrawing;
        var layerAfter = layer.Pixels.Clone();
        var maskAfter = (byte[]?)layer.Mask?.Clone();
        int afterOx = layer.OffsetX;
        int afterOy = layer.OffsetY;

        ActiveTransform = null;
        session.Dispose();

        History.Record(new TransformLayerCommand(
            layer, layerBefore, maskBefore, beforeOx, beforeOy, layerAfter, maskAfter, afterOx, afterOy, NotifyChanged,
            drawingBefore, layer.Drawing));
        Document.IsDirty = true;
        Changed?.Invoke();
    }

    private void SyncSelectionToTransformBounds()
    {
        if (ActiveTransform is null) return;
        var layer = ActiveTransform.Layer;
        Selection.Set(layer.OffsetX, layer.OffsetY, layer.Pixels.Width, layer.Pixels.Height);
    }

    private void ClearSelectionTransformState(bool disposeBefore)
    {
        if (disposeBefore)
            _selectionTransformBefore?.Dispose();
        _selectionTransformBefore = null;
        _selectionTransformSource = null;
        _selectionBeforeTransform = null;
        _selectionTransformMask?.Dispose();
        _selectionTransformMask = null;
    }

    private static byte[] AlphaChannel(PixelBuffer buffer)
    {
        var px = buffer.PixelsReadOnly;
        var alpha = new byte[buffer.Width * buffer.Height];
        for (int i = 0; i < alpha.Length; i++)
            alpha[i] = px[i * 4 + 3];
        return alpha;
    }

    public void Dispose()
    {
        if (_disposed) return;
        ClearTextEdit();
        _shapeEdit = null;
        if (ActiveTransform is not null)
            CancelTransform();
        if (ActiveSelectionEdit is not null)
            CancelSelectionEdit();
        _compositeCache?.Dispose();
        Document.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
