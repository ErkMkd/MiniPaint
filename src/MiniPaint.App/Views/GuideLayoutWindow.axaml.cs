using Avalonia.Controls;
using Avalonia.Interactivity;
using MiniPaint.App.ViewModels;

namespace MiniPaint.App.Views;

public partial class GuideLayoutWindow : Window
{
    public GuideLayoutWindow() : this(new GuideLayoutViewModel())
    {
    }

    public GuideLayoutWindow(GuideLayoutViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Opened += (_, _) => SideBox.Focus();
    }

    private void OnOkClick(object? sender, RoutedEventArgs e) => Close(true);
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
