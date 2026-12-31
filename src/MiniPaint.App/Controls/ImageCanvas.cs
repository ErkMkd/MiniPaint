using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MiniPaint.App.Logging;
using MiniPaint.Core.Document;
using MiniPaint.Core.History;
using MiniPaint.Core.Imaging;
using MiniPaint.Core.Layout;
using MiniPaint.Core.Selection;
using MiniPaint.Core.Shapes;
using MiniPaint.Core.Transform;
using MiniPaint.Core.Typography;
using MiniPaint.Segmentation;

namespace MiniPaint.App.Controls;

public enum CanvasTool
{
    Pan,
    RectSelect,
    PolygonLasso,
    MagicWand,
    ObjectSelect,
    SelectionEdit,
    MoveLayer,
    FreeTransform,
    MaskBrush,
    Text,
    Shape,
    Photo
}

/// <summary>Edit menu entries that act on the text while it is typed.</summary>
public enum TextEditAction
{
    Cut,
    Copy,
    Paste,
    SelectAll
}

/// <summary>
/// Center viewport: checkerboard, composed image, zoom/pan, selection ants, free-transform handles.
/// </summary>
public sealed partial class ImageCanvas : Control
{
    public static readonly StyledProperty<DocumentWorkspace?> WorkspaceProperty =
        AvaloniaProperty.Register<ImageCanvas, DocumentWorkspace?>(nameof(Workspace));

    public static readonly StyledProperty<CanvasTool> ToolProperty =
        AvaloniaProperty.Register<ImageCanvas, CanvasTool>(nameof(Tool), CanvasTool.RectSelect);

    /// <summary>Options-bar mode for selection tools; Shift / Alt held at click time override it.</summary>
    public static readonly StyledProperty<SelectionCombineMode> SelectionModeProperty =
        AvaloniaProperty.Register<ImageCanvas, SelectionCombineMode>(nameof(SelectionMode));

    public static readonly StyledProperty<MagicWandOptions> WandOptionsProperty =
        AvaloniaProperty.Register<ImageCanvas, MagicWandOptions>(nameof(WandOptions), new MagicWandOptions());

    /// <summary>Polygonal Lasso: anti-aliased edges (photos) or hard pixel edges.</summary>
    public static readonly StyledProperty<bool> LassoAntiAliasProperty =
        AvaloniaProperty.Register<ImageCanvas, bool>(nameof(LassoAntiAlias), true);

    public static readonly StyledProperty<MaskBrushOptions> MaskBrushProperty =
        AvaloniaProperty.Register<ImageCanvas, MaskBrushOptions>(nameof(MaskBrush), new MaskBrushOptions(60, 0, 1, false));

    /// <summary>Text tool: style of the next new text.</summary>
    public static readonly StyledProperty<TextStyle> TextStyleProperty =
        AvaloniaProperty.Register<ImageCanvas, TextStyle>(nameof(TextStyle), new TextStyle());

    /// <summary>Shape tool: kind and style of the next new shape.</summary>
    public static readonly StyledProperty<ShapeContent> ShapeTemplateProperty =
        AvaloniaProperty.Register<ImageCanvas, ShapeContent>(
            nameof(ShapeTemplate), new ShapeContent(ShapeKind.Rectangle, 0, 0, new ShapeStyle()));

    private WriteableBitmap? _bitmap;
    /// <summary>Workspace + composite version currently uploaded into <see cref="_bitmap"/>.</summary>
    private DocumentWorkspace? _bitmapWorkspace;
    private int _bitmapVersion = -1;
    private bool _panning;
    private bool _spaceDown;
    private bool _selecting;
    private bool _movingSelection;
    /// <summary>Move tool: the layer or group being dragged.</summary>
    private MoveLayersCommand? _layerMove;
    private Point _lastPointer;
    private int _selStartX, _selStartY;
    private int _selMoveOriginX, _selMoveOriginY;
    private int _selMoveStartDocX, _selMoveStartDocY;
    private int _moveStartDocX, _moveStartDocY;
    private DispatcherTimer? _antsTimer;
    private double _antsPhase;

    /// <summary>Marquee being dragged (doc coords) and how it combines with the selection on release.</summary>
    private int _selCurX, _selCurY;
    private SelectionCombineMode _selectMode;
    /// <summary>Selection before a Rectangular Selection gesture; the gesture is one undo step.</summary>
    private SelectionSnapshot? _selBefore;
    private string _selGestureName = "";
    private SelectionSnapshot? _floatSelBefore;

    /// <summary>Object Selection gesture in progress (box shown with the marquee fields).</summary>
    private bool _objectDragging;
    private SelectionCombineMode _objectMode;
    private Point _objectPressScreen;

    /// <summary>Polygonal Lasso in progress: corners placed so far and the pointer (document coords).</summary>
    private readonly List<Point> _lassoCorners = new();
    private Point _lassoPointer;
    private SelectionCombineMode _lassoMode;

    /// <summary>Clicking within this many screen pixels of the first corner closes the polygon.</summary>
    private const double LassoCloseRadius = 7;

    /// <summary>Mask Brush: stroke in progress, and where the brush outline is drawn (null = pointer away).</summary>
    private bool _maskPainting;
    private Point? _brushHover;
    private Cursor? _hiddenCursor;

    private enum ShapeDrag { None, Press, Handle, Move, Reframe }

    /// <summary>What the pointer does while pressed with the Shape tool (Press = nothing yet: a click, or a new shape).</summary>
    private ShapeDrag _shapeDrag;
    private Point _shapePress;
    /// <summary>The same in the document: the wheel can zoom during the drag.</summary>
    private Point _shapePressInDoc;
    private PlacedShape? _shapeAtPress;
    private int _shapeHandle;
    /// <summary>From the pointer to the handle when it was pressed, so the handle does not jump to the pointer.</summary>
    private Vector _shapeHandleOffset;

    /// <summary>A shorter drag is a click.</summary>
    private const double ShapeDragThreshold = 4;

    /// <summary>How close to a shape or a handle a click still counts.</summary>
    private const double ShapeClickMargin = 6;

    /// <summary>Radius on the screen of the handle that moves a photo inside its frame.</summary>
    private const double ReframeRadius = 10;

    private enum TextDrag { None, NewBox, Select, Move, LeftEdge, RightEdge }

    /// <summary>Text tool gesture in progress, from where (screen), and from the pointer to the text anchor then.</summary>
    private TextDrag _textDrag;
    private Point _textPress;
    private Vector _textAnchorOffset;
    private Point _textAnchorAtPress;
    /// <summary>Text box being dragged out, in the document.</summary>
    private Point _textBoxStart, _textBoxEnd;

    /// <summary>A drag shorter than this (screen pixels) is a click: text without a box.</summary>
    private const double TextBoxDragThreshold = 6;

    /// <summary>How far around the text block (screen pixels) a click still belongs to it.</summary>
    private const double TextMargin = 8;

    /// <summary>Caret blink: on for one half period, off for the next; typing restarts it.</summary>
    private const int CaretBlinkMilliseconds = 530;
    private long _caretShownAt;
    private bool _caretVisible = true;

    /// <summary>Above this many outline segments the ants stop animating (redraw cost).</summary>
    private const int AntsAnimationSegmentLimit = 20_000;
    private SelectionState? _outlineSelection;
    private int _outlineShapeVersion = -1;
    private int _outlineCellSize;
    /// <summary>Outline segments of the selection shape, relative to its top-left corner.</summary>
    private IReadOnlyList<ContourSegment> _outlineSegments = [];
    private StreamGeometry? _outlineGeometry;
    private int _outlineVisibleCount;
    private (int selX, int selY, double zoom, double panX, double panY, Size bounds) _outlineView;

    /// <summary>Lifted selection pixels dragged with the marquee (Move tool).</summary>
    private PixelBuffer? _floatingPixels;
    private PixelBuffer? _floatingBefore;
    private WriteableBitmap? _floatingBitmap;
    private Layer? _floatingLayer;

    private ScaleInteraction? _scaleIx;
    private RotateInteraction? _rotateIx;
    private MoveInteraction? _moveIx;
    /// <summary>Where Free Transform was pressed, in the document.</summary>
    private Point _transformPress;
    private SelectionScaleInteraction? _selScaleIx;
    private TransformHandle _activeHandle = TransformHandle.None;

    public DocumentWorkspace? Workspace
    {
        get => GetValue(WorkspaceProperty);
        set => SetValue(WorkspaceProperty, value);
    }

    public CanvasTool Tool
    {
        get => GetValue(ToolProperty);
        set => SetValue(ToolProperty, value);
    }

    public SelectionCombineMode SelectionMode
    {
        get => GetValue(SelectionModeProperty);
        set => SetValue(SelectionModeProperty, value);
    }

    public MagicWandOptions WandOptions
    {
        get => GetValue(WandOptionsProperty);
        set => SetValue(WandOptionsProperty, value);
    }

    public bool LassoAntiAlias
    {
        get => GetValue(LassoAntiAliasProperty);
        set => SetValue(LassoAntiAliasProperty, value);
    }

    public MaskBrushOptions MaskBrush
    {
        get => GetValue(MaskBrushProperty);
        set => SetValue(MaskBrushProperty, value);
    }

    public TextStyle TextStyle
    {
        get => GetValue(TextStyleProperty);
        set => SetValue(TextStyleProperty, value);
    }

    public ShapeContent ShapeTemplate
    {
        get => GetValue(ShapeTemplateProperty);
        set => SetValue(ShapeTemplateProperty, value);
    }

    /// <summary>A shape or photo was clicked with its tool (its layer is now the active one).</summary>
    public event Action? ShapePicked;

    public event Action? StatusChanged;
    public event Action? TransformModeChanged;

    /// <summary>Object Selection: a click (point) or dragged box, and how to combine the result.</summary>
    public event Action<SamPrompt, SelectionCombineMode>? ObjectSelectionRequested;

    /// <summary>A Mask Brush stroke ended (the layer may have just got a mask).</summary>
    public event Action? MaskStrokeFinished;

    public int CursorDocX { get; private set; }
    public int CursorDocY { get; private set; }

    static ImageCanvas()
    {
        AffectsRender<ImageCanvas>(WorkspaceProperty, ToolProperty, MaskBrushProperty, ShapeTemplateProperty, ShowGuidesProperty, AutoSelectProperty);
        FocusableProperty.OverrideDefaultValue<ImageCanvas>(true);
    }

