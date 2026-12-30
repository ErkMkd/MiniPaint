using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace MiniPaint.App.Views;

/// <summary>Options of the Shape tool: kind, colors, thickness and corners. Also those of a photo's frame.</summary>
public partial class ShapeOptionsBar : UserControl
{
    public ShapeOptionsBar()
    {
        InitializeComponent();
        // Also when handled: the number boxes take Enter for themselves.
        AddHandler(KeyDownEvent, OnNumberKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>A number was confirmed: the keyboard goes back to the canvas.</summary>
    public event Action? ChoiceMade;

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
