using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MiniPaint.App.ViewModels;
using MiniPaint.Core.Typography;

namespace MiniPaint.App.Views;

/// <summary>Browse the installed fonts on a sample text; OK takes the selected one.</summary>
public partial class FontViewerWindow : Window
{
    public FontViewerWindow() : this(new FontViewerViewModel(FontCatalog.DefaultFamily, FontFace.Regular, null))
    {
    }

    public FontViewerWindow(FontViewerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Opened += (_, _) =>
        {
            if (viewModel.SelectedFont is { } font)
                FontList.ScrollIntoView(font);
            SearchBox.Focus();
        };
    }

    /// <summary>
    /// Up / Down in the search box walk through the fonts found. Enter takes the first one when the
    /// current font is not among them; a second Enter is OK.
    /// </summary>
    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FontList is { SelectedIndex: < 0, ItemCount: > 0 })
        {
            FontList.SelectedIndex = 0;
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Up or Key.Down) || FontList.ItemCount == 0) return;
        int step = e.Key == Key.Down ? 1 : -1;
        FontList.SelectedIndex = Math.Clamp(FontList.SelectedIndex + step, 0, FontList.ItemCount - 1);
        FontList.ScrollIntoView(FontList.SelectedIndex);
        e.Handled = true;
    }

    private void OnFontDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: FontFamilyItem }) Close(true);
    }

    private void OnOkClick(object? sender, RoutedEventArgs e) => Close(true);
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
