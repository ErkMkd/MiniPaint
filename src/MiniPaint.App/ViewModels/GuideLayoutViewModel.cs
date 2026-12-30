using CommunityToolkit.Mvvm.ComponentModel;
using MiniPaint.Core.Document;
using MiniPaint.Core.Layout;

namespace MiniPaint.App.ViewModels;

/// <summary>View → Guide Layout: guides for the margins and columns of the page.</summary>
public partial class GuideLayoutViewModel : ViewModelBase
{
    private readonly int _width, _height;
    private readonly double _dpi;

    public GuideLayoutViewModel() : this(2480, 3508, 300)
    {
    }

    public GuideLayoutViewModel(int width, int height, double dpi)
    {
        (_width, _height, _dpi) = (width, height, dpi);
        // 15 mm margins and 8 mm between columns suit a page; for an image, about the same share of it.
        bool page = PrintSize.DisplayUnit(dpi) != LengthUnit.Pixels;
        SideMargin = TopMargin = page ? 15 : Math.Round(width / 14m);
        Gap = page ? 8 : Math.Round(width / 26m);
    }

    public string UnitName => PrintSize.Symbol(PrintSize.DisplayUnit(_dpi));

    [ObservableProperty] public partial decimal? SideMargin { get; set; }
    [ObservableProperty] public partial decimal? TopMargin { get; set; }
    [ObservableProperty] public partial decimal? Columns { get; set; } = 1;
    [ObservableProperty] public partial decimal? Gap { get; set; }
    [ObservableProperty] public partial bool ReplaceGuides { get; set; } = true;

    /// <summary>Null while a box is empty or the columns do not fit.</summary>
    public IReadOnlyList<Guide>? Result =>
        SideMargin is { } side && TopMargin is { } top && Columns is { } columns && Gap is { } gap
            ? GuideLayout.Create(_width, _height, ToPixels(side), ToPixels(top), (int)columns, ToPixels(gap))
            : null;

    public bool CanApply => Result is not null;

    /// <summary>The gap only matters between columns.</summary>
    public bool HasGap => Columns > 1;

    public string ResultText
    {
        get
        {
            if (Result is null) return "This does not fit on the page";
            double columns = (double)(Columns ?? 1), gap = (double)(Gap ?? 0);
            double page = PrintSize.FromPixels(_width, PrintSize.DisplayUnit(_dpi), _dpi);
            double width = (page - 2 * (double)(SideMargin ?? 0) - (columns - 1) * gap) / columns;
            return columns > 1 ? $"Columns of {width:0.#} {UnitName}" : $"{width:0.#} {UnitName} between the margins";
        }
    }

    partial void OnSideMarginChanged(decimal? value) => OnEdited();
    partial void OnTopMarginChanged(decimal? value) => OnEdited();
    partial void OnColumnsChanged(decimal? value) => OnEdited();
    partial void OnGapChanged(decimal? value) => OnEdited();

    private void OnEdited()
    {
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(HasGap));
        OnPropertyChanged(nameof(ResultText));
    }

    private double ToPixels(decimal value) => PrintSize.ToPixels((double)value, PrintSize.DisplayUnit(_dpi), _dpi);
}
