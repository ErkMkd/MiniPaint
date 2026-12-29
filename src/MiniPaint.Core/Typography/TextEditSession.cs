using MiniPaint.Core.Document;
using SkiaSharp;

namespace MiniPaint.Core.Typography;

/// <summary>
/// A text layer being edited: text, caret, selection, style, box width and place, with its own
/// undo while it lasts. The layer is rendered after every change.
/// </summary>
public sealed class TextEditSession
{
    private const int UndoLimit = 200;

    private enum EditKind { None, Typing, Deleting, Style, Width, Move }

    private readonly record struct State(TextContent Content, double AnchorX, double AnchorY, int Caret, int Mark);

    private readonly List<State> _undo = new();
    private readonly List<State> _redo = new();
    private readonly Action _changed;
    private readonly Func<Exception, bool> _failed;
    private readonly State _initial;
    private EditKind _lastEdit;
    private State _state;
    private float? _columnX;

    /// <param name="changed">Called after every change (text, style, place, caret).</param>
    /// <param name="failed">Told about a change that could not be drawn; false = let the exception through.</param>
    internal TextEditSession(Layer layer, TextContent content, double anchorX, double anchorY, TextMatrix matrix,
        Action changed, Func<Exception, bool> failed)
    {
        Layer = layer;
        Matrix = matrix;
        _changed = changed;
        _failed = failed;
        _state = _initial = new State(content, anchorX, anchorY, content.Text.Length, content.Text.Length);
        Layout = TextLayout.Create(content);
    }

    public Layer Layer { get; }
    public TextMatrix Matrix { get; }
    public TextLayout Layout { get; private set; }

    public TextContent Content => _state.Content;
    public string Text => _state.Content.Text;

    /// <summary>Document point the text is attached to.</summary>
    public double AnchorX => _state.AnchorX;
    public double AnchorY => _state.AnchorY;

    /// <summary>The caret stands before this character.</summary>
    public int Caret => _state.Caret;

    public int SelectionStart => Math.Min(_state.Caret, _state.Mark);
    public int SelectionEnd => Math.Max(_state.Caret, _state.Mark);
    public bool HasSelection => _state.Caret != _state.Mark;
    public string SelectedText => Text[SelectionStart..SelectionEnd];

    public TextContent InitialContent => _initial.Content;

    /// <summary>Text, style, width or place differ from the start of the edit (the caret does not count).</summary>
    public bool IsModified =>
        Content != _initial.Content || AnchorX != _initial.AnchorX || AnchorY != _initial.AnchorY;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    // --- Text ---

    /// <summary>Type or paste: replaces the selection.</summary>
    public void Insert(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Clean(text);
        if (text.Length == 0) return;
        // One undo step per word typed; a paste is a step of its own.
        bool word = text.Length <= 2 && !HasSelection && !char.IsWhiteSpace(text[0]);
        Replace(SelectionStart, SelectionEnd, text, word ? EditKind.Typing : EditKind.None);
    }

    /// <summary>Backspace; <paramref name="word"/> = back to the start of the word (Ctrl).</summary>
    public void Backspace(bool word = false)
    {
        if (HasSelection) DeleteSelection();
        else if (Caret > 0) Replace(word ? WordLeft(Caret) : TextLayout.PreviousPosition(Text, Caret), Caret, "", EditKind.Deleting);
    }

    public void Delete(bool word = false)
    {
        if (HasSelection) DeleteSelection();
        else if (Caret < Text.Length) Replace(Caret, word ? WordRight(Caret) : TextLayout.NextPosition(Text, Caret), "", EditKind.Deleting);
    }

    public void DeleteSelection()
    {
        if (HasSelection) Replace(SelectionStart, SelectionEnd, "", EditKind.None);
    }

    private void Replace(int start, int end, string text, EditKind kind)
    {
        int caret = start + text.Length;
        Apply(_state with
        {
            Content = Content with { Text = string.Concat(Text.AsSpan(0, start), text, Text.AsSpan(end)) },
            Caret = caret,
            Mark = caret
        }, kind);
    }

    /// <summary>Line breaks as '\n', without other control characters.</summary>
    private static string Clean(string text) => string.Concat(text
        .Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u2028', '\n').Replace('\u2029', '\n')
        .Where(c => c is '\n' or '\t' || !char.IsControl(c)));

