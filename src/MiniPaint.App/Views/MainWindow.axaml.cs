using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MiniPaint.App.Controls;
using MiniPaint.App.Logging;
using MiniPaint.App.ViewModels;
using MiniPaint.Core.Composition;

namespace MiniPaint.App.Views;

public partial class MainWindow : Window
{
    private float _opacityDragStart = 1f;
    private bool _opacityDragging;
    private bool _opacityHandlersWired;
    private bool _suppressOpacityEvents;

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
        DragDrop.AddDragOverHandler(this, OnDragOver);
        DragDrop.AddDropHandler(this, OnDrop);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        AppLog.Info($"MainWindow opened size={Bounds.Width}x{Bounds.Height}");
        Vm.AttachWindow(this);
        WireOpacitySliders();
        Vm.FitRequested += () =>
        {
            if (Vm.ActiveWorkspace is { } ws)
                ws.FitToWindow(Canvas.Bounds.Width, Canvas.Bounds.Height);
        };
        Vm.FitAllRequested += () =>
        {
            foreach (var tab in Vm.Tabs)
                tab.Workspace.FitToWindow(Canvas.Bounds.Width, Canvas.Bounds.Height);
        };
        Vm.Zoom100Requested += () =>
        {
            if (Vm.ActiveWorkspace is { } ws)
                ws.Zoom100(Canvas.Bounds.Width, Canvas.Bounds.Height);
        };
        Canvas.StatusChanged += () =>
        {
            Vm.DraggedGuide = Canvas.DraggedGuide;
            Vm.UpdateStatus(Canvas.CursorDocX, Canvas.CursorDocY);
            Vm.ZoomText = Vm.ActiveWorkspace is { } w ? $"{w.Zoom * 100:0.#}%" : "";
        };
        Canvas.TransformModeChanged += () => Vm.SyncTransformUi();
        Canvas.ObjectSelectionRequested += (prompt, mode) => _ = Vm.ObjectSelectAsync(prompt, mode);
        Canvas.MaskStrokeFinished += () => Vm.OnMaskStrokeFinished();
        Vm.TextActionRequested += action => Canvas.RunTextAction(action);
        Vm.CanvasFocusRequested += () => Canvas.Focus();
        Vm.ActiveLayerChanged += () => Canvas.InvalidateVisual();
        Canvas.ShapePicked += () => Vm.ShowPickedShape();
        ShapeBar.ChoiceMade += () => Canvas.Focus();
        PhotoBar.ChoiceMade += () => Canvas.Focus();
        TextBar.FontViewerRequested += () => Vm.FontViewerCommand.Execute(null);
        TextBar.DoneRequested += () => Vm.CommitTextCommand.Execute(null);
        TextBar.CancelRequested += () => Vm.CancelTextCommand.Execute(null);
        TextBar.ChoiceMade += () => Canvas.Focus();

        // Start with a blank document so the app is immediately usable.
        if (Vm.Tabs.Count == 0)
            Vm.NewStartDocument();

