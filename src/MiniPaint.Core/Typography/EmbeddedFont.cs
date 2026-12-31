namespace MiniPaint.Core.Typography;

/// <summary>
/// One style of a font that comes with a document instead of being installed: the letters found in a PDF.
/// It may lack characters; see <see cref="FontCatalog.AddEmbedded"/>.
/// </summary>
/// <param name="File">A font file (TrueType).</param>
public sealed record EmbeddedFont(string Family, FontFace Face, ReadOnlyMemory<byte> File)
{
    internal bool HasSameFile(EmbeddedFont other) => Face == other.Face && File.Span.SequenceEqual(other.File.Span);
}
