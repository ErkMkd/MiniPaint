using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiniPaint.App.ViewModels;

namespace MiniPaint.App.Views;

/// <summary>Options of the Text tool: font, style, size, color, alignment and spacing.</summary>
public partial class TextOptionsBar : UserControl
{
    public TextOptionsBar()
    {
        InitializeComponent();
        // Also when handled: the number boxes take Enter for themselves.
        AddHandler(KeyDownEvent, OnNumberKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnBeforeStep, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnBeforeStep, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, OnBeforeStep, RoutingStrategies.Tunnel);
        // The color picker does not tell when its panel closes. Posted: closing gives the focus back to its button.
        ColorBox.TemplateApplied += (_, _) =>
        {
            if (ColorBox.GetVisualDescendants().OfType<DropDownButton>().FirstOrDefault()?.Flyout is { } panel)
                panel.Closed += (_, _) => Dispatcher.UIThread.Post(() => ChoiceMade?.Invoke());
        };
    }

    public event Action? FontViewerRequested;
    public event Action? DoneRequested;
    public event Action? CancelRequested;

    /// <summary>A list or the color panel was closed, or a number confirmed: typing can go on.</summary>
    public event Action? ChoiceMade;

    private void OnFontViewerClick(object? sender, RoutedEventArgs e) => FontViewerRequested?.Invoke();
    private void OnDoneClick(object? sender, RoutedEventArgs e) => DoneRequested?.Invoke();
    private void OnCancelClick(object? sender, RoutedEventArgs e) => CancelRequested?.Invoke();
    private void OnDropDownClosed(object? sender, EventArgs e) => ChoiceMade?.Invoke();

    /// <summary>Takes over the arrows, keys and wheel of a number box that is empty because the values differ.</summary>
    private void OnBeforeStep(object? sender, RoutedEventArgs e)
    {
        var source = e.Source as Visual;
        int direction = e switch
        {
            KeyEventArgs { Key: Key.Up } => 1,
            KeyEventArgs { Key: Key.Down } => -1,
            PointerWheelEventArgs wheel when source?.FindAncestorOfType<NumericUpDown>(includeSelf: true)?.IsKeyboardFocusWithin == true =>
                Math.Sign(wheel.Delta.Y),
            PointerPressedEventArgs => source?.FindAncestorOfType<RepeatButton>(includeSelf: true)?.Name switch
            {
                "PART_IncreaseButton" => 1,
                "PART_DecreaseButton" => -1,
                _ => 0
            },
            _ => 0
        };
        if (direction == 0 || DataContext is not TextOptionsViewModel options) return;
        var box = source?.FindAncestorOfType<NumericUpDown>(includeSelf: true);
        if ((ReferenceEquals(box, SizeBox) && options.StepSizes(direction)) ||
            (ReferenceEquals(box, LetterSpacingBox) && options.StepLetterSpacings(direction)))
            e.Handled = true;
    }

    private void OnNumberKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape &&
            (e.Source as Visual)?.FindAncestorOfType<NumericUpDown>(includeSelf: true) is not null)
        {
            ChoiceMade?.Invoke(); // leaving the box also applies the number
            e.Handled = true;
        }
    }
}