        try
        {
            AppLog.Info("Showing splash screen");
            var splash = new SplashWindow();
            await splash.ShowDialog(this);
            AppLog.Info("Splash screen closed");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Splash screen failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Slider thumb marks pointer events Handled — must use handledEventsToo or opacity never commits.
    /// </summary>
    private void WireOpacitySliders()
    {
        if (_opacityHandlersWired) return;
        _opacityHandlersWired = true;

        WireOpacitySlider(LayerOpacitySlider);
        WireOpacitySlider(TransformOpacitySlider);
    }

    private void WireOpacitySlider(Slider? slider)
    {
        if (slider is null) return;

        slider.AddHandler(PointerPressedEvent, OnOpacityPointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerReleasedEvent, OnOpacityPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerCaptureLostEvent, OnOpacityPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        slider.ValueChanged += OnOpacityValueChanged;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = HasSupportedDropFiles(e)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm is null) return;
        if (e.DataTransfer.TryGetFiles() is not { Length: > 0 } items)
            return;

        var paths = items
            .OfType<IStorageFile>()
            .Select(f => f.TryGetLocalPath())
            .OfType<string>()
            .Where(MainViewModel.IsSupportedOpenPath);

        e.Handled = true;
        await Vm.OpenPathsAsync(paths.ToList());
    }

    private static bool HasSupportedDropFiles(DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
            return false;

        // During DragOver some platforms omit file paths — accept File format and filter on Drop.
        var files = e.DataTransfer.TryGetFiles();
        if (files is null || files.Length == 0)
            return true;

        return files.OfType<IStorageFile>().Any(f =>
        {
            var path = f.TryGetLocalPath();
            return path is not null && MainViewModel.IsSupportedOpenPath(path);
        });
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = Vm;
        if (vm is null) return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        // Transform / selection-edit modes take priority for Enter / Esc
        if (vm.IsTransforming)
        {
            if (e.Key == Key.Enter) { vm.CommitTransformCommand.Execute(null); e.Handled = true; return; }
            if (e.Key == Key.Escape) { vm.CancelTransformCommand.Execute(null); e.Handled = true; return; }
        }
        if (vm.IsEditingSelection)
        {
            if (e.Key == Key.Enter) { vm.CommitSelectionEditCommand.Execute(null); e.Handled = true; return; }
            if (e.Key == Key.Escape) { vm.CancelSelectionEditCommand.Execute(null); e.Handled = true; return; }
        }

        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // While typing (a text box, or text on the canvas) single keys are characters, not tools; so
        // are Ctrl+Alt combinations: that is AltGr (@ is AltGr+0 on AZERTY).
        bool typing = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox ||
                      vm.ActiveWorkspace?.IsEditingText == true;
        if (typing && (!ctrl || alt)) return;

        // Mask Brush size / hardness: matched on the typed character, so [ ] work on any keyboard
        // layout (AltGr+5 / AltGr+° on AZERTY); { } are Shift+[ ] on QWERTY.
        if (!typing && vm.IsMaskBrushTool && e.KeySymbol is "[" or "]" or "{" or "}")
        {
            int direction = e.KeySymbol is "]" or "}" ? 1 : -1;
            if (e.KeySymbol is "{" or "}" || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                vm.StepMaskBrushHardness(direction);
            else
                vm.StepMaskBrushSize(direction);
            e.Handled = true;
            return;
        }

        // Shortcuts of the text on the canvas; here, they also work with the focus in its options bar.
        if (ctrl && !alt && vm.ActiveWorkspace?.IsEditingText == true && ToggleTextOption(vm.TextOptions, e.Key, e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        { e.Handled = true; }
        else if (ctrl && alt && e.Key == Key.T) { vm.SetToolSelectionEditCommand.Execute(null); e.Handled = true; }
        else if (ctrl && alt && e.Key == Key.I) { vm.ImageSizeCommand.Execute(null); e.Handled = true; }
        else if (ctrl && alt && e.Key == Key.C) { vm.CanvasSizeCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.I)
        { vm.InverseSelectionCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.M)
        { vm.ImageModeCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.P)
        { vm.EditPaletteCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.G)
        { vm.UngroupCommand.Execute(null); e.Handled = true; }
        else if (ctrl && !alt && e.Key == Key.R) { vm.ShowRulers = !vm.ShowRulers; e.Handled = true; }
        else if (ctrl && !alt && e.Key == Key.H) { vm.ShowGuides = !vm.ShowGuides; e.Handled = true; }
        else if (ctrl && e.Key == Key.G) { vm.GroupLayerCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.T) { vm.ToggleFreeTransformCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.C) { vm.CopyCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.X) { vm.CutCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.V) { vm.PasteCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.A) { vm.SelectAllCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.D) { vm.DeselectCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.Z) { vm.UndoCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.Y) { vm.RedoCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.O) { vm.OpenCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.S) { vm.SaveProjectCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.N) { vm.NewDocumentCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.W) { vm.CloseDocumentCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.D0) { vm.FitToWindowCommand.Execute(null); e.Handled = true; }
        else if (ctrl && e.Key == Key.D1) { vm.Zoom100Command.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Back && e.KeyModifiers == KeyModifiers.Shift)
        { vm.ContentAwareFillCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.T && !ctrl && !vm.IsTransforming) { vm.SetToolTextCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.U && !ctrl && !vm.IsTransforming) { vm.SetToolShapeCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.K && !ctrl && !vm.IsTransforming) { vm.SetToolPhotoCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.V && !vm.IsTransforming) { vm.SetToolSelectCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.M && !vm.IsTransforming) { vm.SetToolMoveCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.W && !vm.IsTransforming) { vm.SetToolMagicWandCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.L && !typing && !ctrl && !vm.IsTransforming) { vm.SetToolPolygonLassoCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Q && !vm.IsTransforming) { vm.SetToolObjectSelectCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.H && !vm.IsTransforming) { vm.SetToolPanCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.B && !typing && !ctrl && !vm.IsTransforming) { vm.SetToolMaskBrushCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.X && !typing && !ctrl && vm.IsMaskBrushTool) { vm.SwapMaskBrushColorCommand.Execute(null); e.Handled = true; }
    }

    private static bool ToggleTextOption(TextOptionsViewModel text, Key key, bool shift)
    {
        switch (key)
        {
            case Key.B when !shift: text.IsBold = !text.IsBold; return true;
            case Key.I when !shift: text.IsItalic = !text.IsItalic; return true;
            case Key.L when shift: text.IsBulleted = !text.IsBulleted; return true;
            default: return false;
        }
    }

    /// <summary>
    /// Typing goes on after a click in the options bar or the layers panel: characters no text box
    /// took are sent to the text on the canvas.
    /// </summary>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || Vm?.ActiveWorkspace?.ActiveTextEdit is not { } text || string.IsNullOrEmpty(e.Text)) return;
        Canvas.Focus();
        text.Insert(e.Text);
        e.Handled = true;
    }

    private void OnVisibilityClick(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: LayerItemViewModel item } && Vm is not null)
        {
            // Checkbox already toggled binding; sync via command from previous value inverted
            // Force model update through history using current checkbox intent:
            Vm.ToggleLayerVisibilityCommand.Execute(item);
            // Re-sync checkbox to model (command toggles model from current model value)
            if (sender is CheckBox cb)
                cb.IsChecked = item.IsVisible;
            e.Handled = true;
        }
    }

    /// <summary>
    /// Right-click on a layer row selects it before the context menu opens.
    /// </summary>
    private void OnLayersContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null) return;

