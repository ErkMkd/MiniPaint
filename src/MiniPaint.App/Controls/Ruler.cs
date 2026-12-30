using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MiniPaint.Core.Layout;

namespace MiniPaint.App.Controls;

/// <summary>
/// Graduated edge of the canvas, in millimeters (pixels for an image without a chosen resolution). It
/// follows the zoom and the pointer; dragging from it onto the page makes a guide along it.
/// </summary>
public sealed class Ruler : Control
{
    public const double Thickness = 20;

    public static readonly StyledProperty<ImageCanvas?> CanvasProperty =
        AvaloniaProperty.Register<Ruler, ImageCanvas?>(nameof(Canvas));

    /// <summary>On the left of the canvas (numbers go down), else on its top.</summary>
    public static readonly StyledProperty<bool> IsVerticalProperty =
        AvaloniaProperty.Register<Ruler, bool>(nameof(IsVertical));

    private static readonly IBrush Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x30));
    private static readonly IBrush NumberBrush = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));
    private static readonly Pen MarkPen = new(new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77)));
    private static readonly Pen PointerPen = new(Brushes.DodgerBlue);

    public ImageCanvas? Canvas
    {
        get => GetValue(CanvasProperty);
        set => SetValue(CanvasProperty, value);
    }

    public bool IsVertical
    {
        get => GetValue(IsVerticalProperty);
        set => SetValue(IsVerticalProperty, value);
    }

    public Ruler()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
    }

    protected override Size MeasureOverride(Size availableSize) => new(IsVertical ? Thickness : 0, IsVertical ? 0 : Thickness);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVerticalProperty)
            Cursor = new Cursor(IsVertical ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
        if (change.Property != CanvasProperty) return;
        if (change.OldValue is ImageCanvas old) old.StatusChanged -= InvalidateVisual;
        if (change.NewValue is ImageCanvas canvas) canvas.StatusChanged += InvalidateVisual;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Canvas?.DragNewGuide(IsVertical, e);
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        double length = IsVertical ? Bounds.Height : Bounds.Width;
        context.FillRectangle(Background, new Rect(Bounds.Size));
        if (Canvas?.Workspace is not { } ws) return;

        double pan = IsVertical ? ws.PanY : ws.PanX;
        var scale = RulerScale.For(ws.Document.Dpi, ws.Zoom);
        // One step more at the start: its number can still show.
        double from = -pan / ws.Zoom - scale.Step * scale.PixelsPerUnit;
        foreach (var (position, number) in scale.Marks(from, (length - pan) / ws.Zoom))
        {
            double at = Math.Round(pan + position * ws.Zoom) + 0.5;
            DrawMark(context, MarkPen, at, number is null ? Thickness - 5 : 0);
            if (number is { } n) DrawNumber(context, n, at);
        }

        var pointer = Canvas.PointerPosition;
        DrawMark(context, PointerPen, Math.Round(IsVertical ? pointer.Y : pointer.X) + 0.5, 0);
    }

    private void DrawMark(DrawingContext context, Pen pen, double at, double from) => context.DrawLine(
        pen,
        IsVertical ? new Point(from, at) : new Point(at, from),
        IsVertical ? new Point(Thickness, at) : new Point(at, Thickness));

    private void DrawNumber(DrawingContext context, double number, double at)
    {
        var text = new FormattedText(
            number.ToString("0.##", CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            Typeface.Default, 9, NumberBrush);
        if (!IsVertical)
        {
            context.DrawText(text, new Point(at + 3, 1));
            return;
        }
        // Reads upward, like the numbers on the side of a drawing.
        using (context.PushTransform(Matrix.CreateRotation(-Math.PI / 2) * Matrix.CreateTranslation(1, at + 3 + text.Width)))
            context.DrawText(text, new Point(0, 0));
    }
}
