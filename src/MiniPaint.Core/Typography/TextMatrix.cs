namespace MiniPaint.Core.Typography;

/// <summary>
/// Rotation / stretch of a text layer around its anchor: x' = A·x + C·y, y' = B·x + D·y.
/// </summary>
public readonly record struct TextMatrix(double A, double B, double C, double D)
{
    public static readonly TextMatrix Identity = new(1, 0, 0, 1);

    public bool IsIdentity => this == Identity;

    public double Determinant => A * D - B * C;

    public static TextMatrix Scale(double x, double y) => new(x, 0, 0, y);

    public (double X, double Y) Map(double x, double y) => (A * x + C * y, B * x + D * y);

    /// <summary>The point that <see cref="Map"/> sends to x, y.</summary>
    public (double X, double Y) Unmap(double x, double y)
    {
        double det = Determinant;
        if (Math.Abs(det) < 1e-12) return (0, 0);
        return ((D * x - C * y) / det, (A * y - B * x) / det);
    }

    /// <summary>This matrix, then <paramref name="next"/>.</summary>
    public TextMatrix Then(TextMatrix next)
    {
        var (a, b) = next.Map(A, B);
        var (c, d) = next.Map(C, D);
        return new TextMatrix(a, b, c, d);
    }

    /// <summary>
    /// Move the overall scale of the matrix into the text itself, so the font size reads as what is
    /// seen: a plain resize leaves no matrix at all, a rotation leaves a pure rotation.
    /// </summary>
    public static (TextContent Content, TextMatrix Matrix) Fold(TextContent content, TextMatrix matrix)
    {
        double scale = Math.Sqrt(Math.Abs(matrix.Determinant));
        if (scale < 1e-6 || content.Scaled(scale) is not { } scaled) return (content, matrix);
        var rest = new TextMatrix(matrix.A / scale, matrix.B / scale, matrix.C / scale, matrix.D / scale);
        // Image Size rounds to whole pixels, so its two ratios can differ slightly.
        const double tolerance = 0.005;
        bool plain = Math.Abs(rest.A - 1) < tolerance && Math.Abs(rest.D - 1) < tolerance &&
                     Math.Abs(rest.B) < 1e-6 && Math.Abs(rest.C) < 1e-6;
        return (scaled, plain ? Identity : rest);
    }
}
