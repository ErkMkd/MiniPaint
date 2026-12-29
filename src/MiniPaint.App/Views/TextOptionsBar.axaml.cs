using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace MiniPaint.App.Views;

/// <summary>Options of the Text tool: font, style, size, color, alignment and spacing.</summary>
public partial class TextOptionsBar : UserControl
{
    public TextOptionsBar()
    {
        InitializeComponent();
        // Also when handled: the number boxes take Enter for themselves.
        AddHandler(KeyDownEvent, OnNumberKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public event Action? FontViewerRequested;
    public event Action? DoneRequested;
    public event Action? CancelRequested;

    /// <summary>A list was closed or a number confirmed: typing can go on.</summary>
    public event Action? ChoiceMade;

    private void OnFontViewerClick(object? sender, RoutedEventArgs e) => FontViewerRequested?.Invoke();
    private void OnDoneClick(object? sender, RoutedEventArgs e) => DoneRequested?.Invoke();
    private void OnCancelClick(object? sender, RoutedEventArgs e) => CancelRequested?.Invoke();
    private void OnDropDownClosed(object? sender, EventArgs e) => ChoiceMade?.Invoke();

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