    public ImageCanvas()
    {
        ClipToBounds = true;
        _antsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _antsTimer.Tick += (_, _) =>
        {
            _antsPhase = (_antsPhase + 1) % 16;
            var ws = Workspace;
            if (_selecting || _objectDragging || _lassoCorners.Count > 0 ||
                ws?.IsTransforming == true ||
                ws?.IsEditingSelection == true ||
                (ws?.Selection.HasSelection == true &&
                 (ws.Selection.IsRectangular || _outlineVisibleCount <= AntsAnimationSegmentLimit)))
                InvalidateVisual();
            else if (ws?.IsEditingText == true && CaretIsOn != _caretVisible)
                InvalidateVisual();
        };
        _antsTimer.Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WorkspaceProperty)
        {
            CancelLasso();
            if (change.OldValue is DocumentWorkspace oldWs)
            {
                // Another tab is shown, or this one was closed: a layer still being dragged goes back.
                if (_layerMove is not null)
                {
                    _layerMove.Undo();
                    _layerMove = null;
                    oldWs.InvalidateComposite();
                }
                _hovered = null;
                ForgetFrames();
                oldWs.CommitTextEdit();
                oldWs.Changed -= OnWorkspaceChanged;
            }
            _textDrag = TextDrag.None;
            _shapeDrag = ShapeDrag.None;
            CancelGuideDrag();
            if (change.NewValue is DocumentWorkspace newWs)
            {
                newWs.Changed += OnWorkspaceChanged;
            }
            InvalidateVisual();
            StatusChanged?.Invoke();
        }
        else if (change.Property == ToolProperty)
        {
            CancelLasso();
            _shapeDrag = ShapeDrag.None;
            EndLayerMove(Workspace);
            _hovered = null;
            CancelGuideDrag();
            // The brush draws its own outline instead of the system cursor.
            Cursor = Tool == CanvasTool.MaskBrush ? _hiddenCursor ??= new Cursor(StandardCursorType.None) : Cursor.Default;
        }
    }

    private void OnWorkspaceChanged()
    {
        _caretShownAt = Environment.TickCount64;
        ForgetFrames();
        InvalidateVisual();
        StatusChanged?.Invoke();
        TransformModeChanged?.Invoke();
    }

    public void InvalidateComposite()
    {
        Workspace?.InvalidateComposite();
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var ws = Workspace;
        if (_guideDrag is not null && e.Key == Key.Escape)
        {
            CancelGuideDrag();
            e.Handled = true;
            return;
        }

        if (ws?.ActiveTextEdit is { } text)
        {
            // Keys that type a character are left alone: they come back as text input.
            e.Handled = HandleTextKey(ws, text, e);
            base.OnKeyDown(e);
            return;
        }

        if (ws?.IsEditingShape == true && e.Key == Key.Escape)
        {
            _shapeDrag = ShapeDrag.None;
            ws.CancelShapeEdit();
            EndSnapping();
            e.Handled = true;
            return;
        }

        if (ws?.IsTransforming == true)
        {
            if (e.Key == Key.Enter)
            {
                ws.CommitTransform();
                TransformModeChanged?.Invoke();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                ws.CancelTransform();
                TransformModeChanged?.Invoke();
                e.Handled = true;
                return;
            }
        }

        if (ws?.IsEditingSelection == true)
        {
            if (e.Key == Key.Enter)
            {
                ws.CommitSelectionEdit();
                TransformModeChanged?.Invoke();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                ws.CancelSelectionEdit();
                TransformModeChanged?.Invoke();
                e.Handled = true;
                return;
            }
        }

        if (_lassoCorners.Count > 0 && ws is not null)
        {
            if (e.Key == Key.Enter)
            {
                CloseLasso(ws);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                CancelLasso();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Back or Key.Delete)
            {
                _lassoCorners.RemoveAt(_lassoCorners.Count - 1);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape && _floatingPixels is not null)
        {
            CancelFloatingSelection(ws);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space)
        {
            _spaceDown = true;
            e.Handled = true;
        }
        else if (ws is not null && NudgeKey(ws, e))
        {
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _spaceDown = false;
            e.Handled = true;
        }
        base.OnKeyUp(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var ws = Workspace;
        if (ws is null) return;

        var p = e.GetPosition(this);
        double factor = e.Delta.Y > 0 ? 1.1 : 1.0 / 1.1;
        ws.SetZoomAt(ws.Zoom * factor, p.X, p.Y);
        UpdateCursorDoc(p);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        var ws = Workspace;
        if (ws is null) return;

        if (_layerMove is not null)
        {
            e.Handled = true; // another button during a Move drag
            return;
        }

        var p = e.GetPosition(this);
        _lastPointer = p;
        _guideDrag = null;
        EndSnapping();
        UpdateCursorDoc(p);

        var props = e.GetCurrentPoint(this).Properties;
        bool middle = props.IsMiddleButtonPressed;
        bool left = props.IsLeftButtonPressed;

        if (middle || (left && (_spaceDown || Tool == CanvasTool.Pan)))
        {
            _panning = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (!left) return;

        if (ws.IsTransforming && ws.ActiveTransform is { } session)
        {
            BeginTransformInteraction(ws, session, p, e.KeyModifiers);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (PressGuide(ws, p))
        {
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.Text)
        {
            PressText(ws, p, e);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (Tool is CanvasTool.Shape or CanvasTool.Photo)
        {
            PressShape(ws, p, e.KeyModifiers);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.FreeTransform)
        {
            if (ws.BeginTransform())
            {
                TransformModeChanged?.Invoke();
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.MaskBrush)
        {
            if (ws.BeginMaskStroke(MaskBrush))
            {
                _maskPainting = true;
                ws.ContinueMaskStroke((p.X - ws.PanX) / ws.Zoom, (p.Y - ws.PanY) / ws.Zoom);
                e.Pointer.Capture(this);
            }
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.SelectionEdit || ws.IsEditingSelection)
        {
            if (!ws.IsEditingSelection && !ws.BeginSelectionEdit())
            {
                e.Handled = true;
                return;
            }
            BeginSelectionEditInteraction(ws, p, e.KeyModifiers);
            e.Pointer.Capture(this);
            e.Handled = true;
            TransformModeChanged?.Invoke();
            InvalidateVisual();
            return;
        }

        if (Tool == CanvasTool.PolygonLasso)
        {
            var at = new Point((p.X - ws.PanX) / ws.Zoom, (p.Y - ws.PanY) / ws.Zoom);
            if (_lassoCorners.Count == 0)
            {
                // Shift / Alt at the first click choose how it combines (later, Shift snaps to 45°).
                _lassoMode = CombineModeFrom(e.KeyModifiers);
                _lassoCorners.Add(at);
            }
            else if (e.ClickCount >= 2 || NearLassoStart(ws, p))
            {
                CloseLasso(ws);
            }
            else
            {
                _lassoCorners.Add(LassoPoint(at, e.KeyModifiers));
            }
            _lassoPointer = at;
            e.Handled = true;
            InvalidateVisual();
            StatusChanged?.Invoke();
            return;
        }

        if (Tool == CanvasTool.MagicWand)
        {
            var (docX, docY) = ws.ScreenToDocument(p.X, p.Y);
            try
            {
                ws.MagicWandSelect(docX, docY, WandOptions, CombineModeFrom(e.KeyModifiers));
            }
            catch (Exception ex)
            {
                AppLog.Error("Magic Wand failed", ex);
            }
            e.Handled = true;
            InvalidateVisual();
            StatusChanged?.Invoke();
            return;
        }

        if (Tool == CanvasTool.ObjectSelect)
        {
            // Press–release without moving = click on an object; a drag = box around it.
            (_selStartX, _selStartY) = ws.ScreenToDocument(p.X, p.Y);
            (_selCurX, _selCurY) = (_selStartX, _selStartY);
            _objectMode = CombineModeFrom(e.KeyModifiers);
            _objectPressScreen = p;
            _objectDragging = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.RectSelect)
        {
            var (docX, docY) = ws.ScreenToDocument(p.X, p.Y);
            var mode = CombineModeFrom(e.KeyModifiers);
            _selBefore = ws.Selection.Capture();

            // Photoshop: plain drag inside the selection moves the outline (pixels stay).
            if (mode == SelectionCombineMode.Replace && ws.Selection.Contains(docX, docY))
            {
                _selGestureName = "Move Selection Outline";
                _movingSelection = true;
                _selMoveStartDocX = docX;
                _selMoveStartDocY = docY;
                _selMoveOriginX = ws.Selection.X;
                _selMoveOriginY = ws.Selection.Y;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            // New marquee. Replace drops the old selection now (so a click without drag deselects);
            // Shift / Alt / Shift+Alt combine with it on release.
            _selGestureName = "Rectangular Marquee";
            _selectMode = mode;
            if (mode == SelectionCombineMode.Replace)
                ws.Selection.Clear();
            _selecting = true;
            (_selStartX, _selStartY) = (_selCurX, _selCurY) = MarqueeCorner(ws, p);
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        _pickedAt = null;
        if (Tool == CanvasTool.MoveLayer && PicksLayers(ws, e.KeyModifiers) && !PickLayer(ws, p))
        {
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.MoveLayer && ws.Document.ActiveNode is { } node)
        {
            var (docX, docY) = ws.ScreenToDocument(p.X, p.Y);

            // Selection present → lift selected pixels and drag them with the marquee
            // (a text or shape layer has no pixels of its own to lift: it moves whole).
            if (ws.Selection.HasSelection && node is Layer { IsDrawn: false } layer)
            {
                if (!BeginFloatingSelection(ws, layer, docX, docY))
                {
                    e.Handled = true;
                    return;
                }

                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            FrameOf(node); // where it is before it moves
            _layerMove = new MoveLayersCommand(node, "Move Layer");
            _moveStartDocX = docX;
            _moveStartDocY = docY;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    private bool BeginFloatingSelection(DocumentWorkspace ws, Layer layer, int docX, int docY)
    {
        if (_floatingPixels is not null)
            return true; // already floating (shouldn't happen mid-gesture)

        var before = layer.Pixels.Clone();
        var lifted = SelectionOps.CutFromActiveLayer(ws.Document, ws.Selection);
        if (lifted is null)
        {
            before.Dispose();
            return false;
        }

        _floatSelBefore = ws.Selection.Capture();
        _floatingBefore = before;
        _floatingPixels = lifted;
        _floatingLayer = layer;
        RebuildFloatingBitmap();
        ws.InvalidateComposite();

        _movingSelection = true;
        _selMoveStartDocX = docX;
        _selMoveStartDocY = docY;
        _selMoveOriginX = ws.Selection.X;
        _selMoveOriginY = ws.Selection.Y;
        InvalidateVisual();
        StatusChanged?.Invoke();
        return true;
    }

    private void RebuildFloatingBitmap()
    {
        _floatingBitmap?.Dispose();
        _floatingBitmap = null;
        if (_floatingPixels is null) return;

        var size = new PixelSize(_floatingPixels.Width, _floatingPixels.Height);
        _floatingBitmap = new WriteableBitmap(size, new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Rgba8888, Avalonia.Platform.AlphaFormat.Unpremul);
        using var fb = _floatingBitmap.Lock();
        _floatingPixels.CopyTo(fb.Address, fb.RowBytes);
    }

    private void CommitFloatingSelection(DocumentWorkspace ws)
    {
        if (_floatingPixels is null || _floatingLayer is null || _floatingBefore is null)
        {
            ClearFloatingState();
            return;
        }

        bool moved = ws.Selection.HasSelection &&
                     (ws.Selection.X != _selMoveOriginX || ws.Selection.Y != _selMoveOriginY);
        bool discarded = !ws.Selection.HasSelection;

        if (!moved && !discarded)
        {
            // Click without drag — restore exact pixels, no history entry.
            _floatingLayer.ReplacePixels(_floatingBefore.Clone());
            ClearFloatingState();
            ws.InvalidateComposite();
            ws.NotifyChanged();
            return;
        }

        if (discarded)
        {
            // Marquee left the document entirely — keep the cut (pixels discarded).
            var afterEmpty = _floatingLayer.Pixels.Clone();
            ws.History.Record(new LayerPixelsCommand(
                "Move Selection", _floatingLayer, _floatingBefore, afterEmpty, ws.NotifyChanged));
            _floatingBefore = null; // owned by command
            ClearFloatingState(disposeBefore: false);
            ws.NotifyChanged();
            return;
        }

        PixelOps.PasteOver(
            _floatingLayer.Pixels,
            _floatingLayer.OffsetX,
            _floatingLayer.OffsetY,
            _floatingPixels,
            ws.Selection.X,
            ws.Selection.Y);
        ws.Document.IsDirty = true;
        ws.Selection.ClampToDocument(ws.Document.Width, ws.Document.Height);

        // Pixels and marquee move together, so one undo puts both back.
        var after = _floatingLayer.Pixels.Clone();
        IEditCommand pixels = new LayerPixelsCommand(
            "Move Selection", _floatingLayer, _floatingBefore, after, ws.NotifyChanged);
        ws.History.Record(_floatSelBefore is null
            ? pixels
            : new CompoundCommand("Move Selection", pixels,
                new SelectionCommand("Move Selection", ws.Selection, _floatSelBefore, ws.Selection.Capture())));
        _floatingBefore = null;
        ClearFloatingState(disposeBefore: false);
        ws.NotifyChanged();
    }

    private void CancelFloatingSelection(DocumentWorkspace? ws)
    {
        if (_floatingLayer is not null && _floatingBefore is not null)
        {
            _floatingLayer.ReplacePixels(_floatingBefore.Clone());
            if (ws is not null)
            {
                if (_floatSelBefore is not null)
                    ws.Selection.Restore(_floatSelBefore);
                else
                    ws.Selection.MoveTo(_selMoveOriginX, _selMoveOriginY);
                ws.NotifyChanged();
            }
        }

        ClearFloatingState();
        _movingSelection = false;
        InvalidateVisual();
        StatusChanged?.Invoke();
    }

    private void ClearFloatingState(bool disposeBefore = true)
    {
        _floatingPixels?.Dispose();
        _floatingPixels = null;
        if (disposeBefore)
            _floatingBefore?.Dispose();
        _floatingBefore = null;
        _floatingBitmap?.Dispose();
        _floatingBitmap = null;
        _floatingLayer = null;
        _floatSelBefore = null;
    }

    private void BeginSelectionEditInteraction(DocumentWorkspace ws, Point p, KeyModifiers mods)
    {
        var edit = ws.ActiveSelectionEdit;
        if (edit is null) return;

        double cdx = (p.X - ws.PanX) / ws.Zoom;
        double cdy = (p.Y - ws.PanY) / ws.Zoom;
        double handleRadiusDoc = 6.0 / ws.Zoom;
        var hit = edit.HitTest(cdx, cdy, handleRadiusDoc);
        bool alt = mods.HasFlag(KeyModifiers.Alt);
        bool shift = mods.HasFlag(KeyModifiers.Shift);

        if (hit is not TransformHandle.None and not TransformHandle.Move)
        {
            _activeHandle = hit;
            _selScaleIx = edit.BeginScale(hit);
            _selScaleIx.Update(cdx, cdy, constrainProportions: shift, fromCenter: alt);
            InvalidateVisual();
            return;
        }

        if (hit == TransformHandle.Move || ws.Selection.BoundsContainDoc(cdx, cdy))
        {
            _movingSelection = true;
            var (docX, docY) = ws.ScreenToDocument(p.X, p.Y);
            _selMoveStartDocX = docX;
            _selMoveStartDocY = docY;
            _selMoveOriginX = ws.Selection.X;
            _selMoveOriginY = ws.Selection.Y;
            _selScaleIx = null;
        }
    }

    private void BeginTransformInteraction(
        DocumentWorkspace ws, FreeTransformSession session, Point p, KeyModifiers mods)
    {
        var (docX, docY) = ws.ScreenToDocument(p.X, p.Y);
        // Continuous doc coords for smoother transform
        double cdx = (p.X - ws.PanX) / ws.Zoom;
        double cdy = (p.Y - ws.PanY) / ws.Zoom;
        _transformPress = new Point(cdx, cdy);

        double handleRadiusDoc = 6.0 / ws.Zoom;
        var hit = session.HitTest(cdx, cdy, handleRadiusDoc);
        bool alt = mods.HasFlag(KeyModifiers.Alt);

        if (hit is not TransformHandle.None and not TransformHandle.Move)
        {
            _activeHandle = hit;
            _scaleIx = session.BeginScale(hit);
            _rotateIx = null;
            _moveIx = null;
            // Apply immediately so Alt state at press is respected from first move.
            _scaleIx.Update(cdx, cdy, constrainProportions: mods.HasFlag(KeyModifiers.Shift), fromCenter: alt);
            return;
        }

        if (session.HitTestRotate(cdx, cdy, handleRadiusDoc, handleRadiusDoc * 4))
        {
            _activeHandle = TransformHandle.Rotate;
            _rotateIx = session.BeginRotate(cdx, cdy);
            _scaleIx = null;
            _moveIx = null;
            return;
        }

        // Also allow rotate when near corners outside the box (screen-space)
        if (NearCornerOutside(session, ws, p, out _))
        {
            _activeHandle = TransformHandle.Rotate;
            _rotateIx = session.BeginRotate(cdx, cdy);
            _scaleIx = null;
            _moveIx = null;
            return;
        }

        if (hit == TransformHandle.Move || FreeTransformSession.PointInQuad(cdx, cdy, session.GetCorners()))
        {
            _activeHandle = TransformHandle.Move;
            _moveIx = session.BeginMove(cdx, cdy);
            _scaleIx = null;
            _rotateIx = null;
        }
    }

    private bool NearCornerOutside(FreeTransformSession session, DocumentWorkspace ws, Point screen, out TransformHandle corner)
    {
        corner = TransformHandle.None;
        TransformHandle[] corners =
            [TransformHandle.NW, TransformHandle.NE, TransformHandle.SE, TransformHandle.SW];
        foreach (var h in corners)
        {
            var (dx, dy) = session.GetHandleDocPoint(h);
            double sx = dx * ws.Zoom + ws.PanX;
            double sy = dy * ws.Zoom + ws.PanY;
            double dist = Math.Sqrt((screen.X - sx) * (screen.X - sx) + (screen.Y - sy) * (screen.Y - sy));
            if (dist > 8 && dist < 28)
            {
                corner = h;
                return true;
            }
        }
        return false;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var ws = Workspace;
        var p = e.GetPosition(this);
        UpdateCursorDoc(p);

        if (ws is null) return;

        if (_panning)
        {
            var delta = p - _lastPointer;
            ws.PanX += delta.X;
            ws.PanY += delta.Y;
            _lastPointer = p;
            InvalidateVisual();
            StatusChanged?.Invoke();
            e.Handled = true;
            return;
        }

        if (_guideDrag is not null)
        {
            MoveGuide(ws, p);
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.MaskBrush)
        {
            _brushHover = p;
            if (_maskPainting)
                ws.ContinueMaskStroke((p.X - ws.PanX) / ws.Zoom, (p.Y - ws.PanY) / ws.Zoom);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (Tool == CanvasTool.Text && !ws.IsTransforming)
        {
            MoveTextPointer(ws, p);
            e.Handled = true;
            return;
        }

        if (Tool is CanvasTool.Shape or CanvasTool.Photo && !ws.IsTransforming)
        {
            MoveShapePointer(ws, p, e.KeyModifiers);
            e.Handled = true;
            return;
        }

        if (ws.IsTransforming && ws.ActiveTransform is { } transform &&
            (_scaleIx is not null || _rotateIx is not null || _moveIx is not null))
        {
            double cdx = (p.X - ws.PanX) / ws.Zoom;
            double cdy = (p.Y - ws.PanY) / ws.Zoom;
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

            if (_scaleIx is not null)
            {
                // Alt live (Photoshop): opposite handle by default, center while Alt is held.
                ScaleTransform(ws, transform, _scaleIx, new Point(cdx, cdy), shift, alt);
            }
            else if (_rotateIx is not null)
            {
                _rotateIx.Update(cdx, cdy, snap15: shift);
            }
            else if (_moveIx is not null)
            {
                Vector by = new Point(cdx, cdy) - _transformPress;
                if (shift) by = OneDirection(by);
                var to = _transformPress + SnapMove(ws, transform.Layer, by, AxesOf(by, shift));
                _moveIx.Update(to.X, to.Y, constrainAxis: false);
            }

            try
            {
                ws.RefreshTransformPreview();
            }
            catch (Exception ex)
            {
                AppLog.Error("RefreshTransformPreview failed during drag", ex);
                _scaleIx = null;
                _rotateIx = null;
                _moveIx = null;
            }
            e.Handled = true;
            return;
        }

        if (_selScaleIx is not null && ws.IsEditingSelection)
        {
            double cdx = (p.X - ws.PanX) / ws.Zoom;
            double cdy = (p.Y - ws.PanY) / ws.Zoom;
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            _selScaleIx.Update(cdx, cdy, constrainProportions: shift, fromCenter: alt);
            InvalidateVisual();
            StatusChanged?.Invoke();
            e.Handled = true;
            return;
        }

        if (_movingSelection && ws.Selection.HasSelection)
        {
            var (x, y) = ws.ScreenToDocument(p.X, p.Y);
            int nx = _selMoveOriginX + (x - _selMoveStartDocX);
            int ny = _selMoveOriginY + (y - _selMoveStartDocY);
            ws.Selection.MoveTo(nx, ny);
            InvalidateVisual();
            StatusChanged?.Invoke();
            e.Handled = true;
            return;
        }

        if (_lassoCorners.Count > 0)
        {
            _lassoPointer = LassoPoint(new Point((p.X - ws.PanX) / ws.Zoom, (p.Y - ws.PanY) / ws.Zoom), e.KeyModifiers);
            Cursor = new Cursor(StandardCursorType.Cross);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_selecting || _objectDragging)
        {
            (_selCurX, _selCurY) = _selecting ? MarqueeCorner(ws, p) : ws.ScreenToDocument(p.X, p.Y);
            InvalidateVisual();
            StatusChanged?.Invoke();
            e.Handled = true;
            return;
        }

        if (_layerMove is { } move)
        {
            if (IsOnlyClick(p))
            {
                e.Handled = true;
                return;
            }
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var (x, y) = ws.ScreenToDocument(p.X, p.Y);
            var by = new Vector(x - _moveStartDocX, y - _moveStartDocY);
            if (shift) by = OneDirection(by);
            by = SnapMove(ws, move.Node, by, AxesOf(by, shift));
            if ((by.X, by.Y) != (move.Dx, move.Dy))
            {
                move.MoveTo((int)by.X, (int)by.Y);
                ws.InvalidateComposite();
            }
            InvalidateVisual();
            StatusChanged?.Invoke();
            e.Handled = true;
        }

        // Cursor feedback while hovering transform handles
        if (ws.IsTransforming && ws.ActiveTransform is { } session)
        {
            UpdateTransformCursor(session, ws, p);
        }
        else if (ws.IsEditingSelection && ws.ActiveSelectionEdit is { } edit)
        {
            UpdateSelectionEditCursor(edit, ws, p);
        }
        else if (Tool == CanvasTool.RectSelect && ws.Selection.HasSelection)
        {
            var (dx, dy) = ws.ScreenToDocument(p.X, p.Y);
            Cursor = ws.Selection.Contains(dx, dy)
                ? new Cursor(StandardCursorType.SizeAll)
                : Cursor.Default;
        }
        else if (Tool == CanvasTool.MoveLayer)
        {
            var guide = _layerMove is null && _floatingPixels is null ? GuideUnder(ws, p) : null;
            bool picks = PicksLayers(ws, e.KeyModifiers);
            if (_layerMove is null) SetHovered(picks && guide is null ? LayerUnder(ws, p) : null);
            bool nothing = picks && _layerMove is null && _hovered is null && !LayerPicker.IsBackdrop(ws.Document, ws.Document.ActiveNode);
            Cursor = new Cursor(guide is not { } g
                ? nothing ? StandardCursorType.Arrow : StandardCursorType.SizeAll
                : g.IsVertical ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
        }
        else if (Tool is CanvasTool.MagicWand or CanvasTool.ObjectSelect or CanvasTool.PolygonLasso)
        {
            Cursor = new Cursor(StandardCursorType.Cross);
        }
    }

    private void UpdateSelectionEditCursor(SelectionEditSession edit, DocumentWorkspace ws, Point p)
    {
        double cdx = (p.X - ws.PanX) / ws.Zoom;
        double cdy = (p.Y - ws.PanY) / ws.Zoom;
        double handleRadiusDoc = 6.0 / ws.Zoom;
        var hit = edit.HitTest(cdx, cdy, handleRadiusDoc);
        Cursor = hit is not TransformHandle.None
            ? new Cursor(StandardCursorType.SizeAll)
            : Cursor.Default;
    }

    private void UpdateTransformCursor(FreeTransformSession session, DocumentWorkspace ws, Point p)
    {
        double cdx = (p.X - ws.PanX) / ws.Zoom;
        double cdy = (p.Y - ws.PanY) / ws.Zoom;
        double handleRadiusDoc = 6.0 / ws.Zoom;
        var hit = session.HitTest(cdx, cdy, handleRadiusDoc);
        if (hit is not TransformHandle.None and not TransformHandle.Move)
            Cursor = new Cursor(StandardCursorType.SizeAll);
        else if (session.HitTestRotate(cdx, cdy, handleRadiusDoc, handleRadiusDoc * 4) ||
                 NearCornerOutside(session, ws, p, out _))
            Cursor = new Cursor(StandardCursorType.TopRightCorner);
        else if (hit == TransformHandle.Move)
            Cursor = new Cursor(StandardCursorType.SizeAll);
        else
            Cursor = Cursor.Default;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var ws = Workspace;
        ReleaseGuide(ws);
        EndMaskStroke(ws);
        ReleaseText(ws, e.GetPosition(this));
        ReleaseShape(ws, e.GetPosition(this));

        // Commit floating pixels before clamping the marquee (clamp may clear an off-canvas sel).
        if (_floatingPixels is not null && ws is not null)
            CommitFloatingSelection(ws);

        if (_selecting && ws is not null)
            ApplyMarquee(ws);

        if (_objectDragging && ws is not null)
        {
            _objectDragging = false;
            var release = e.GetPosition(this);
            bool isClick = Math.Abs(release.X - _objectPressScreen.X) < 4 && Math.Abs(release.Y - _objectPressScreen.Y) < 4;
            var prompt = isClick
                ? SamPrompt.Point(_selStartX + 0.5, _selStartY + 0.5)
                : SamPrompt.Box(_selStartX, _selStartY, _selCurX, _selCurY);
            InvalidateVisual();
            ObjectSelectionRequested?.Invoke(prompt, _objectMode);
        }

        if ((_selecting || _movingSelection || _selScaleIx is not null) && ws is not null)
        {
            ws.Selection.ClampToDocument(ws.Document.Width, ws.Document.Height);
            // Rectangular Selection gestures are one undo step each (Transform Selection records on Apply).
            if (_selBefore is not null)
                ws.RecordSelectionChange(_selGestureName, _selBefore);
            InvalidateVisual();
            StatusChanged?.Invoke();
        }
        _selBefore = null;

        EndLayerMove(ws);

        _panning = false;
        _selecting = false;
        _movingSelection = false;
        _scaleIx = null;
        _rotateIx = null;
        _moveIx = null;
        _selScaleIx = null;
        _activeHandle = TransformHandle.None;
        EndSnapping();
        e.Pointer.Capture(null);
        base.OnPointerReleased(e);
    }

    /// <summary>The end of a Move drag: one undo step when something moved.</summary>
    private void EndLayerMove(DocumentWorkspace? ws)
    {
        if (_layerMove is not { } move) return;
        _layerMove = null;
        ForgetFrames();
        if ((move.Dx, move.Dy) == (0, 0)) return;
        move.Execute(); // Ctrl+Z during the drag may have put the layers elsewhere
        ws?.History.Record(move);
    }

    /// <summary>
    /// Drag a Free Transform handle. It lines up when the layer is straight; texts and shapes have their
    /// own handles for that (here they are inside a slightly larger frame).
    /// </summary>
    private void ScaleTransform(
        DocumentWorkspace ws, FreeTransformSession session, ScaleInteraction scale, Point to, bool shift, bool alt)
    {
        bool snaps = session.OriginalDrawing is null && Math.Abs(session.RotationDegrees % 180) < 1e-9;
        if (snaps)
        {
            to = SnapPoint(ws, session.Layer, to, _activeHandle switch
            {
                TransformHandle.N or TransformHandle.S => SnapAxes.Y,
                TransformHandle.E or TransformHandle.W => SnapAxes.X,
                _ => SnapAxes.Both
            });
        }
        // Alt live (Photoshop): opposite handle by default, center while Alt is held.
        scale.Update(to.X, to.Y, constrainProportions: shift, fromCenter: alt);
        if (!snaps) return;
        var (x, y) = session.GetHandleDocPoint(_activeHandle);
        var corners = session.GetCorners();
        ShowLinesAt(
            new DocBox(corners.Min(c => c.x), corners.Min(c => c.y), corners.Max(c => c.x), corners.Max(c => c.y)),
            Math.Abs(x - to.X) < 0.5 ? x : null, Math.Abs(y - to.Y) < 0.5 ? y : null);
    }

    /// <summary>A corner of the marquee: on a guide or an edge of the page when near one.</summary>
    private (int X, int Y) MarqueeCorner(DocumentWorkspace ws, Point p)
    {
        var at = SnapPoint(ws, null, ToDoc(ws, p), layers: false);
        return ((int)Math.Floor(at.X), (int)Math.Floor(at.Y));
    }

    /// <summary>
    /// Arrow keys with the Move tool, or on the active shape: 1 pixel, 10 with Shift. Not with selected
    /// pixels: the Move tool moves those, not the layer.
    /// </summary>
    private bool NudgeKey(DocumentWorkspace ws, KeyEventArgs e)
    {
        int distance = e.KeyModifiers switch { KeyModifiers.None => 1, KeyModifiers.Shift => 10, _ => 0 };
        var (dx, dy) = e.Key switch
        {
            Key.Left => (-distance, 0),
            Key.Right => (distance, 0),
            Key.Up => (0, -distance),
            Key.Down => (0, distance),
            _ => (0, 0)
        };
        if ((dx, dy) == (0, 0) || _layerMove is not null || _shapeDrag != ShapeDrag.None) return false;
        bool moves = Tool == CanvasTool.MoveLayer
            ? !ws.Selection.HasSelection || ws.Document.ActiveNode is not Layer { IsDrawn: false }
            : ShapeWithHandles(ws) is not null;
        return moves && ws.Nudge(dx, dy);
    }

    // --- Shape and Photo tools ---

    /// <summary>
    /// The active layer when its handles show: a photo with the Photo tool, a shape of the kind chosen in
    /// the options bar with the Shape tool.
    /// </summary>
    private Layer? ShapeWithHandles(DocumentWorkspace ws)
    {
        if (ws.IsTransforming || ws.Document.ActiveLayer is not { Shape: { } shape } layer) return null;
        bool isMine = layer.IsPhoto
            ? Tool == CanvasTool.Photo
            : Tool == CanvasTool.Shape && shape.Content.Kind == ShapeTemplate.Kind;
        return isMine && DocumentWorkspace.IsShown(layer) ? layer : null;
    }

    /// <summary>
    /// A handle of the active shape or photo: change it. Then, with the Shape tool, a drag draws a new shape
    /// (also over another one), a click picks the shape there, and Ctrl moves it. The Photo tool draws
    /// nothing: it moves the photo under the pointer.
    /// </summary>
    private void PressShape(DocumentWorkspace ws, Point p, KeyModifiers modifiers)
    {
        _shapePress = p;
        var doc = _shapePressInDoc = ToDoc(ws, p);
        var active = ShapeWithHandles(ws);
        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            MoveShapeUnder(ws, active, doc);
            return;
        }
        if (active is not null && ShapeHandleUnder(ws, active, p) is { } handle)
        {
            _shapeHandle = handle;
            var at = PlacedShape.Of(active)!.Handles.ElementAt(handle);
            _shapeHandleOffset = new Point(at.X, at.Y) - doc;
            BeginShapeDrag(ws, active, ShapeDrag.Handle);
            return;
        }
        if (Tool == CanvasTool.Shape)
            _shapeDrag = ShapeDrag.Press;
        else if (active is not null && IsOnReframeHandle(ws, active, p))
            BeginShapeDrag(ws, active, ShapeDrag.Reframe);
        else
            MoveShapeUnder(ws, active, doc);
    }

    /// <summary>Start moving the shape (or photo, with its tool) at a document point: the active one first.</summary>
    private void MoveShapeUnder(DocumentWorkspace ws, Layer? active, Point doc)
    {
        double margin = ShapeClickMargin / ws.Zoom;
        var target = PlacedShape.Of(active)?.IsHit(doc.X, doc.Y, margin) == true
            ? active
            : ws.ShapeLayerAt(doc.X, doc.Y, margin, photos: Tool == CanvasTool.Photo);
        if (target is not null) BeginShapeDrag(ws, target, ShapeDrag.Move);
    }

    private void BeginShapeDrag(DocumentWorkspace ws, Layer layer, ShapeDrag drag)
    {
        if (!ws.BeginShapeEdit(layer)) return;
        _shapeAtPress = PlacedShape.Of(layer);
        _shapeDrag = drag;
        ShapePicked?.Invoke();
    }

    private void MoveShapePointer(DocumentWorkspace ws, Point p, KeyModifiers modifiers)
    {
        var doc = ToDoc(ws, p);
        var start = _shapePressInDoc;
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        try
        {
            if (_shapeDrag == ShapeDrag.Press &&
                Math.Max(Math.Abs(p.X - _shapePress.X), Math.Abs(p.Y - _shapePress.Y)) >= ShapeDragThreshold)
            {
                var template = ShapeTemplate;
                start = SnapPoint(ws, null, start);
                _shapeAtPress = PlacedShape.StartAt(template.Kind, template.Style, start.X, start.Y);
                _shapeHandle = PlacedShape.NewShapeHandle(template.Kind);
                _shapeHandleOffset = default;
                _shapeDrag = ShapeDrag.Handle;
                ws.BeginNewShape(_shapeAtPress);
            }

            switch (_shapeDrag)
            {
                case ShapeDrag.Handle:
                    var to = SnapPoint(ws, ws.Document.ActiveLayer, doc + _shapeHandleOffset, _shapeAtPress!.AxesOf(_shapeHandle));
                    var shape = _shapeAtPress.DragHandle(_shapeHandle, to.X, to.Y, constrain: shift);
                    ws.UpdateShape(shape);
                    // Shift can keep the corner away from where it would line up.
                    if (ws.Document.ActiveLayer is { } dragged && DocBox.Of(dragged) is { } box)
                    {
                        ShowLinesAt(
                            box,
                            shape.Outline.Any(c => Math.Abs(c.X - to.X) <= 0.5) ? to.X : null,
                            shape.Outline.Any(c => Math.Abs(c.Y - to.Y) <= 0.5) ? to.Y : null);
                    }
                    break;
                case ShapeDrag.Move:
                    var by = new Vector(Nearest(doc.X - start.X), Nearest(doc.Y - start.Y));
                    if (shift) by = OneDirection(by);
                    by = SnapMove(ws, ws.Document.ActiveLayer!, by, AxesOf(by, shift));
                    ws.UpdateShape(_shapeAtPress!.MovedBy(by.X, by.Y));
                    break;
                case ShapeDrag.Reframe:
                    ws.UpdateShape(_shapeAtPress!.MovePhoto(doc.X - start.X, doc.Y - start.Y));
                    break;
                case ShapeDrag.None:
                    Cursor = new Cursor(HoverCursor(ws, p, doc));
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Shape drag failed", ex);
            _shapeDrag = ShapeDrag.None;
            ws.CancelShapeEdit();
        }
    }

    private StandardCursorType HoverCursor(DocumentWorkspace ws, Point p, Point doc)
    {
        var active = ShapeWithHandles(ws);
        if (active is not null && ShapeHandleUnder(ws, active, p) is not null) return StandardCursorType.SizeAll;
        if (Tool == CanvasTool.Shape) return StandardCursorType.Cross;
        if (active is not null && IsOnReframeHandle(ws, active, p)) return StandardCursorType.Hand;
        return ws.ShapeLayerAt(doc.X, doc.Y, ShapeClickMargin / ws.Zoom, photos: true) is not null
            ? StandardCursorType.SizeAll
            : StandardCursorType.Arrow;
    }

    private void ReleaseShape(DocumentWorkspace? ws, Point p)
    {
        var drag = _shapeDrag;
        _shapeDrag = ShapeDrag.None;
        if (ws is null || drag == ShapeDrag.None) return;
        if (drag != ShapeDrag.Press)
        {
            ws.EndShapeEdit();
            return;
        }
        var doc = ToDoc(ws, p);
        if (ws.ShapeLayerAt(doc.X, doc.Y, ShapeClickMargin / ws.Zoom) is not { } layer) return;
        ws.SelectLayer(layer);
        ShapePicked?.Invoke();
    }

    private static int? ShapeHandleUnder(DocumentWorkspace ws, Layer layer, Point p)
    {
        int index = 0;
        foreach (var handle in PlacedShape.Of(layer)!.Handles)
        {
            var at = ToScreen(ws, handle);
            if (Math.Abs(at.X - p.X) <= ShapeClickMargin && Math.Abs(at.Y - p.Y) <= ShapeClickMargin) return index;
            index++;
        }
        return null;
    }

    private static void DrawShapeHandles(DrawingContext context, DocumentWorkspace ws, PlacedShape shape)
    {
        // Not over a stroke: it would hide the color of a thin one. That of an ellipse is elsewhere.
        if (!shape.Content.IsLine && (!shape.Content.Style.HasStroke || shape.Content.Kind == ShapeKind.Ellipse))
        {
            var outline = Polygon(ws, shape.Outline);
            context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 1), outline);
            context.DrawGeometry(null, new Pen(Brushes.DodgerBlue, 1) { DashStyle = new DashStyle([3, 3], 0) }, outline);
        }
        foreach (var handle in shape.Handles)
            DrawHandle(context, ToScreen(ws, handle));

        if (ReframeHandle(ws, shape) is not { } middle) return;
        var white = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255));
        context.DrawEllipse(white, new Pen(Brushes.DodgerBlue, 1.5), middle, ReframeRadius, ReframeRadius);
        context.DrawEllipse(Brushes.White, new Pen(Brushes.DodgerBlue, 1.5), middle, ReframeRadius / 2, ReframeRadius / 2);
    }

    /// <summary>
    /// Where the round handle that moves a photo inside its frame is: in the middle. None when the photo
    /// shows whole, or is too small on the screen to leave room around it.
    /// </summary>
    private static Point? ReframeHandle(DocumentWorkspace ws, PlacedShape shape)
    {
        var content = shape.Content;
        if (content.Photo?.CanMoveIn(content.Width, content.Height) != true ||
            Math.Min(content.Width, content.Height) * ws.Zoom < ReframeRadius * 4) return null;
        var corners = shape.Outline;
        return ToScreen(ws, ((corners[0].X + corners[2].X) / 2, (corners[0].Y + corners[2].Y) / 2));
    }

    private static bool IsOnReframeHandle(DocumentWorkspace ws, Layer layer, Point p) =>
        ReframeHandle(ws, PlacedShape.Of(layer)!) is { } middle && Point.Distance(middle, p) <= ReframeRadius + 1;

    private static void DrawHandle(DrawingContext context, Point center)
    {
        var handle = new Rect(center.X - 4, center.Y - 4, 8, 8);
        context.FillRectangle(Brushes.White, handle);
        context.DrawRectangle(null, new Pen(Brushes.DodgerBlue, 1), handle);
    }

    // --- Text tool ---

    /// <summary>
    /// Text being edited: click to place the caret, drag to select, double / triple click for a word /
    /// paragraph, drag an edge to change the width, Ctrl+drag to move. Anywhere else: a click on another
    /// text edits it, a click away ends the edit, and when none is open it starts a new text.
    /// </summary>
    private void PressText(DocumentWorkspace ws, Point p, PointerPressedEventArgs e)
    {
        _textPress = p;
        var doc = ToDoc(ws, p);
        bool wasEditing = false;
        if (ws.ActiveTextEdit is { } edit)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                _textDrag = TextDrag.Move;
                _textAnchorAtPress = new Point(edit.AnchorX, edit.AnchorY);
                _textAnchorOffset = _textAnchorAtPress - doc;
                edit.EndStep();
                return;
            }
            if (EdgeUnder(ws, edit, p) is { } right)
            {
                _textDrag = right ? TextDrag.RightEdge : TextDrag.LeftEdge;
                edit.EndStep();
                return;
            }
            if (edit.Contains(doc.X, doc.Y, TextMargin / ws.Zoom))
            {
                PlaceCaret(edit, doc, e);
                return;
            }
            ws.CommitTextEdit();
            wasEditing = true;
        }

        if (ws.TextLayerAt(doc.X, doc.Y) is { } layer && ws.BeginTextEdit(layer) && ws.ActiveTextEdit is { } opened)
        {
            PlaceCaret(opened, doc, e);
            return;
        }
        if (wasEditing) return;
        _textDrag = TextDrag.NewBox;
        _textBoxStart = _textBoxEnd = SnapPoint(ws, null, doc);
    }

    private void PlaceCaret(TextEditSession edit, Point doc, PointerPressedEventArgs e)
    {
        int index = edit.HitTest(doc.X, doc.Y);
        switch (e.ClickCount)
        {
            case 1:
                edit.MoveCaret(index, extend: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                _textDrag = TextDrag.Select;
                break;
            case 2:
                edit.SelectWordAt(index);
                break;
            default:
                edit.SelectParagraphAt(index);
                break;
        }
    }

    private void MoveTextPointer(DocumentWorkspace ws, Point p)
    {
        var doc = ToDoc(ws, p);
        var edit = ws.ActiveTextEdit;
        switch (_textDrag)
        {
            case TextDrag.NewBox:
                _textBoxEnd = SnapPoint(ws, null, doc);
                InvalidateVisual();
                break;
            case TextDrag.Select when edit is not null:
                if (edit.HitTest(doc.X, doc.Y) is var index && index != edit.Caret)
                    edit.MoveCaret(index, extend: true);
                break;
            case TextDrag.Move when edit is not null:
                var anchor = doc + _textAnchorOffset;
                var by = new Vector(Nearest(anchor.X - _textAnchorAtPress.X), Nearest(anchor.Y - _textAnchorAtPress.Y));
                by = SnapMove(ws, edit.Layer, by);
                edit.MoveTo(Nearest(_textAnchorAtPress.X + by.X), Nearest(_textAnchorAtPress.Y + by.Y));
                InvalidateVisual();
                break;
            case TextDrag.LeftEdge or TextDrag.RightEdge when edit is not null:
                var side = SnapPoint(ws, edit.Layer, doc, edit.Matrix.IsIdentity ? SnapAxes.X : SnapAxes.None);
                edit.DragEdge(_textDrag == TextDrag.RightEdge, Math.Round(side.X), doc.Y);
                InvalidateVisual();
                break;
            default:
                Cursor = new Cursor(edit is not null && EdgeUnder(ws, edit, p) is not null
                    ? StandardCursorType.SizeWestEast
                    : StandardCursorType.Ibeam);
                break;
        }
    }

    private void ReleaseText(DocumentWorkspace? ws, Point p)
    {
        var drag = _textDrag;
        _textDrag = TextDrag.None;
        if (ws is null || drag == TextDrag.None) return;
        ws.ActiveTextEdit?.EndStep();
        if (drag != TextDrag.NewBox) return;

        try
        {
            var (a, b) = (_textBoxStart, _textBoxEnd);
            if (Math.Abs(p.X - _textPress.X) >= TextBoxDragThreshold)
            {
                double left = Math.Round(Math.Min(a.X, b.X));
                ws.BeginNewText(TextStyle, left, Math.Round(Math.Min(a.Y, b.Y)), (float)Math.Max(1, Math.Round(Math.Max(a.X, b.X)) - left));
            }
            else
            {
                // The first line is centered on the click, like the text cursor.
                float line = TextLayout.Create(new TextContent("", TextStyle)).Frame.Height;
                ws.BeginNewText(TextStyle, Math.Round(a.X), Math.Round(ToDoc(ws, _textPress).Y - line / 2), 0);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("New text failed", ex);
            ws.CancelTextEdit();
        }
        InvalidateVisual();
    }

    /// <summary>The edge handle under the pointer: true = right, false = left, null = none.</summary>
    private static bool? EdgeUnder(DocumentWorkspace ws, TextEditSession edit, Point p)
    {
        foreach (bool right in new[] { true, false })
        {
            var (x, y) = edit.EdgeHandle(right);
            var handle = ToScreen(ws, (x, y));
            if (Math.Abs(handle.X - p.X) <= 6 && Math.Abs(handle.Y - p.Y) <= 6) return right;
        }
        return null;
    }

    /// <summary>Caret, editing and shortcut keys. False for keys left to type a character or to the window.</summary>
    private bool HandleTextKey(DocumentWorkspace ws, TextEditSession text, KeyEventArgs e)
    {
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        // Ctrl+Alt is AltGr, which types characters (@, €, # on a French keyboard).
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) && !alt;
        switch (e.Key)
        {
            case Key.Left: text.MoveLeft(ctrl, shift); return true;
            case Key.Right: text.MoveRight(ctrl, shift); return true;
            case Key.Up: text.MoveLine(-1, shift); return true;
            case Key.Down: text.MoveLine(1, shift); return true;
            case Key.Home: text.MoveHome(ctrl, shift); return true;
            case Key.End: text.MoveEnd(ctrl, shift); return true;
            case Key.Back: text.Backspace(ctrl); return true;
            case Key.Delete when shift: RunTextAction(TextEditAction.Cut); return true;
            case Key.Delete: text.Delete(ctrl); return true;
            case Key.Insert when shift: RunTextAction(TextEditAction.Paste); return true;
            case Key.Tab when !ctrl && !alt: text.Insert("\t"); return true;
            case Key.Enter when ctrl:
            case Key.Escape: ws.CommitTextEdit(); return true;
            case Key.Enter: text.NewParagraph(); return true;
        }
        if (!ctrl) return false;
        switch (e.Key)
        {
            case Key.A: RunTextAction(TextEditAction.SelectAll); return true;
            case Key.C: RunTextAction(TextEditAction.Copy); return true;
            case Key.X: RunTextAction(TextEditAction.Cut); return true;
            case Key.V: RunTextAction(TextEditAction.Paste); return true;
            case Key.Z when shift: text.Redo(); return true;
            case Key.Z: text.Undo(); return true;
            case Key.Y: text.Redo(); return true;
            default: return false;
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (Workspace?.ActiveTextEdit is { } text && !string.IsNullOrEmpty(e.Text))
        {
            text.Insert(e.Text);
            e.Handled = true;
        }
        base.OnTextInput(e);
    }

    /// <summary>
    /// The characters last copied, with their styles and bullets (the clipboard itself only gets the plain
    /// text), and the resolution of their document. Shared by all the documents.
    /// </summary>
    private static (TextContent Text, double Dpi)? _copiedText;

    /// <summary>Paste with styles what was copied here, else plain text.</summary>
    private static void PasteText(DocumentWorkspace ws, TextEditSession text, string pasted)
    {
        if (_copiedText is not { } copied || copied.Text.Text != TextEditSession.Clean(pasted))
            text.Insert(pasted);
        else if (copied.Dpi == ws.Document.Dpi)
            text.Insert(copied.Text);
        else
            text.Insert(copied.Text.Scaled(ws.Document.Dpi / copied.Dpi) ?? copied.Text); // same size in points
    }

    /// <summary>Clipboard and selection commands on the text being edited.</summary>
    public async void RunTextAction(TextEditAction action)
    {
        if (Workspace is not { ActiveTextEdit: { } text } ws) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            switch (action)
            {
                case TextEditAction.SelectAll:
                    text.SelectAll();
                    break;
                case TextEditAction.Copy or TextEditAction.Cut when text.HasSelection && clipboard is not null:
                    _copiedText = (text.CopySelection(), ws.Document.Dpi);
                    await clipboard.SetTextAsync(text.SelectedText);
                    // Here and below: the edit may have ended while the clipboard was busy.
                    if (action == TextEditAction.Cut && ReferenceEquals(Workspace?.ActiveTextEdit, text))
                        text.DeleteSelection();
                    break;
                case TextEditAction.Paste when clipboard is not null:
                    if (await clipboard.TryGetTextAsync() is { Length: > 0 } pasted && ReferenceEquals(Workspace?.ActiveTextEdit, text))
                        PasteText(ws, text, pasted);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"Text {action} failed", ex);
        }
    }

    private bool CaretIsOn => (Environment.TickCount64 - _caretShownAt) / CaretBlinkMilliseconds % 2 == 0;

    /// <summary>Frame, edge handles, selected characters and caret of the text being edited.</summary>
    private void DrawTextEdit(DrawingContext context, DocumentWorkspace ws, TextEditSession edit)
    {
        var frame = Polygon(ws, edit.Quad(edit.Layout.Frame));
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 1), frame);
        context.DrawGeometry(null, new Pen(Brushes.DodgerBlue, 1) { DashStyle = new DashStyle([3, 3], 0) }, frame);

        var highlight = new SolidColorBrush(Color.FromArgb(110, 0x33, 0x99, 0xFF));
        foreach (var rect in edit.Layout.RangeRects(edit.SelectionStart, edit.SelectionEnd))
            context.DrawGeometry(highlight, null, Polygon(ws, edit.Quad(rect)));

        foreach (bool right in new[] { false, true })
            DrawHandle(context, ToScreen(ws, edit.EdgeHandle(right)));

        _caretVisible = CaretIsOn;
        if (!_caretVisible) return;
        var (top, bottom) = edit.CaretLine();
        // White around black: visible on any color.
        context.DrawLine(new Pen(Brushes.White, 3), ToScreen(ws, top), ToScreen(ws, bottom));
        context.DrawLine(new Pen(Brushes.Black, 1), ToScreen(ws, top), ToScreen(ws, bottom));
    }

    /// <summary>Text box being dragged out.</summary>
    private void DrawNewTextBox(DrawingContext context)
    {
        if (Workspace is not { } ws) return;
        var box = new Rect(
            ToScreen(ws, (_textBoxStart.X, _textBoxStart.Y)), ToScreen(ws, (_textBoxEnd.X, _textBoxEnd.Y))).Normalize();
        if (box.Width < TextBoxDragThreshold) return;
        context.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 1), box);
        context.DrawRectangle(null, new Pen(Brushes.DodgerBlue, 1) { DashStyle = new DashStyle([3, 3], 0) }, box);
    }

    private static StreamGeometry Polygon(DocumentWorkspace ws, (double X, double Y)[] corners)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(ToScreen(ws, corners[0]), isFilled: true);
        for (int i = 1; i < corners.Length; i++)
            g.LineTo(ToScreen(ws, corners[i]));
        g.EndFigure(isClosed: true);
        return geometry;
    }

    private static Point ToDoc(DocumentWorkspace ws, Point screen) =>
        new((screen.X - ws.PanX) / ws.Zoom, (screen.Y - ws.PanY) / ws.Zoom);

    private static Point ToScreen(DocumentWorkspace ws, (double X, double Y) doc) =>
        new(ws.PanX + doc.X * ws.Zoom, ws.PanY + doc.Y * ws.Zoom);

    /// <summary>The next corner: the pointer, or with Shift its side snapped to 45°.</summary>
    private Point LassoPoint(Point docPoint, KeyModifiers modifiers)
    {
        if (!modifiers.HasFlag(KeyModifiers.Shift) || _lassoCorners.Count == 0) return docPoint;
        var last = _lassoCorners[^1];
        var (x, y) = PolygonSelection.Constrain45((last.X, last.Y), (docPoint.X, docPoint.Y));
        return new Point(x, y);
    }

    private bool NearLassoStart(DocumentWorkspace ws, Point screen)
    {
        if (_lassoCorners.Count < 3) return false;
        var start = _lassoCorners[0];
        double dx = start.X * ws.Zoom + ws.PanX - screen.X;
        double dy = start.Y * ws.Zoom + ws.PanY - screen.Y;
        return dx * dx + dy * dy <= LassoCloseRadius * LassoCloseRadius;
    }

    /// <summary>Close the polygon and combine it into the selection (one undo step).</summary>
    private void CloseLasso(DocumentWorkspace ws)
    {
        var corners = _lassoCorners.Select(c => (c.X, c.Y)).ToList();
        _lassoCorners.Clear();
        if (corners.Count >= 3)
        {
            try
            {
                var picked = PolygonSelection.Rasterize(corners, LassoAntiAlias, ws.Document.Width, ws.Document.Height);
                ws.ApplySelection(picked, _lassoMode, "Polygonal Lasso");
            }
            catch (Exception ex)
            {
                AppLog.Error("Polygonal Lasso failed", ex);
            }
        }
        InvalidateVisual();
        StatusChanged?.Invoke();
    }

    private void CancelLasso()
    {
        if (_lassoCorners.Count == 0) return;
        _lassoCorners.Clear();
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        EndMaskStroke(Workspace); // e.g. the window lost focus mid-stroke
        if (_shapeDrag != ShapeDrag.None)
        {
            _shapeDrag = ShapeDrag.None;
            Workspace?.EndShapeEdit();
            EndSnapping();
        }
        if (_layerMove is not null)
        {
            EndLayerMove(Workspace);
            EndSnapping();
        }
        if (_guideDrag is not null) CancelGuideDrag();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        _brushHover = null;
        _hovered = null;
        InvalidateVisual();
        base.OnPointerExited(e);
    }

    private void EndMaskStroke(DocumentWorkspace? ws)
    {
        if (!_maskPainting) return;
        _maskPainting = false;
        ws?.EndMaskStroke();
        MaskStrokeFinished?.Invoke();
    }

    private SelectionCombineMode CombineModeFrom(KeyModifiers mods)
    {
        bool shift = mods.HasFlag(KeyModifiers.Shift);
        bool alt = mods.HasFlag(KeyModifiers.Alt);
        return (shift, alt) switch
        {
            (true, true) => SelectionCombineMode.Intersect,
            (true, false) => SelectionCombineMode.Add,
            (false, true) => SelectionCombineMode.Subtract,
            _ => SelectionMode
        };
    }

    /// <summary>Combine the dragged marquee into the selection (a click without drag adds nothing).</summary>
    private void ApplyMarquee(DocumentWorkspace ws)
    {
        var marquee = new SelectionState();
        marquee.Set(_selStartX, _selStartY, _selCurX - _selStartX, _selCurY - _selStartY);
        marquee.ClampToDocument(ws.Document.Width, ws.Document.Height);
        if (marquee.HasSelection)
            ws.Selection.Combine(marquee, _selectMode);
    }

    private void UpdateCursorDoc(Point p)
    {
        PointerPosition = p;
        if (Workspace is null) return;
        (CursorDocX, CursorDocY) = Workspace.ScreenToDocument(p.X, p.Y);
        StatusChanged?.Invoke();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)), new Rect(Bounds.Size));

        var ws = Workspace;
        if (ws is null) return;

        EnsureBitmap(ws);
        if (_bitmap is null) return;

        DrawCheckerboard(context, ws);

        var dest = new Rect(ws.PanX, ws.PanY, ws.Document.Width * ws.Zoom, ws.Document.Height * ws.Zoom);
        var renderOpts = new RenderOptions
        {
            BitmapInterpolationMode = ws.Zoom >= 4.0
                ? BitmapInterpolationMode.None
                : BitmapInterpolationMode.HighQuality
        };
        using (context.PushRenderOptions(renderOpts))
        {
            context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), dest);
        }

        if (_floatingBitmap is not null && _floatingPixels is not null && ws.Selection.HasSelection)
            DrawFloatingSelection(context, ws);

        DrawGuides(context, ws);

        if (ws.IsTransforming && ws.ActiveTransform is { } session)
            DrawTransformOverlay(context, ws, session);
        else if (ws.IsEditingSelection && ws.ActiveSelectionEdit is { } edit)
            DrawSelectionEditOverlay(context, ws, edit);
        else if (ws.Selection.HasSelection)
            DrawMarchingAnts(context, ws);

        if (ws.ActiveTextEdit is { } text)
            DrawTextEdit(context, ws, text);
        if (_textDrag == TextDrag.NewBox)
            DrawNewTextBox(context);
        if (ShapeWithHandles(ws) is { } shapeLayer)
            DrawShapeHandles(context, ws, PlacedShape.Of(shapeLayer)!);
        DrawLayerFrames(context, ws);

        if (_selecting || _objectDragging)
            DrawMarquee(context, ws);

        if (_lassoCorners.Count > 0)
            DrawLasso(context, ws);

        if (Tool == CanvasTool.MaskBrush && _brushHover is { } brushAt && !ws.IsTransforming)
            DrawBrushOutline(context, ws, brushAt);
        DrawSnapLines(context, ws);
    }

    /// <summary>Brush size circle (black and white, visible on any image); a cross when it gets tiny.</summary>
    private void DrawBrushOutline(DrawingContext context, DocumentWorkspace ws, Point center)
    {
        var dark = new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), 1);
        var light = new Pen(new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)), 1);
        double r = MaskBrush.Size / 2 * ws.Zoom;
        if (r >= 3)
        {
            context.DrawEllipse(null, dark, center, r + 0.5, r + 0.5);
            context.DrawEllipse(null, light, center, r - 0.5, r - 0.5);
        }
        if (r < 6)
        {
            context.DrawLine(dark, center + new Vector(-6, 0.5), center + new Vector(6, 0.5));
            context.DrawLine(dark, center + new Vector(0.5, -6), center + new Vector(0.5, 6));
            context.DrawLine(light, center + new Vector(-5, -0.5), center + new Vector(5, -0.5));
            context.DrawLine(light, center + new Vector(-0.5, -5), center + new Vector(-0.5, 5));
        }
    }

    private void DrawFloatingSelection(DrawingContext context, DocumentWorkspace ws)
    {
        if (_floatingBitmap is null || _floatingPixels is null) return;

        var sel = ws.Selection;
        var dest = new Rect(
            ws.PanX + sel.X * ws.Zoom,
            ws.PanY + sel.Y * ws.Zoom,
            sel.Width * ws.Zoom,
            sel.Height * ws.Zoom);
        var renderOpts = new RenderOptions
        {
            BitmapInterpolationMode = ws.Zoom >= 4.0
                ? BitmapInterpolationMode.None
                : BitmapInterpolationMode.HighQuality
        };
        using (context.PushRenderOptions(renderOpts))
        {
            context.DrawImage(
                _floatingBitmap,
                new Rect(0, 0, _floatingBitmap.PixelSize.Width, _floatingBitmap.PixelSize.Height),
                dest);
        }
    }

    private void EnsureBitmap(DocumentWorkspace ws)
    {
        // GetComposite is cached: selection, zoom and pan changes reuse the uploaded bitmap;
        // only a recomputed composite (new CompositeVersion) is copied again.
        var composite = ws.GetComposite();
        var size = new PixelSize(composite.Width, composite.Height);
        if (_bitmap is not null && _bitmap.PixelSize == size &&
            ReferenceEquals(_bitmapWorkspace, ws) && _bitmapVersion == ws.CompositeVersion)
            return;

        if (_bitmap is null || _bitmap.PixelSize != size)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(size, new Vector(96, 96), Avalonia.Platform.PixelFormat.Rgba8888,
                Avalonia.Platform.AlphaFormat.Unpremul);
        }

        using (var fb = _bitmap.Lock())
            composite.CopyTo(fb.Address, fb.RowBytes);

        _bitmapWorkspace = ws;
        _bitmapVersion = ws.CompositeVersion;
    }

    private const int CheckerLight = unchecked((int)0xFF555555);
    private const int CheckerDark = unchecked((int)0xFF3A3A3A);
    private WriteableBitmap? _checkerBitmap;
    private (int x, int y, int w, int h, double scale, double cell, double panX, double panY) _checkerKey;

    /// <summary>
    /// Transparency checkerboard (8 document px cells, at least 2 screen px) under the visible part
    /// of the document. Rendered into a cached bitmap at device resolution and rebuilt only when
    /// zoom, pan or size change — redrawing it cell by cell cost tens of thousands of rectangles per frame.
    /// </summary>
    private void DrawCheckerboard(DrawingContext context, DocumentWorkspace ws)
    {
        double z = ws.Zoom;
        var docRect = new Rect(ws.PanX, ws.PanY, ws.Document.Width * z, ws.Document.Height * z);
        var visible = docRect.Intersect(new Rect(Bounds.Size));
        if (visible.Width <= 0 || visible.Height <= 0) return;

        int x0 = (int)Math.Floor(visible.X);
        int y0 = (int)Math.Floor(visible.Y);
        int w = (int)Math.Ceiling(visible.Right) - x0;
        int h = (int)Math.Ceiling(visible.Bottom) - y0;
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        double cell = Math.Max(2, 8 * z);

        var key = (x0, y0, w, h, scale, cell, ws.PanX, ws.PanY);
        if (_checkerBitmap is null || _checkerKey != key)
        {
            RenderCheckerboard(x0, y0, w, h, scale, cell, ws.PanX, ws.PanY);
            _checkerKey = key;
        }

        using (context.PushClip(visible))
            context.DrawImage(_checkerBitmap!,
                new Rect(0, 0, _checkerBitmap!.PixelSize.Width, _checkerBitmap.PixelSize.Height),
                new Rect(x0, y0, w, h));
    }

    private void RenderCheckerboard(int x0, int y0, int w, int h, double scale, double cell, double panX, double panY)
    {
        int pw = Math.Max(1, (int)Math.Ceiling(w * scale));
        int ph = Math.Max(1, (int)Math.Ceiling(h * scale));
        if (_checkerBitmap is null || _checkerBitmap.PixelSize != new PixelSize(pw, ph))
        {
            _checkerBitmap?.Dispose();
            _checkerBitmap = new WriteableBitmap(new PixelSize(pw, ph), new Vector(96 * scale, 96 * scale),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        }

        // Cell index of each device-pixel column, measured from the document origin on screen.
        var columnCell = new int[pw];
        for (int px = 0; px < pw; px++)
            columnCell[px] = (int)Math.Floor((x0 + (px + 0.5) / scale - panX) / cell);

        var row = new int[pw];
        using var fb = _checkerBitmap.Lock();
        for (int py = 0; py < ph; py++)
        {
            int rowCell = (int)Math.Floor((y0 + (py + 0.5) / scale - panY) / cell);
            for (int px = 0; px < pw; px++)
                row[px] = ((columnCell[px] + rowCell) & 1) == 0 ? CheckerDark : CheckerLight;
            System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + py * fb.RowBytes, pw);
        }
    }

    private void DrawTransformOverlay(DrawingContext context, DocumentWorkspace ws, FreeTransformSession session)
    {
        var corners = session.GetCorners();
        var pts = corners.Select(c => new Point(c.x * ws.Zoom + ws.PanX, c.y * ws.Zoom + ws.PanY)).ToArray();

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(pts[0], false);
            g.LineTo(pts[1]);
            g.LineTo(pts[2]);
            g.LineTo(pts[3]);
            g.EndFigure(true);
        }

        context.DrawGeometry(null, new Pen(Brushes.Black, 1), geo);
        context.DrawGeometry(null, new Pen(Brushes.White, 1)
        {
            DashStyle = new DashStyle(new double[] { 4, 4 }, _antsPhase)
        }, geo);

        TransformHandle[] handles =
        [
            TransformHandle.NW, TransformHandle.N, TransformHandle.NE,
            TransformHandle.E, TransformHandle.SE, TransformHandle.S,
            TransformHandle.SW, TransformHandle.W
        ];

        foreach (var h in handles)
        {
            var (dx, dy) = session.GetHandleDocPoint(h);
            double sx = dx * ws.Zoom + ws.PanX;
            double sy = dy * ws.Zoom + ws.PanY;
            var rect = new Rect(sx - 4, sy - 4, 8, 8);
            context.FillRectangle(Brushes.White, rect);
            context.DrawRectangle(null, new Pen(Brushes.Black, 1), rect);
        }

        // Pivot marker
        var (cx, cy) = session.GetHandleDocPoint(TransformHandle.Move);
        double px = cx * ws.Zoom + ws.PanX;
        double py = cy * ws.Zoom + ws.PanY;
        context.DrawLine(new Pen(Brushes.White, 1), new Point(px - 5, py), new Point(px + 5, py));
        context.DrawLine(new Pen(Brushes.White, 1), new Point(px, py - 5), new Point(px, py + 5));
        context.DrawLine(new Pen(Brushes.Black, 1), new Point(px - 5, py + 1), new Point(px + 5, py + 1));
    }

    private void DrawMarchingAnts(DrawingContext context, DocumentWorkspace ws)
    {
        var sel = ws.Selection;
        var bounds = DocToScreen(ws, sel.X, sel.Y, sel.Width, sel.Height);
        if (sel.IsRectangular)
        {
            DrawAntsRect(context, bounds);
            return;
        }

        var geometry = GetOutlineGeometry(ws);
        if (geometry is null)
        {
            // Nothing is ≥ 50% selected (very soft mask): show the bounds instead.
            DrawAntsRect(context, bounds);
            return;
        }

        context.DrawGeometry(null, new Pen(Brushes.Black, 1), geometry);
        context.DrawGeometry(null, new Pen(Brushes.White, 1)
        {
            DashStyle = new DashStyle(new double[] { 4, 4 }, _antsPhase)
        }, geometry);
    }

    /// <summary>
    /// Outline of a masked selection in screen coordinates. Segments are recomputed only when the
    /// shape changes (not while it is dragged); the geometry is rebuilt when position, zoom or pan change.
    /// </summary>
    private StreamGeometry? GetOutlineGeometry(DocumentWorkspace ws)
    {
        var sel = ws.Selection;
        int cellSize = OutlineCellSize(ws.Zoom);
        if (!ReferenceEquals(_outlineSelection, sel) || _outlineShapeVersion != sel.ShapeVersion ||
            _outlineCellSize != cellSize)
        {
            _outlineSegments = SelectionContour.Build(sel, cellSize)
                .Select(s => new ContourSegment(s.X0 - sel.X, s.Y0 - sel.Y, s.X1 - sel.X, s.Y1 - sel.Y))
                .ToList();
            _outlineSelection = sel;
            _outlineShapeVersion = sel.ShapeVersion;
            _outlineCellSize = cellSize;
            _outlineGeometry = null;
        }
        if (_outlineSegments.Count == 0)
            return null;

        var view = (sel.X, sel.Y, ws.Zoom, ws.PanX, ws.PanY, Bounds.Size);
        if (_outlineGeometry is not null && _outlineView == view)
            return _outlineGeometry;

        // Only segments on screen go into the geometry (zoomed-in fragmented selections).
        double ox = ws.PanX + sel.X * ws.Zoom;
        double oy = ws.PanY + sel.Y * ws.Zoom;
        double right = Bounds.Width + 1;
        double bottom = Bounds.Height + 1;
        int visible = 0;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            foreach (var s in _outlineSegments)
            {
                double x0 = ox + s.X0 * ws.Zoom, y0 = oy + s.Y0 * ws.Zoom;
                double x1 = ox + s.X1 * ws.Zoom, y1 = oy + s.Y1 * ws.Zoom;
                if (Math.Max(x0, x1) < -1 || Math.Min(x0, x1) > right ||
                    Math.Max(y0, y1) < -1 || Math.Min(y0, y1) > bottom)
                    continue;
                g.BeginFigure(new Point(x0, y0), false);
                g.LineTo(new Point(x1, y1));
                g.EndFigure(false);
                visible++;
            }
        }
        _outlineGeometry = geometry;
        _outlineView = view;
        _outlineVisibleCount = visible;
        return geometry;
    }

    /// <summary>Zoomed out, trace the outline on cells of about one screen pixel (power of two).</summary>
    private static int OutlineCellSize(double zoom)
    {
        int cell = 1;
        while (cell < 64 && cell * 2 <= 1.0 / zoom)
            cell *= 2;
        return cell;
    }

    /// <summary>Rectangle being dragged with Rectangular Selection.</summary>
    private void DrawMarquee(DrawingContext context, DocumentWorkspace ws)
    {
        int x0 = Math.Min(_selStartX, _selCurX);
        int y0 = Math.Min(_selStartY, _selCurY);
        int w = Math.Abs(_selCurX - _selStartX);
        int h = Math.Abs(_selCurY - _selStartY);
        if (w == 0 || h == 0) return;
        DrawAntsRect(context, DocToScreen(ws, x0, y0, w, h));
    }

    /// <summary>The polygon so far, the side following the pointer, and a ring on the first corner when a click there closes it.</summary>
    private void DrawLasso(DrawingContext context, DocumentWorkspace ws)
    {
        Point Screen(Point doc) => new(ws.PanX + doc.X * ws.Zoom, ws.PanY + doc.Y * ws.Zoom);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(Screen(_lassoCorners[0]), isFilled: false);
            for (int i = 1; i < _lassoCorners.Count; i++)
                g.LineTo(Screen(_lassoCorners[i]));
            g.LineTo(Screen(_lassoPointer));
            g.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, new Pen(Brushes.Black, 1), geometry);
        context.DrawGeometry(null, new Pen(Brushes.White, 1)
        {
            DashStyle = new DashStyle(new double[] { 4, 4 }, _antsPhase)
        }, geometry);

        var start = Screen(_lassoCorners[0]);
        var pointer = Screen(_lassoPointer);
        double dx = start.X - pointer.X, dy = start.Y - pointer.Y;
        if (_lassoCorners.Count >= 3 && dx * dx + dy * dy <= LassoCloseRadius * LassoCloseRadius)
        {
            context.DrawEllipse(null, new Pen(Brushes.Black, 3), start, LassoCloseRadius - 1, LassoCloseRadius - 1);
            context.DrawEllipse(null, new Pen(Brushes.White, 1.5), start, LassoCloseRadius - 1, LassoCloseRadius - 1);
        }
    }

    private void DrawAntsRect(DrawingContext context, Rect rect)
    {
        context.DrawRectangle(null, new Pen(Brushes.Black, 1), rect);
        context.DrawRectangle(null, new Pen(Brushes.White, 1)
        {
            DashStyle = new DashStyle(new double[] { 4, 4 }, _antsPhase)
        }, rect);
    }

    private static Rect DocToScreen(DocumentWorkspace ws, double x, double y, double width, double height) =>
        new(ws.PanX + x * ws.Zoom, ws.PanY + y * ws.Zoom, width * ws.Zoom, height * ws.Zoom);

    private void DrawSelectionEditOverlay(DrawingContext context, DocumentWorkspace ws, SelectionEditSession edit)
    {
        DrawMarchingAnts(context, ws);

        TransformHandle[] handles =
        [
            TransformHandle.NW, TransformHandle.N, TransformHandle.NE,
            TransformHandle.E, TransformHandle.SE, TransformHandle.S,
            TransformHandle.SW, TransformHandle.W
        ];

        foreach (var h in handles)
        {
            var (dx, dy) = edit.GetHandleDocPoint(h);
            double sx = dx * ws.Zoom + ws.PanX;
            double sy = dy * ws.Zoom + ws.PanY;
            var rect = new Rect(sx - 4, sy - 4, 8, 8);
            context.FillRectangle(Brushes.White, rect);
            context.DrawRectangle(null, new Pen(Brushes.DodgerBlue, 1), rect);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _antsTimer?.Stop();
        _bitmap?.Dispose();
        _bitmap = null;
        _bitmapWorkspace = null;
        _checkerBitmap?.Dispose();
        _checkerBitmap = null;
        ClearFloatingState();
        base.OnDetachedFromVisualTree(e);
    }
}