    // --- Style, width, place ---

    public void SetStyle(TextStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        style = style.Sanitized();
        if (style != Content.Style)
            Apply(_state with { Content = Content with { Style = style } }, EditKind.Style);
    }

    /// <summary>
    /// Drag the left or right edge of the text to a document point: the text wraps in the new width
    /// (a text without wrapping becomes a box) and the other edge stays.
    /// </summary>
    public void DragEdge(bool right, double docX, double docY)
    {
        var frame = Layout.Frame;
        float minWidth = Math.Max(4, Content.Style.Size / 2);
        float x = (float)ToLocal(docX, docY).X;
        float left = right ? frame.Left : Math.Min(x, frame.Right - minWidth);
        float edge = right ? Math.Max(x, frame.Left + minWidth) : frame.Right;
        var (anchorX, anchorY) = ToDocument(left, 0);
        Apply(_state with
        {
            Content = Content with { BoxWidth = edge - left },
            AnchorX = anchorX,
            AnchorY = anchorY
        }, EditKind.Width);
    }

    public void MoveTo(double anchorX, double anchorY)
    {
        if (anchorX != AnchorX || anchorY != AnchorY)
            Apply(_state with { AnchorX = anchorX, AnchorY = anchorY }, EditKind.Move);
    }

    // --- Undo ---

    /// <summary>End the current undo step: the next change starts a new one (e.g. a new drag).</summary>
    public void EndStep() => _lastEdit = EditKind.None;

    public void Undo() => Step(_undo, _redo);
    public void Redo() => Step(_redo, _undo);

    private void Step(List<State> from, List<State> to)
    {
        if (from.Count == 0) return;
        var state = from[^1];
        if (Draw(state) is not { } layout) return;
        to.Add(_state);
        from.RemoveAt(from.Count - 1);
        EndStep();
        Show(state, layout);
    }

    private void Apply(State state, EditKind kind)
    {
        if (Draw(state) is not { } layout) return;
        if (kind == EditKind.None || kind != _lastEdit)
        {
            _undo.Add(_state);
            if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
        }
        _redo.Clear();
        _lastEdit = kind;
        Show(state, layout);
    }

    /// <summary>
    /// Draw a state into the layer. This comes before anything else changes: when it fails (null), the
    /// layer and the edit are as they were.
    /// </summary>
    private TextLayout? Draw(State state)
    {
        try
        {
            var layout = state.Content == Content ? Layout : TextLayout.Create(state.Content);
            Layer.SetText(layout, state.AnchorX, state.AnchorY, Matrix);
            return layout;
        }
        catch (Exception ex) when (_failed(ex))
        {
            return null;
        }
    }

    private void Show(State state, TextLayout layout)
    {
        _state = state;
        Layout = layout;
        _columnX = null;
        _changed();
    }

    internal void Render()
    {
        if (Draw(_state) is not null)
            _changed();
    }

    // --- Caret ---

    /// <summary>Put the caret at a character index; <paramref name="extend"/> keeps the other end of the selection.</summary>
    public void MoveCaret(int index, bool extend)
    {
        _columnX = null;
        SetCaret(index, extend);
    }

    private void SetCaret(int index, bool extend)
    {
        index = Math.Clamp(index, 0, Text.Length);
        EndStep();
        _state = _state with { Caret = index, Mark = extend ? _state.Mark : index };
        _changed();
    }

    public void SelectAll() => Select(0, Text.Length);

    public void SelectWordAt(int index)
    {
        if (Text.Length == 0) return;
        index = Math.Clamp(index, 0, Text.Length - 1);
        int kind = KindOf(Text[index]);
        int start = index, end = index;
        while (start > 0 && Text[start - 1] != '\n' && KindOf(Text[start - 1]) == kind) start--;
        while (end < Text.Length && Text[end] != '\n' && KindOf(Text[end]) == kind) end++;
        Select(start, end);
    }

    public void SelectParagraphAt(int index)
    {
        index = Math.Clamp(index, 0, Text.Length);
        int start = index == 0 ? 0 : Text.LastIndexOf('\n', index - 1) + 1;
        int end = Text.IndexOf('\n', index);
        Select(start, end < 0 ? Text.Length : end);
    }

