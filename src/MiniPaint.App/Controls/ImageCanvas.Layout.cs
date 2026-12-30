using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using MiniPaint.Core.Document;
using MiniPaint.Core.Layout;

namespace MiniPaint.App.Controls;

/// <summary>Guides, and snapping of what is dragged.</summary>
public sealed partial class ImageCanvas
{
    /// <summary>Things snap from this many screen pixels.</summary>
    private const double SnapDistance = 6;

    /// <summary>Screen pixels on each side of a guide where it can be grabbed.</summary>
    private const double GuideGrabDistance = 4;

    private static readonly Pen GuidePen = new(new SolidColorBrush(Color.FromRgb(0, 200, 255)));
    private static readonly Pen SnapPen = new(new SolidColorBrush(Color.FromRgb(255, 0, 170)));

    /// <summary>Show the guides; hidden, they do not attract anything either.</summary>
    public static readonly StyledProperty<bool> ShowGuidesProperty =
        AvaloniaProperty.Register<ImageCanvas, bool>(nameof(ShowGuides), true);

    /// <summary>What is dragged lines up with the guides, the page and the other layers.</summary>
    public static readonly StyledProperty<bool> SnapEnabledProperty =
        AvaloniaProperty.Register<ImageCanvas, bool>(nameof(SnapEnabled), true);

    public bool ShowGuides
    {
        get => GetValue(ShowGuidesProperty);
        set => SetValue(ShowGuidesProperty, value);
    }

    public bool SnapEnabled
    {
        get => GetValue(SnapEnabledProperty);
        set => SetValue(SnapEnabledProperty, value);
    }

    /// <summary>Where the pointer is over the canvas (for the rulers).</summary>
    public Point PointerPosition { get; private set; }

    // --- Snapping ---

    /// <summary>What the drag in progress snaps to, and what is dragged as it was at the start.</summary>
    private Snapper? _snapper;
    private DocBox? _snapBox;
    private IReadOnlyList<SnapLine> _snapLines = [];

    /// <summary>
    /// The snapping of the drag in progress, set up by its first move (<paramref name="moving"/> must still
    /// be where it was). Null when snapping is off.
    /// </summary>
    private Snapper? SnapperFor(DocumentWorkspace ws, LayerNode? moving, bool layers = true)
    {
        if (!SnapEnabled) return null;
        if (_snapper is null)
        {
            _snapper = Snapper.Create(ws.Document, moving, ShowGuides, layers);
            _snapBox = moving is null ? null : DocBox.Of(moving);
        }
        return _snapper;
    }

    private void EndSnapping()
    {
        _snapper = null;
        _snapBox = null;
        if (_snapLines.Count == 0) return;
        _snapLines = [];
        InvalidateVisual();
    }

    /// <summary>A layer or group dragged by a document distance: the distance that lines it up.</summary>
    private Vector SnapMove(DocumentWorkspace ws, LayerNode moving, Vector by, SnapAxes axes = SnapAxes.Both)
    {
        if (by == default)
        {
            _snapLines = []; // a click, or back at the start: nothing jumps
            return by;
        }
        if (SnapperFor(ws, moving) is not { } snapper || _snapBox is not { } box) return by;
        var (dx, dy) = snapper.Move(box, by.X, by.Y, SnapDistance / ws.Zoom, axes);
        _snapLines = snapper.LinesOf(box.MovedBy(dx, dy));
        return new Vector(dx, dy);
    }

    /// <summary>A corner or side dragged to a document point: the point that lines it up.</summary>
    /// <param name="moving">The layer it belongs to; null for something new.</param>
    private Point SnapPoint(
        DocumentWorkspace ws, LayerNode? moving, Point to, SnapAxes axes = SnapAxes.Both, bool layers = true)
    {
        if (SnapperFor(ws, moving, layers) is not { } snapper) return to;
        var (x, y) = snapper.Point(to.X, to.Y, SnapDistance / ws.Zoom, axes);
        ShowLinesAt(new DocBox(x, y, x, y), axes.HasFlag(SnapAxes.X) ? x : null, axes.HasFlag(SnapAxes.Y) ? y : null);
        return new Point(x, y);
    }

    private void ShowLinesAt(DocBox box, double? x, double? y) => _snapLines = _snapper?.LinesAt(box, x, y) ?? [];

    private static SnapAxes AxesOf(Vector constrained, bool isConstrained) =>
        !isConstrained ? SnapAxes.Both : constrained.X != 0 ? SnapAxes.X : SnapAxes.Y;

    /// <summary>The nearest whole number, halves always up: a drag goes on by equal steps.</summary>
    private static double Nearest(double value) => Math.Floor(value + 0.5);

    /// <summary>Only the longer of the two directions (Shift).</summary>
    private static Vector OneDirection(Vector by) => Math.Abs(by.X) >= Math.Abs(by.Y) ? new Vector(by.X, 0) : new Vector(0, by.Y);

    // --- Guides ---

    /// <summary>A guide being dragged: a new one, or one of the document's (hidden there meanwhile).</summary>
    private sealed record GuideDrag(bool IsVertical, Guide? Original)
    {
        /// <summary>Null when it is off the page: released there, the guide is removed.</summary>
        public int? Position { get; set; } = Original?.Position;
    }

    private GuideDrag? _guideDrag;

