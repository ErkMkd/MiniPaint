using System.Globalization;

namespace MiniPaint.Core.Typography;

public enum TextAlign
{
    Left,
    Center,
    Right,
    /// <summary>Lines of a text box stretched to both edges (the last line of a paragraph stays left).</summary>
    Justify
}

public readonly record struct TextColor(byte R, byte G, byte B, byte A = 255)
{
    public static readonly TextColor Black = new(0, 0, 0);

    /// <summary>"RRGGBBAA".</summary>
    public string ToHex() => $"{R:X2}{G:X2}{B:X2}{A:X2}";

    public static TextColor FromHex(string? hex) =>
        hex is { Length: 8 } && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
            ? new TextColor((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : Black;
}

/// <summary>
/// How a text layer is set: one style for the whole layer. Sizes and spacings are in document pixels.
/// </summary>
public sealed record TextStyle
{
    public const float MinSize = 1;
    public const float MaxSize = 2000;

    public string FontFamily { get; init; } = FontCatalog.DefaultFamily;

    /// <summary>100 (thin) to 950; 400 is regular, 700 bold.</summary>
    public int Weight { get; init; } = 400;

    /// <summary>1 (ultra condensed) to 9 (ultra expanded); 5 is normal.</summary>
    public int Width { get; init; } = 5;

    public bool Italic { get; init; }

    /// <summary>Font size in pixels (em height).</summary>
    public float Size { get; init; } = 32;

    public TextColor Color { get; init; } = TextColor.Black;
    public TextAlign Align { get; init; }

    /// <summary>Line height as a multiple of the font's own.</summary>
    public float LineSpacing { get; init; } = 1;

    /// <summary>Extra space after each character, in pixels (negative tightens).</summary>
    public float LetterSpacing { get; init; }

    /// <summary>Smooth edges; off gives hard pixel edges (pixel art, palette modes).</summary>
    public bool AntiAlias { get; init; } = true;

    public FontFace Face => new(Weight, Width, Italic);

    public TextStyle WithFace(FontFace face) =>
        this with { Weight = face.Weight, Width = face.Width, Italic = face.Italic };

    /// <summary>The same style with every value in its valid range.</summary>
    public TextStyle Sanitized() => this with
    {
        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? FontCatalog.DefaultFamily : FontFamily,
        Weight = Math.Clamp(Weight, 1, 1000),
        Width = Math.Clamp(Width, 1, 9),
        Size = Finite(Size, 32, MinSize, MaxSize),
        LineSpacing = Finite(LineSpacing, 1, 0.1f, 10),
        LetterSpacing = Finite(LetterSpacing, 0, -500, 500)
    };

    private static float Finite(float value, float fallback, float min, float max) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>What a text layer says and how it is set.</summary>
/// <param name="Text">Lines are separated by '\n'.</param>
/// <param name="BoxWidth">Width the text wraps in, in pixels; 0 = no wrapping (one line per '\n').</param>
public sealed record TextContent(string Text, TextStyle Style, float BoxWidth = 0)
{
    public bool IsBox => BoxWidth > 0;

    /// <summary>
    /// The content scaled by <paramref name="factor"/> (size, wrapping width, letter spacing), or null
    /// when that leaves the supported font sizes.
    /// </summary>
    public TextContent? Scaled(double factor)
    {
        double size = Style.Size * factor;
        if (!double.IsFinite(size) || size < TextStyle.MinSize || size > TextStyle.MaxSize) return null;
        return this with
        {
            Style = Style with
            {
                Size = (float)Math.Round(size, 2),
                LetterSpacing = (float)Math.Round(Style.LetterSpacing * factor, 2)
            },
            BoxWidth = (float)(BoxWidth * factor)
        };
    }
}