    private void Select(int start, int end)
    {
        EndStep();
        _columnX = null;
        _state = _state with { Mark = start, Caret = end };
        _changed();
    }

    public void MoveLeft(bool word, bool extend) =>
        MoveCaret(HasSelection && !extend ? SelectionStart : word ? WordLeft(Caret) : TextLayout.PreviousPosition(Text, Caret), extend);

    public void MoveRight(bool word, bool extend) =>
        MoveCaret(HasSelection && !extend ? SelectionEnd : word ? WordRight(Caret) : TextLayout.NextPosition(Text, Caret), extend);

    /// <summary>Up or down one line, keeping the column (past the first / last line: start / end of the text).</summary>
    public void MoveLine(int direction, bool extend)
    {
        int line = Layout.LineAt(Caret) + Math.Sign(direction);
        float x = _columnX ?? Layout.CaretAt(Caret).X;
        int target = line < 0 ? 0 : line >= Layout.Lines.Count ? Text.Length : Layout.HitTestLine(line, x);
        SetCaret(target, extend);
        _columnX = x;
    }

    public void MoveHome(bool wholeText, bool extend) =>
        MoveCaret(wholeText ? 0 : Layout.Lines[Layout.LineAt(Caret)].Start, extend);

    public void MoveEnd(bool wholeText, bool extend) =>
        MoveCaret(wholeText ? Text.Length : Layout.CaretEnd(Layout.Lines[Layout.LineAt(Caret)]), extend);

    private int WordLeft(int index)
    {
        while (index > 0 && KindOf(Text[index - 1]) == 0) index--;
        if (index == 0) return 0;
        int kind = KindOf(Text[index - 1]);
        while (index > 0 && KindOf(Text[index - 1]) == kind) index--;
        return index;
    }

    private int WordRight(int index)
    {
        if (index < Text.Length && KindOf(Text[index]) is var kind and not 0)
        {
            while (index < Text.Length && KindOf(Text[index]) == kind) index++;
        }
        while (index < Text.Length && KindOf(Text[index]) == 0) index++;
        return index;
    }

    /// <summary>0 = space, 1 = word, 2 = punctuation.</summary>
    private static int KindOf(char c) =>
        char.IsWhiteSpace(c) ? 0 : char.IsPunctuation(c) || char.IsSymbol(c) ? 2 : 1;

    // --- Geometry (document coordinates) ---

    public (double X, double Y) ToLocal(double docX, double docY) => Matrix.Unmap(docX - AnchorX, docY - AnchorY);

    public (double X, double Y) ToDocument(double localX, double localY)
    {
        var (x, y) = Matrix.Map(localX, localY);
        return (AnchorX + x, AnchorY + y);
    }

    /// <summary>The caret position closest to a document point.</summary>
    public int HitTest(double docX, double docY)
    {
        var (x, y) = ToLocal(docX, docY);
        return Layout.HitTest(x, y);
    }

    /// <summary>True when a document point is on the text block or within <paramref name="margin"/> document pixels of it.</summary>
    public bool Contains(double docX, double docY, double margin)
    {
        var (x, y) = ToLocal(docX, docY);
        double local = margin / Math.Sqrt(Math.Max(1e-9, Math.Abs(Matrix.Determinant)));
        var frame = Layout.Frame;
        return x >= frame.Left - local && x <= frame.Right + local && y >= frame.Top - local && y <= frame.Bottom + local;
    }

    /// <summary>Corners of a rectangle of the layout, in the document (TL, TR, BR, BL).</summary>
    public (double X, double Y)[] Quad(SKRect rect) =>
        [ToDocument(rect.Left, rect.Top), ToDocument(rect.Right, rect.Top), ToDocument(rect.Right, rect.Bottom), ToDocument(rect.Left, rect.Bottom)];

    public ((double X, double Y) Top, (double X, double Y) Bottom) CaretLine()
    {
        var (x, top, bottom) = Layout.CaretAt(Caret);
        return (ToDocument(x, top), ToDocument(x, bottom));
    }

    /// <summary>Middle of the left or right edge, where <see cref="DragEdge"/> takes hold.</summary>
    public (double X, double Y) EdgeHandle(bool right)
    {
        var frame = Layout.Frame;
        return ToDocument(right ? frame.Right : frame.Left, frame.MidY);
    }
}
