namespace MiniPaint.Core.Layout;

/// <summary>A line across the page to align things on. It is saved with the project but is not part of the image.</summary>
/// <param name="Position">Pixels from the left of the page (vertical guide) or from its top (horizontal one).</param>
public readonly record struct Guide(bool IsVertical, int Position);

/// <summary>Guides for the margins and columns of a page.</summary>
public static class GuideLayout
{
    public const int MaxColumns = 24;

    /// <summary>
    /// Guides at the margins and at both sides of each gap between columns. All lengths are in pixels. No
    /// guide for a margin of 0: things already snap to the edges of the page. Null when the columns do not fit.
    /// </summary>
    public static IReadOnlyList<Guide>? Create(
        int width, int height, double sideMargin, double topMargin, int columns, double gap)
    {
        double inner = width - 2 * sideMargin;
        double column = (inner - (columns - 1) * gap) / columns;
        if (sideMargin < 0 || topMargin < 0 || gap < 0 || columns is < 1 or > MaxColumns ||
            column < 1 || height - 2 * topMargin < 1)
            return null;

        var guides = new List<Guide>();
        if (sideMargin > 0) AddPair(vertical: true, sideMargin, width - sideMargin);
        if (topMargin > 0) AddPair(vertical: false, topMargin, height - topMargin);
        for (int i = 1; i < columns; i++)
        {
            double right = sideMargin + i * column + (i - 1) * gap;
            AddPair(vertical: true, right, right + gap);
        }
        return guides.Distinct().ToList();

        void AddPair(bool vertical, double a, double b)
        {
            guides.Add(new Guide(vertical, (int)Math.Round(a)));
            guides.Add(new Guide(vertical, (int)Math.Round(b)));
        }
    }
}
