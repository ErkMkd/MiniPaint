namespace MiniPaint.Core.Typography;

/// <summary>
/// The editable text behind a text layer; the layer's pixels are its rendering.
/// </summary>
/// <param name="AnchorX">Anchor of the text (see <see cref="TextLayout"/>) from the layer's top-left pixel, so it moves with the layer.</param>
/// <param name="Matrix">Rotation / stretch around the anchor.</param>
public sealed record LayerText(TextContent Content, double AnchorX, double AnchorY, TextMatrix Matrix)
{
    private const int MaxNameLength = 32;

    /// <summary>Layer name for a text: its first words.</summary>
    public static string NameFor(TextContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        string line = content.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "Text";
        if (line.Length <= MaxNameLength) return line;
        int cut = TextLayout.PreviousPosition(line, MaxNameLength);
        return line[..cut].TrimEnd() + "…";
    }

    /// <summary>True when a layer still has the name its text gave it (or a copy of that name).</summary>
    public static bool IsAutoName(string name, TextContent content)
    {
        ArgumentNullException.ThrowIfNull(name);
        const string copy = " copy";
        while (name.EndsWith(copy, StringComparison.Ordinal))
            name = name[..^copy.Length];
        return name == NameFor(content);
    }
}
