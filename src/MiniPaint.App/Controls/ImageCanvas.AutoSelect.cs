using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using MiniPaint.Core.Document;
using MiniPaint.Core.Layout;

namespace MiniPaint.App.Controls;

/// <summary>Auto-Select of the Move tool: a click picks what is under the pointer.</summary>
public sealed partial class ImageCanvas
{
    /// <summary>The Move tool takes what is clicked, instead of the active layer. Ctrl does the opposite.</summary>
    public static readonly StyledProperty<bool> AutoSelectProperty =
        AvaloniaProperty.Register<ImageCanvas, bool>(nameof(AutoSelect), true);

    /// <summary>Auto-Select takes the whole group of what is clicked.</summary>
    public static readonly StyledProperty<bool> AutoSelectGroupsProperty =
        AvaloniaProperty.Register<ImageCanvas, bool>(nameof(AutoSelectGroups));

    private static readonly IPen ActiveFramePen = new Pen(Brushes.DodgerBlue, 1.5);
    private static readonly IPen HoverFramePen = new Pen(new SolidColorBrush(Color.FromArgb(200, 0x4F, 0xB0, 0xFF)), 1) { DashStyle = new DashStyle([4, 3], 0) };

    /// <summary>What a click would pick now.</summary>
    private LayerNode? _hovered;

    /// <summary>Where the layers are seen; for the one being moved, where it was at the start.</summary>
    private readonly Dictionary<LayerNode, DocBox?> _frames = new();

    /// <summary>A layer just picked only follows the pointer once it is clearly dragged: a click must not shift it.</summary>
    private Point? _pickedAt;

    public bool AutoSelect
    {
        get => GetValue(AutoSelectProperty);
        set => SetValue(AutoSelectProperty, value);
    }

    public bool AutoSelectGroups
    {
        get => GetValue(AutoSelectGroupsProperty);
        set => SetValue(AutoSelectGroupsProperty, value);
    }

    /// <summary>With a selection, the Move tool moves the selected pixels: nothing is picked.</summary>
    private bool PicksLayers(DocumentWorkspace ws, KeyModifiers modifiers) =>
        CanPickLayers(ws) && AutoSelect != modifiers.HasFlag(KeyModifiers.Control);

    private bool CanPickLayers(DocumentWorkspace ws) =>
        Tool == CanvasTool.MoveLayer && !ws.Selection.HasSelection && !ws.IsTransforming && !ws.IsEditingSelection;

    private LayerNode? LayerUnder(DocumentWorkspace ws, Point p)
    {
        var doc = ToDoc(ws, p);
        return LayerPicker.At(ws.Document, doc.X, doc.Y, ShapeClickMargin / ws.Zoom, AutoSelectGroups);
    }

    /// <summary>
    /// The press of the Move tool: make what is there the active layer. False when there is nothing to move: beside
    /// the elements, unless the page itself was chosen in the layers panel.
    /// </summary>
    private bool PickLayer(DocumentWorkspace ws, Point p)
    {
        if (LayerUnder(ws, p) is not { } node) return LayerPicker.IsBackdrop(ws.Document, ws.Document.ActiveNode);
        if (!ReferenceEquals(node, ws.Document.ActiveNode)) ws.SelectLayer(node);
        _pickedAt = p;
        return true;
    }

    /// <summary>True while a press may still be only a click.</summary>
    private bool IsOnlyClick(Point p)
    {
        if (_pickedAt is not { } at) return false;
        if (Math.Max(Math.Abs(p.X - at.X), Math.Abs(p.Y - at.Y)) < ShapeDragThreshold) return true;
        _pickedAt = null;
        return false;
    }

    private void SetHovered(LayerNode? node)
    {
        if (ReferenceEquals(node, _hovered)) return;
        _hovered = node;
        InvalidateVisual();
    }

    private void ForgetFrames()
    {
        if (_layerMove is null) _frames.Clear();
    }

    private DocBox? FrameOf(LayerNode node)
    {
        if (!_frames.TryGetValue(node, out var frame))
            _frames[node] = frame = DocBox.Of(node);
        return frame;
    }

    /// <summary>Around the active layer, and around what a click would pick.</summary>
    private void DrawLayerFrames(DrawingContext context, DocumentWorkspace ws)
    {
        if (!CanPickLayers(ws)) return;
        var active = ws.Document.ActiveNode;
        if (AutoSelect && active is not null && DocumentWorkspace.IsShown(active) && !LayerPicker.IsBackdrop(ws.Document, active) &&
            FrameOf(active) is { } frame)
        {
            Draw(_layerMove is { } move ? frame.MovedBy(move.Dx, move.Dy) : frame, ActiveFramePen);
        }
        if (_layerMove is null && _hovered is { } hovered && !ReferenceEquals(hovered, active) &&
            ws.Document.FindNode(hovered.Id) is not null && FrameOf(hovered) is { } under)
        {
            Draw(under, HoverFramePen);
        }

        void Draw(DocBox box, IPen pen)
        {
            var (from, to) = (ToScreen(ws, (box.Left, box.Top)), ToScreen(ws, (box.Right, box.Bottom)));
            context.DrawRectangle(null, pen, new Rect(from, to).Inflate(2));
        }
    }
}
