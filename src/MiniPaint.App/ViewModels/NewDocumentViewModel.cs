using CommunityToolkit.Mvvm.ComponentModel;
using MiniPaint.Core.Document;

namespace MiniPaint.App.ViewModels;

/// <summary>A page or image size offered by File → New.</summary>
public sealed record PagePreset(string Name, double Width, double Height, LengthUnit Unit, double Dpi, bool White)
{
    public override string ToString() => Name;
}

public sealed record UnitOption(LengthUnit Unit, string Name)
{
    public override string ToString() => Name;
}

/// <summary>What was chosen last, offered again the next time.</summary>
public sealed record NewDocumentChoice(string Preset, double Width, double Height, LengthUnit Unit, double Dpi, bool White);

/// <summary>File → New: a preset (paper or screen), or any size in pixels, mm, cm or inches at a resolution.</summary>
public partial class NewDocumentViewModel : ViewModelBase
{
    private const int MaxSide = 16384;

    private static readonly PagePreset Custom = new("Custom", 0, 0, LengthUnit.Pixels, 0, false);

    private bool _applying;
    private LengthUnit _unit;

    public NewDocumentViewModel(NewDocumentChoice? last = null)
    {
        _applying = true;
        var preset = Presets.FirstOrDefault(p => p.Name == last?.Preset) ?? Presets.First(p => p.Unit == LengthUnit.Pixels);
        SelectedPreset = preset;
        last ??= new NewDocumentChoice(preset.Name, preset.Width, preset.Height, preset.Unit, preset.Dpi, preset.White);
        Show(last.Width, last.Height, last.Unit, last.Dpi, last.White);
        _applying = false;
    }

    public PagePreset[] Presets { get; } =
    [
        new("A4 portrait — 210 × 297 mm", 210, 297, LengthUnit.Millimeters, 300, true),
        new("A4 landscape — 297 × 210 mm", 297, 210, LengthUnit.Millimeters, 300, true),
        new("A5 portrait — 148 × 210 mm", 148, 210, LengthUnit.Millimeters, 300, true),
        new("A3 portrait — 297 × 420 mm", 297, 420, LengthUnit.Millimeters, 300, true),
        new("US Letter — 8.5 × 11 in", 8.5, 11, LengthUnit.Inches, 300, true),
        new("Image — 800 × 600 px", 800, 600, LengthUnit.Pixels, PrintSize.DefaultDpi, false),
        new("Image — 1280 × 720 px", 1280, 720, LengthUnit.Pixels, PrintSize.DefaultDpi, false),
        new("Image — 1920 × 1080 px", 1920, 1080, LengthUnit.Pixels, PrintSize.DefaultDpi, false),
        Custom
    ];

    public UnitOption[] Units { get; } =
    [
        new(LengthUnit.Pixels, "px"),
        new(LengthUnit.Millimeters, "mm"),
        new(LengthUnit.Centimeters, "cm"),
        new(LengthUnit.Inches, "in")
    ];

    [ObservableProperty] public partial PagePreset? SelectedPreset { get; set; }
    [ObservableProperty] public partial decimal? WidthValue { get; set; }
    [ObservableProperty] public partial decimal? HeightValue { get; set; }
    [ObservableProperty] public partial UnitOption? SelectedUnit { get; set; }
    [ObservableProperty] public partial decimal? Dpi { get; set; }
    [ObservableProperty] public partial bool IsWhite { get; set; }

    public bool IsTransparent
    {
        get => !IsWhite;
        set => IsWhite = !value;
    }

    public int ResultWidth => ToPixels(WidthValue);
    public int ResultHeight => ToPixels(HeightValue);
    public double ResultDpi => PrintSize.SanitizeDpi((double)(Dpi ?? (decimal)PrintSize.DefaultDpi));

    /// <summary>Every box is filled and the image is not too large.</summary>
    public bool CanCreate => WidthValue is not null && HeightValue is not null && Dpi is not null &&
                             ResultWidth <= MaxSide && ResultHeight <= MaxSide;

    public string ResultText =>
        ResultWidth > MaxSide || ResultHeight > MaxSide
            ? $"{ResultWidth} × {ResultHeight} px is too large: {MaxSide} px a side at most. Lower the resolution."
            : $"{ResultWidth} × {ResultHeight} px  ·  {PrintSize.Describe(ResultWidth, ResultHeight, ResultDpi)} on paper";

    public NewDocumentChoice Choice => new(
        SelectedPreset?.Name ?? Custom.Name, (double)(WidthValue ?? 1), (double)(HeightValue ?? 1), _unit, ResultDpi, IsWhite);

    partial void OnSelectedPresetChanged(PagePreset? value)
    {
        if (_applying || value is null || value == Custom) return;
        _applying = true;
        Show(value.Width, value.Height, value.Unit, value.Dpi, value.White);
        _applying = false;
    }

    partial void OnWidthValueChanged(decimal? value) => OnSizeEdited();
    partial void OnHeightValueChanged(decimal? value) => OnSizeEdited();
    partial void OnDpiChanged(decimal? value) => OnSizeEdited();
    partial void OnIsWhiteChanged(bool value) => OnPropertyChanged(nameof(IsTransparent));

    /// <summary>Another unit shows the same size.</summary>
    partial void OnSelectedUnitChanged(UnitOption? value)
    {
        if (value is null || _applying) return;
        _applying = true;
        WidthValue = Convert(WidthValue, value.Unit);
        HeightValue = Convert(HeightValue, value.Unit);
        _unit = value.Unit;
        _applying = false;
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(CanCreate));
    }

    private void OnSizeEdited()
    {
        if (!_applying)
        {
            _applying = true;
            SelectedPreset = Custom;
            _applying = false;
        }
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(CanCreate));
    }

    private void Show(double width, double height, LengthUnit unit, double dpi, bool white)
    {
        _unit = unit;
        SelectedUnit = Units.First(u => u.Unit == unit);
        Dpi = (decimal)dpi;
        WidthValue = (decimal)width;
        HeightValue = (decimal)height;
        IsWhite = white;
    }

    private decimal? Convert(decimal? value, LengthUnit to) => value is { } v
        ? (decimal)PrintSize.FromPixels(PrintSize.ToPixels((double)v, _unit, ResultDpi), to, ResultDpi)
        : null;

    private int ToPixels(decimal? value) =>
        (int)Math.Max(1, Math.Round(PrintSize.ToPixels((double)(value ?? 0), _unit, ResultDpi)));
}
