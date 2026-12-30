namespace MiniPaint.Core.Document;

public enum LengthUnit
{
    Pixels,
    Millimeters,
    Centimeters,
    Inches
}

/// <summary>Between pixels and sizes on paper, at a resolution in dots per inch.</summary>
public static class PrintSize
{
    /// <summary>At 72 dpi one pixel is one typographic point: what a document has unless told otherwise.</summary>
    public const double DefaultDpi = 72;

    public const double MinDpi = 10;
    public const double MaxDpi = 2400;
    public const double PointsPerInch = 72;

    public static double SanitizeDpi(double dpi) => double.IsFinite(dpi) ? Math.Clamp(dpi, MinDpi, MaxDpi) : DefaultDpi;

    public static double ToPixels(double value, LengthUnit unit, double dpi) => value * PixelsPer(unit, dpi);

    public static double FromPixels(double pixels, LengthUnit unit, double dpi) => pixels / PixelsPer(unit, dpi);

    /// <summary>"210 × 297 mm".</summary>
    public static string Describe(int width, int height, double dpi) =>
        FormattableString.Invariant(
            $"{FromPixels(width, LengthUnit.Millimeters, dpi):0.#} × {FromPixels(height, LengthUnit.Millimeters, dpi):0.#} mm");

    /// <summary>What sizes are shown in: pixels when no resolution was chosen, else millimeters.</summary>
    public static LengthUnit DisplayUnit(double dpi) => dpi == DefaultDpi ? LengthUnit.Pixels : LengthUnit.Millimeters;

    public static string Symbol(LengthUnit unit) => unit switch
    {
        LengthUnit.Millimeters => "mm",
        LengthUnit.Centimeters => "cm",
        LengthUnit.Inches => "in",
        _ => "px"
    };

    private static double PixelsPer(LengthUnit unit, double dpi) => unit switch
    {
        LengthUnit.Millimeters => dpi / 25.4,
        LengthUnit.Centimeters => dpi / 2.54,
        LengthUnit.Inches => dpi,
        _ => 1
    };
}
