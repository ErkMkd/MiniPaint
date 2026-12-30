using MiniPaint.Core.Document;

namespace MiniPaint.Core.Layout;

/// <summary>The directions something being dragged can snap in.</summary>
[Flags]
public enum SnapAxes
{
    None = 0,
    X = 1,
    Y = 2,
    Both = X | Y
}

/// <summary>An alignment to show: a line at a position, over what is lined up.</summary>
public readonly record struct SnapLine(bool IsVertical, double Position, double From, double To);

/// <summary>
/// Where things being dragged snap: the guides, the page, the other visible layers. Edges snap to edges
/// and centers to centers; both snap to guides. Built once when a drag starts.
/// </summary>
public sealed class Snapper
{
    /// <summary>Snapped positions are whole pixels, so an edge can be this far from what it is lined up with.</summary>
    private const double Aligned = 0.5 + 1e-6;

    private enum Kind { Guide, Edge, Center }

    /// <param name="From">The extent of what is there, along the line.</param>
    private readonly record struct Target(double Position, Kind Kind, double From, double To);

    private readonly List<Target> _x = [];
    private readonly List<Target> _y = [];

    private Snapper()
    {
    }

    /// <param name="moving">What is dragged: it does not snap to itself.</param>
    public static Snapper Create(PaintDocument document, LayerNode? moving, bool guides = true, bool layers = true)
    {
        ArgumentNullException.ThrowIfNull(document);
        var snapper = new Snapper();
        if (guides)
        {
            foreach (var guide in document.Guides)
            {
                if (guide.IsVertical) snapper._x.Add(new Target(guide.Position, Kind.Guide, 0, document.Height));
                else snapper._y.Add(new Target(guide.Position, Kind.Guide, 0, document.Width));
            }
        }

        var page = new DocBox(0, 0, document.Width, document.Height);
        snapper.Add(page);
        if (!layers) return snapper;
        var own = moving?.SelfAndDescendants().ToHashSet();
        foreach (var layer in document.Layers)
        {
            if (own?.Contains(layer) != true && DocumentWorkspace.IsShown(layer) && DocBox.Of(layer) is { } box && box != page)
                snapper.Add(box);
        }
        return snapper;
    }

    private void Add(DocBox box)
    {
        foreach (var (position, kind) in new[] { (box.Left, Kind.Edge), (box.CenterX, Kind.Center), (box.Right, Kind.Edge) })
            _x.Add(new Target(position, kind, box.Top, box.Bottom));
        foreach (var (position, kind) in new[] { (box.Top, Kind.Edge), (box.CenterY, Kind.Center), (box.Bottom, Kind.Edge) })
            _y.Add(new Target(position, kind, box.Left, box.Right));
    }

    /// <summary>
    /// How far to move a box that is dragged by (dx, dy): the same, or up to <paramref name="tolerance"/>
    /// more or less, in whole pixels, to line it up.
    /// </summary>
    public (double Dx, double Dy) Move(DocBox box, double dx, double dy, double tolerance, SnapAxes axes = SnapAxes.Both)
    {
        if (axes.HasFlag(SnapAxes.X) && Nearest(_x, box.Left + dx, box.CenterX + dx, box.Right + dx, tolerance) is { } x)
            dx = Math.Floor(dx + x + 0.5);
        if (axes.HasFlag(SnapAxes.Y) && Nearest(_y, box.Top + dy, box.CenterY + dy, box.Bottom + dy, tolerance) is { } y)
            dy = Math.Floor(dy + y + 0.5);
        return (dx, dy);
    }

    /// <summary>A dragged corner or side: moved onto an edge or guide within <paramref name="tolerance"/>.</summary>
    public (double X, double Y) Point(double x, double y, double tolerance, SnapAxes axes = SnapAxes.Both)
    {
        if (axes.HasFlag(SnapAxes.X) && Nearest(_x, x, null, x, tolerance) is { } dx) x = Math.Round(x + dx, 6);
        if (axes.HasFlag(SnapAxes.Y) && Nearest(_y, y, null, y, tolerance) is { } dy) y = Math.Round(y + dy, 6);
        return (x, y);
    }

    /// <summary>A dragged guide: moved onto any edge or center within <paramref name="tolerance"/>. Null when there is none.</summary>
    public double? Guide(bool vertical, double position, double tolerance) =>
        Nearest(vertical ? _x : _y, position, position, position, tolerance) is { } offset ? position + offset : null;

    /// <summary>What a box is lined up with.</summary>
    public IReadOnlyList<SnapLine> LinesOf(DocBox box)
    {
        var lines = new List<SnapLine>();
        AddLines(lines, vertical: true, box, box.Left, box.CenterX, box.Right);
        AddLines(lines, vertical: false, box, box.Top, box.CenterY, box.Bottom);
        return lines;
    }

    /// <summary>What a corner (or a side: only x or only y) of a box is lined up with.</summary>
    public IReadOnlyList<SnapLine> LinesAt(DocBox box, double? x, double? y)
    {
        var lines = new List<SnapLine>();
        if (x is { } px) AddLines(lines, vertical: true, box, px, null, px);
        if (y is { } py) AddLines(lines, vertical: false, box, py, null, py);
        return lines;
    }

    private void AddLines(List<SnapLine> lines, bool vertical, DocBox box, double low, double? center, double high)
    {
        var (from, to) = vertical ? (box.Top, box.Bottom) : (box.Left, box.Right);
        var aligned = (vertical ? _x : _y).Where(t => Offset(t, low, center, high) is { } d && Math.Abs(d) <= Aligned);
        foreach (var group in aligned.GroupBy(t => t.Position))
            lines.Add(new SnapLine(vertical, group.Key, Math.Min(from, group.Min(t => t.From)), Math.Max(to, group.Max(t => t.To))));
    }

    /// <summary>The smallest move that lines up one of the three positions; null when all are too far.</summary>
    private static double? Nearest(List<Target> targets, double low, double? center, double high, double tolerance)
    {
        double? best = null;
        foreach (var target in targets)
        {
            if (Offset(target, low, center, high) is { } offset && Math.Abs(offset) <= tolerance &&
                (best is null || Math.Abs(offset) < Math.Abs(best.Value)))
                best = offset;
        }
        return best;
    }

    private static double? Offset(Target target, double low, double? center, double high)
    {
        double? best = null;
        if (target.Kind != Kind.Center)
        {
            Try(low);
            Try(high);
        }
        if (target.Kind != Kind.Edge && center is { } c)
            Try(c);
        return best;

        void Try(double position)
        {
            double offset = target.Position - position;
            if (best is null || Math.Abs(offset) < Math.Abs(best.Value)) best = offset;
        }
    }
}
