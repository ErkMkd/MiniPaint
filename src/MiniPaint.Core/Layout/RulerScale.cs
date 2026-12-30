using MiniPaint.Core.Document;

namespace MiniPaint.Core.Layout;

/// <summary>
/// The graduation of the rulers at a zoom: a number every <paramref name="Step"/> units, each step cut
/// into <paramref name="Divisions"/> parts.
/// </summary>
/// <param name="PixelsPerUnit">Document pixels in one unit.</param>
public sealed record RulerScale(LengthUnit Unit, double PixelsPerUnit, double Step, int Divisions)
{
    /// <summary>Screen pixels: numbers closer than this would touch, small marks would be a gray bar.</summary>
    private const double MinStepSpacing = 50, MinMarkSpacing = 5;

    /// <summary>Guides stop at round values this close on the screen, not more: they must stay easy to place.</summary>
    private const double MaxGuideSpacing = 20;

    private static readonly (int Factor, int[] Divisions)[] Steps = [(1, [10, 5, 2]), (2, [10, 4, 2]), (5, [10, 5])];

    private double _zoom;

    public static RulerScale For(double dpi, double zoom)
    {
        var unit = PrintSize.DisplayUnit(dpi);
        double pixels = PrintSize.ToPixels(1, unit, dpi);
        double smallest = unit == LengthUnit.Pixels ? 1 : 0.1;
        for (double decade = smallest; ; decade *= 10)
        {
            foreach (var (factor, divisions) in Steps)
            {
                double step = decade * factor;
                double spacing = step * pixels * zoom;
                if (spacing < MinStepSpacing && decade < 1e9) continue;
                int parts = divisions.FirstOrDefault(d =>
                    spacing / d >= MinMarkSpacing && (unit != LengthUnit.Pixels || step % d == 0), 1);
                return new RulerScale(unit, pixels, step, parts) { _zoom = zoom };
            }
        }
    }

    /// <summary>The marks between two document positions: where, and the number to write (null for a small mark).</summary>
    public IEnumerable<(double Position, double? Number)> Marks(double from, double to)
    {
        double part = Step / Divisions * PixelsPerUnit;
        for (long i = (long)Math.Ceiling(from / part); i * part <= to; i++)
            yield return (i * part, i % Divisions == 0 ? i / Divisions * Step : null);
    }

    /// <summary>A position moved to a round value: a whole millimeter, or less when zoomed in; a whole pixel in pixels.</summary>
    public int RoundForGuide(double position)
    {
        double step = 1;
        if (Unit != LengthUnit.Pixels)
        {
            foreach (double finer in new[] { 0.5, 0.1 })
            {
                if (step * PixelsPerUnit * _zoom > MaxGuideSpacing) step = finer;
            }
        }
        return (int)Math.Round(Math.Round(position / PixelsPerUnit / step) * step * PixelsPerUnit);
    }
}
