using MiniPaint.Core.Typography;

namespace MiniPaint.Core.Document;

/// <summary>
/// What the pixels of a layer are drawn from, a text or a shape: it stays editable, and is drawn again
/// (sharp) when it changes.
/// </summary>
/// <param name="AnchorX">Anchor from the layer's top-left pixel, so it moves with the layer.</param>
/// <param name="Matrix">Rotation / stretch around the anchor.</param>
public abstract record LayerDrawing(double AnchorX, double AnchorY, TextMatrix Matrix);