        Control? current = e.Source as Control;
        while (current is not null && current != sender)
        {
            if (current.DataContext is LayerItemViewModel item)
            {
                if (sender is ListBox list)
                    list.SelectedItem = item;
                Vm.SelectedLayer = item;
                break;
            }

            current = current.Parent as Control;
        }
    }

    private void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Vm is null) return;
        if (sender is TextBox tb)
        {
            Vm.RenameSelectedLayerCommand.Execute(tb.Text);
            tb.Text = "";
            e.Handled = true;
        }
    }

    private void OnOpacityPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Capture model opacity (not VM binding) so undo restores the real previous value.
        var modelOpacity = Vm?.SelectedLayer?.Node.Opacity ?? 1f;
        BeginOpacityDrag(modelOpacity);
    }

    private void OnOpacityValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressOpacityEvents) return;
        if (Vm?.SelectedLayer is not { } layer) return;

        float value = (float)e.NewValue;
        // Binding updates when switching layers should not start a phantom drag.
        if (!_opacityDragging)
        {
            if (Math.Abs(value - layer.Node.Opacity) < 0.0005f)
                return;
            BeginOpacityDrag(layer.Node.Opacity);
        }

        Vm.PreviewLayerOpacity(layer, value);
    }

    private void OnOpacityPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Slider slider)
            EndOpacityDrag((float)slider.Value);
        else if (Vm is not null)
            EndOpacityDrag(Vm.SelectedLayer?.Opacity ?? _opacityDragStart);
    }

    private void OnOpacityPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_opacityDragging || Vm?.SelectedLayer is not { } layer) return;
        EndOpacityDrag(layer.Opacity);
    }

    private void BeginOpacityDrag(float start)
    {
        _opacityDragStart = start;
        _opacityDragging = true;
    }

    private void EndOpacityDrag(float value)
    {
        if (!_opacityDragging) return;
        _opacityDragging = false;
        if (Vm?.SelectedLayer is not { } layer) return;
        _suppressOpacityEvents = true;
        try
        {
            Vm.CommitLayerOpacity(layer, _opacityDragStart, value);
        }
        finally
        {
            _suppressOpacityEvents = false;
        }
    }

    private void OnGroupExpanderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: LayerItemViewModel item })
            Vm?.ToggleGroupExpanded(item);
        e.Handled = true;
    }

    private void OnFilterEnabledClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: FilterItemViewModel item })
            Vm?.ToggleFilter(item);
        e.Handled = true;
    }

    private void OnEditFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: FilterItemViewModel item } && Vm is not null)
            _ = Vm.EditFilterAsync(item);
        e.Handled = true;
    }

    private void OnRemoveFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: FilterItemViewModel item })
            Vm?.RemoveFilter(item);
        e.Handled = true;
    }

    private void OnBlendSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Vm?.SelectedLayer is not { } layer) return;
        if (sender is not ComboBox { SelectedItem: BlendModeOption option }) return;
        if (layer.Node.BlendMode == option.Mode) return;
        Vm.ApplyLayerBlendMode(layer, option.Mode);
    }
}