    /// <summary>The guide being dragged, for the status bar: null position = off the page.</summary>
    public (bool IsVertical, int? Position)? DraggedGuide => _guideDrag is { } drag ? (drag.IsVertical, drag.Position) : null;

    /// <summary>Drag a new guide out of a ruler: the canvas takes over the pointer.</summary>
    public void DragNewGuide(bool vertical, PointerPressedEventArgs e)
    {
        if (Workspace is not { IsTransforming: false, IsEditingSelection: false } ws) return;
        Focus();
        ws.CommitTextEdit();
        EndSnapping();
        SetCurrentValue(ShowGuidesProperty, true);
        _guideDrag = new GuideDrag(vertical, null);
        e.Pointer.Capture(this);
        MoveGuide(ws, e.GetPosition(this));
    }

    private Guide? GuideUnder(DocumentWorkspace ws, Point p)
    {
        if (!ShowGuides) return null;
        Guide? best = null;
        double nearest = GuideGrabDistance;
        foreach (var guide in ws.Document.Guides)
        {
            double distance = Math.Abs(guide.IsVertical
                ? ws.PanX + guide.Position * ws.Zoom - p.X
                : ws.PanY + guide.Position * ws.Zoom - p.Y);
            if (distance > nearest) continue;
            nearest = distance;
            best = guide;
        }
        return best;
    }

    /// <summary>The Move tool on a guide: drag it.</summary>
    private bool PressGuide(DocumentWorkspace ws, Point p)
    {
        if (Tool != CanvasTool.MoveLayer || GuideUnder(ws, p) is not { } guide) return false;
        _guideDrag = new GuideDrag(guide.IsVertical, guide);
        InvalidateVisual();
        StatusChanged?.Invoke();
        return true;
    }

    private void MoveGuide(DocumentWorkspace ws, Point p)
    {
        var drag = _guideDrag!;
        var doc = ToDoc(ws, p);
        double at = drag.IsVertical ? doc.X : doc.Y;
        int size = drag.IsVertical ? ws.Document.Width : ws.Document.Height;
        double tolerance = SnapDistance / ws.Zoom;
        int position = (int)Math.Round(at);
        if (SnapEnabled)
        {
            _snapper ??= Snapper.Create(ws.Document, null, guides: false);
            position = _snapper.Guide(drag.IsVertical, at, tolerance) is { } aligned
                ? (int)Math.Round(aligned)
                : RulerScale.For(ws.Document.Dpi, ws.Zoom).RoundForGuide(at);
        }
        // On the page it stays on the page: the last ruler step can be just past the end.
        if (at >= 0 && at <= size) position = Math.Clamp(position, 0, size);
        bool overCanvas = new Rect(Bounds.Size).Contains(p);
        drag.Position = overCanvas && position >= 0 && position <= size ? position : null;
        Cursor = new Cursor(drag.IsVertical ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
        InvalidateVisual();
        StatusChanged?.Invoke();
    }

    private void ReleaseGuide(DocumentWorkspace? ws)
    {
        if (_guideDrag is not { } drag) return;
        _guideDrag = null;
        if (ws is not null)
        {
            var others = ws.Document.Guides.Where(g => g != drag.Original);
            if (drag.Position is { } position)
                ws.SetGuides(others.Append(new Guide(drag.IsVertical, position)), drag.Original is null ? "Add Guide" : "Move Guide");
            else if (drag.Original is not null)
                ws.SetGuides(others, "Remove Guide");
        }
        InvalidateVisual();
        StatusChanged?.Invoke();
    }

    private void CancelGuideDrag()
    {
        _guideDrag = null;
        EndSnapping();
        InvalidateVisual();
        StatusChanged?.Invoke();
    }

    // --- Drawing ---

    private void DrawGuides(DrawingContext context, DocumentWorkspace ws)
    {
        if (ShowGuides)
        {
            foreach (var guide in ws.Document.Guides)
            {
                if (guide != _guideDrag?.Original) DrawGuide(guide.IsVertical, guide.Position);
            }
        }
        if (_guideDrag is { Position: { } position } drag)
            DrawGuide(drag.IsVertical, position);

        // Across the whole view: a guide can be seen, and grabbed, beside the page too.
        void DrawGuide(bool vertical, int at)
        {
            double line = Math.Round((vertical ? ws.PanX : ws.PanY) + at * ws.Zoom) + 0.5;
            context.DrawLine(
                GuidePen,
                vertical ? new Point(line, 0) : new Point(0, line),
                vertical ? new Point(line, Bounds.Height) : new Point(Bounds.Width, line));
        }
    }

    private void DrawSnapLines(DrawingContext context, DocumentWorkspace ws)
    {
        foreach (var line in _snapLines)
        {
            double at = Math.Round((line.IsVertical ? ws.PanX : ws.PanY) + line.Position * ws.Zoom) + 0.5;
            double from = (line.IsVertical ? ws.PanY : ws.PanX) + line.From * ws.Zoom;
            double to = (line.IsVertical ? ws.PanY : ws.PanX) + line.To * ws.Zoom;
            context.DrawLine(
                SnapPen,
                line.IsVertical ? new Point(at, from) : new Point(from, at),
                line.IsVertical ? new Point(at, to) : new Point(to, at));
        }
    }
}
