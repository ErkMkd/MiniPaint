using MiniPaint.Core.Document;
using SkiaSharp;

namespace MiniPaint.Core.Typography;

/// <summary>
/// A text layer being edited: text, caret, selection, styles, bullets, box width and place, with its own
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
    private StyleParts _lastStyleParts;
    private State _state;
    private TextStyle? _chosenStyle; // for the next characters typed at the caret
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

    /// <summary>Type or paste: replaces the selection, in the style shown (that of its first character).</summary>
    public void Insert(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Clean(text);
        if (text.Length == 0) return;
        // One undo step per word typed; a paste is a step of its own.
        bool word = text.Length <= 2 && !HasSelection && !char.IsWhiteSpace(text[0]);
        Replace(SelectionStart, SelectionEnd, text, word ? EditKind.Typing : EditKind.None);
    }

    /// <summary>Insert characters copied from a text, with their styles and bullets.</summary>
    public void Insert(TextContent copied)
    {
        ArgumentNullException.ThrowIfNull(copied);
        if (copied.Text.Length > 0)
            Apply(Content.Replace(SelectionStart, SelectionEnd, copied), SelectionStart + copied.Text.Length, EditKind.None);
    }

    /// <summary>The selected characters, to insert elsewhere.</summary>
    public TextContent CopySelection() => Content.Slice(SelectionStart, SelectionEnd);

    /// <summary>Start a new paragraph (Enter), in the same list; in an empty entry of a list, end the list.</summary>
    public void NewParagraph()
    {
        if (!HasSelection && HasBullet && Content.IsParagraphStart(Caret) && (Caret == Text.Length || Text[Caret] == '\n'))
            SetBullet("");
        else
            Insert("\n");
    }

    /// <summary>
    /// Backspace: at the start of a list entry it first takes the bullet away.
    /// <paramref name="word"/> = back to the start of the word (Ctrl).
    /// </summary>
    public void Backspace(bool word = false)
    {
        if (HasSelection) DeleteSelection();
        else if (HasBullet && Content.IsParagraphStart(Caret)) SetBullet("");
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
        // What is typed over a selection looks like its start; what is left of a deleted text, too.
        var style = text.Length == 0 || HasSelection ? Content.StyleAt(start) : TypingStyle;
        bool styled = text.Length > 0 || Text.AsSpan(start, end - start).ContainsAnyExcept('\n');
        var content = Content.Replace(start, end, text, style);
        int caret = start + text.Length;

        // A line left empty goes on in the style that was in use, not in the one of a line break nobody sees.
        bool emptyLine = styled && content.IsParagraphStart(caret) && (caret == content.Text.Length || content.Text[caret] == '\n');
        if (emptyLine && caret < content.Text.Length)
            content = content.WithStyle(caret, caret + 1, _ => style);
        Apply(content, caret, kind);
        if (emptyLine && content == Content && style != TypingStyle)
        {
            _chosenStyle = style;
            _changed();
        }
    }

    private void Apply(TextContent content, int caret, EditKind kind) =>
        Apply(_state with { Content = content, Caret = caret, Mark = caret }, kind);

    /// <summary>Line breaks as '\n', without other control characters.</summary>
    public static string Clean(string text) => string.Concat(text
        .Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u2028', '\n').Replace('\u2029', '\n')
        .Where(c => c is '\n' or '\t' || !char.IsControl(c)));

    // --- Style, bullets, width, place ---

    /// <summary>The style of the next character typed at the caret.</summary>
    public TextStyle TypingStyle => _chosenStyle?.WithLayoutOf(Content.Style) ?? Content.TypingStyleAt(Caret);

    /// <summary>The different styles of what <see cref="SetStyle"/> changes.</summary>
    public IReadOnlyList<TextStyle> CurrentStyles =>
        HasSelection ? Content.StylesIn(SelectionStart, SelectionEnd) : [TypingStyle];

    /// <summary>
    /// Restyle the selected characters. Without a selection: the word the caret is in, or else what is
    /// typed next. Alignment, line spacing and anti-aliasing always change for the whole text.
    /// </summary>
    public void SetStyle(Func<TextStyle, TextStyle> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (start, end) = StyledRange();
        var before = CurrentStyles[0];
        var chosen = start == end ? change(TypingStyle).Sanitized() : null;

        // One undo step while the same thing changes (dragging in the color picker).
        var parts = Differences(before, change(before).Sanitized());
        if (parts != _lastStyleParts) EndStep();
        _lastStyleParts = parts;
        SetContent(Content.WithStyle(start, end, change), EditKind.Style);

        if (chosen is null || chosen == TypingStyle) return;
        _chosenStyle = chosen == Content.TypingStyleAt(Caret) ? null : chosen;
        _changed();
    }

    /// <summary>
    /// Show the whole text or the selection in another style, starting again from <paramref name="original"/>
    /// each time (same text): trying several fonts leaves nothing of the ones before.
    /// </summary>
    public void PreviewStyle(TextContent original, Func<TextStyle, TextStyle> change)
    {
        ArgumentNullException.ThrowIfNull(original);
        var (start, end) = HasSelection ? (SelectionStart, SelectionEnd) : (0, Text.Length);
        SetContent(original.WithStyle(start, end, change), EditKind.Style);
    }

    private void SetContent(TextContent content, EditKind kind)
    {
        if (content != Content)
            Apply(_state with { Content = content }, kind);
    }

    private (int Start, int End) StyledRange()
    {
        if (HasSelection) return (SelectionStart, SelectionEnd);
        int caret = Caret;
        if (caret < Text.Length && Content.IsParagraphStart(caret) && Text[caret] == '\n')
            return (caret, caret + 1); // an empty line has the height of its line break
        if (caret == 0 || caret == Text.Length || KindOf(Text[caret - 1]) != 1 || KindOf(Text[caret]) != 1)
            return (caret, caret);
        int start = caret, end = caret;
        while (start > 0 && KindOf(Text[start - 1]) == 1) start--;
        while (end < Text.Length && KindOf(Text[end]) == 1) end++;
        return (start, end);
    }

    [Flags]
    private enum StyleParts { None = 0, Family = 1, Face = 2, Size = 4, Color = 8, LetterSpacing = 16, Layout = 32 }

    private static StyleParts Differences(TextStyle a, TextStyle b) =>
        (a.FontFamily != b.FontFamily ? StyleParts.Family : a.Face != b.Face ? StyleParts.Face : 0) |
        (a.Size != b.Size ? StyleParts.Size : 0) |
        (a.Color != b.Color ? StyleParts.Color : 0) |
        (a.LetterSpacing != b.LetterSpacing ? StyleParts.LetterSpacing : 0) |
        (a.Align != b.Align || a.LineSpacing != b.LineSpacing || a.AntiAlias != b.AntiAlias ? StyleParts.Layout : 0);

    /// <summary>The bullets of the selected paragraphs, or of the one the caret is in.</summary>
    public IReadOnlyList<string> CurrentBullets => Content.BulletsIn(SelectionStart, SelectionEnd);

    private bool HasBullet => Content.BulletOf(Content.ParagraphAt(Caret)).Length > 0;

    /// <summary>Give those paragraphs a bullet, or none ("").</summary>
    public void SetBullet(string bullet) =>
        SetContent(Content.WithBullet(SelectionStart, SelectionEnd, bullet), EditKind.None);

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
        _chosenStyle = null;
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
        if (state.Caret != Caret || state.Content.Text != Text)
            _chosenStyle = null;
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
        _chosenStyle = null;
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
        _chosenStyle = null;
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
        var (x, top, bottom) = Layout.CaretAt(Caret, _chosenStyle);
        return (ToDocument(x, top), ToDocument(x, bottom));
    }

    /// <summary>Middle of the left or right edge, where <see cref="DragEdge"/> takes hold.</summary>
    public (double X, double Y) EdgeHandle(bool right)
    {
        var frame = Layout.Frame;
        return ToDocument(right ? frame.Right : frame.Left, frame.MidY);
    }
}
