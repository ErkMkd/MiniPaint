namespace MiniPaint.Core.Typography;

/// <summary>Characters that follow each other in one style.</summary>
public sealed record TextRun(int Length, TextStyle Style);

/// <summary>
/// What a text layer says and how it is set. Characters can have styles of their own and paragraphs a
/// bullet; the alignment, line spacing and anti-aliasing of <see cref="Style"/> hold for the whole text.
/// </summary>
/// <param name="Text">Lines are separated by '\n'.</param>
/// <param name="Style">Style of the text, or of its first character when it has several (see <see cref="Runs"/>).</param>
/// <param name="BoxWidth">Width the text wraps in, in pixels; 0 = no wrapping (one line per '\n').</param>
public sealed record TextContent(string Text, TextStyle Style, float BoxWidth = 0)
{
    private const int MaxBulletLength = 8;

    public string Text { get; private init; } = Text;
    public TextStyle Style { get; private init; } = Style;

    /// <summary>The styles along the text when there are several; empty = all of it is in <see cref="Style"/>.</summary>
    public ValueList<TextRun> Runs { get; private init; } = ValueList<TextRun>.Empty;

    /// <summary>The bullet of each paragraph ("" = none); empty = no bullets at all.</summary>
    public ValueList<string> Bullets { get; private init; } = ValueList<string>.Empty;

    public bool IsBox => BoxWidth > 0;

    /// <summary>Several styles or bullets: more than older versions of the program know.</summary>
    public bool IsRich => Runs.Count > 0 || Bullets.Count > 0;

    /// <summary>The styles along the text, even when there is only one.</summary>
    public IEnumerable<TextRun> AllRuns => Runs.Count > 0 ? Runs : [new TextRun(Text.Length, Style)];

    /// <summary>False when a font it uses is neither on this computer nor in the document.</summary>
    public bool HasItsFonts => AllRuns.All(r => FontCatalog.IsAvailable(r.Style.FontFamily));

    /// <summary>A text from its parts, put right where they do not match (as in a damaged file).</summary>
    /// <param name="style">Style without runs; its alignment, spacing and anti-aliasing hold for all runs.</param>
    public static TextContent Create(
        string text, TextStyle style, IEnumerable<TextRun>? runs, IEnumerable<string?>? bullets, float boxWidth)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(style);
        return Build(text, style.Sanitized(), (runs ?? []).Select(r => r with { Style = r.Style.Sanitized() }),
            (bullets ?? []).Select(CleanBullet), boxWidth);
    }

    /// <summary>The same text with some fonts under another name.</summary>
    internal TextContent WithFontNames(IReadOnlyDictionary<string, string> names)
    {
        return Build(Text, Rename(Style), AllRuns.Select(r => r with { Style = Rename(r.Style) }), Bullets, BoxWidth);

        TextStyle Rename(TextStyle style) =>
            names.TryGetValue(style.FontFamily, out var name) && name != style.FontFamily ? style with { FontFamily = name } : style;
    }

    /// <summary>The same text with every style in its valid range.</summary>
    public TextContent Sanitized() => Runs.Count == 0
        ? this with { Style = Style.Sanitized() }
        : Create(Text, Style, Runs, Bullets, BoxWidth);

    private static TextContent Build(
        string text, TextStyle whole, IEnumerable<TextRun> runs, IEnumerable<string> bullets, float boxWidth)
    {
        var merged = new List<TextRun>();
        int left = text.Length;
        foreach (var run in runs)
        {
            Add(Math.Min(run.Length, left), run.Style.WithLayoutOf(whole));
        }
        Add(left, merged.Count > 0 ? merged[^1].Style : whole);

        var marks = bullets.Take(text.AsSpan().Count('\n') + 1).ToList();
        if (marks.TrueForAll(b => b.Length == 0))
            marks.Clear();
        while (marks.Count > 0 && marks.Count <= text.AsSpan().Count('\n'))
            marks.Add("");

        return new TextContent(text, merged.Count > 0 ? merged[0].Style : whole, boxWidth)
        {
            Runs = merged.Count > 1 ? new ValueList<TextRun>(merged) : ValueList<TextRun>.Empty,
            Bullets = marks.Count > 0 ? new ValueList<string>(marks) : ValueList<string>.Empty
        };

        void Add(int length, TextStyle style)
        {
            if (length <= 0) return;
            left -= length;
            if (merged.Count > 0 && merged[^1].Style == style)
                merged[^1] = new TextRun(merged[^1].Length + length, style);
            else
                merged.Add(new TextRun(length, style));
        }
    }

    // --- Text ---

    /// <summary>Put another text in place of some characters, in its own styles.</summary>
    public TextContent Replace(int start, int end, TextContent insert)
    {
        ArgumentNullException.ThrowIfNull(insert);
        return Build(
            string.Concat(Text.AsSpan(0, start), insert.Text, Text.AsSpan(end)),
            insert.Style.WithLayoutOf(Style),
            [.. RunsIn(0, start), .. insert.RunsIn(0, insert.Text.Length), .. RunsIn(end, Text.Length)],
            BulletsAfterReplace(start, end, insert),
            BoxWidth);
    }

    /// <summary>Put plain text in place of some characters; new paragraphs have the bullet of the one they start in.</summary>
    public TextContent Replace(int start, int end, string text, TextStyle style)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(style);
        string bullet = BulletOf(ParagraphAt(start));
        return Replace(start, end, Build(text, style, [], Enumerable.Repeat(bullet, text.AsSpan().Count('\n') + 1), 0));
    }

    /// <summary>
    /// A paragraph keeps its bullet as long as something of its beginning is left; one deleted from its
    /// start leaves its place to the paragraph the deletion ends in.
    /// </summary>
    private IEnumerable<string> BulletsAfterReplace(int start, int end, TextContent insert)
    {
        if (Bullets.Count == 0 && insert.Bullets.Count == 0) yield break;
        int first = ParagraphAt(start), last = ParagraphAt(end);
        bool fromItsStart = IsParagraphStart(start);
        int added = insert.Text.AsSpan().Count('\n') + 1;
        bool endsEmpty = insert.Text.Length == 0 || insert.Text[^1] == '\n';

        for (int i = 0; i < first; i++)
            yield return BulletOf(i);
        for (int i = 0; i < added; i++)
        {
            yield return i == 0 && !fromItsStart ? BulletOf(first)
                : i == added - 1 && endsEmpty ? BulletOf(last)
                : added == 1 ? BulletOf(first)
                : insert.BulletOf(i);
        }
        for (int i = last + 1; i < Bullets.Count; i++)
            yield return BulletOf(i);
    }

    /// <summary>Some of the characters, with their styles and bullets.</summary>
    public TextContent Slice(int start, int end) => Build(
        Text[start..end], StyleAt(start), RunsIn(start, end), Bullets.Skip(ParagraphAt(start)), 0);

    /// <summary>
    /// The text scaled by <paramref name="factor"/> (sizes, wrapping width, letter spacing), or null when
    /// that leaves the supported font sizes.
    /// </summary>
    public TextContent? Scaled(double factor)
    {
        var runs = new List<TextRun>();
        foreach (var run in AllRuns)
        {
            if (run.Style.Scaled(factor) is not { } style) return null;
            runs.Add(new TextRun(run.Length, style));
        }
        return Build(Text, runs[0].Style, runs, Bullets, (float)(BoxWidth * factor));
    }

    // --- Styles ---

    /// <summary>The style of a character (the last one past the end).</summary>
    public TextStyle StyleAt(int index)
    {
        foreach (var run in Runs)
        {
            if (index < run.Length) return run.Style;
            index -= run.Length;
        }
        return Runs.Count > 0 ? Runs[^1].Style : Style;
    }

    /// <summary>The style that text typed at a caret position takes: the character before, or after at the start of a paragraph.</summary>
    public TextStyle TypingStyleAt(int index) => StyleAt(StyledByCaret(index));

    /// <summary>The character whose style a caret position has.</summary>
    internal int StyledByCaret(int index) =>
        index > 0 && (index >= Text.Length || !IsParagraphStart(index)) ? index - 1 : index;

    /// <summary>The different styles of a range of characters; spaces count only when there is nothing else.</summary>
    public IReadOnlyList<TextStyle> StylesIn(int start, int end)
    {
        var visible = new List<TextStyle>();
        var all = new List<TextStyle>();
        int from = start;
        foreach (var run in RunsIn(start, end))
        {
            if (!all.Contains(run.Style)) all.Add(run.Style);
            if (!visible.Contains(run.Style) && !Text.AsSpan(from, run.Length).IsWhiteSpace()) visible.Add(run.Style);
            from += run.Length;
        }
        return visible.Count > 0 ? visible : all.Count > 0 ? all : [TypingStyleAt(start)];
    }

    /// <summary>
    /// Change the style of a range of characters. What <paramref name="change"/> does to the alignment, line
    /// spacing and anti-aliasing is done to the whole text, even for an empty range.
    /// </summary>
    public TextContent WithStyle(int start, int end, Func<TextStyle, TextStyle> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Build(Text, change(Style).Sanitized(),
            [
                .. RunsIn(0, start),
                .. RunsIn(start, end).Select(r => r with { Style = change(r.Style).Sanitized() }),
                .. RunsIn(end, Text.Length)
            ],
            Bullets, BoxWidth);
    }

    private IEnumerable<TextRun> RunsIn(int start, int end)
    {
        int from = 0;
        foreach (var run in AllRuns)
        {
            int length = Math.Min(end, from + run.Length) - Math.Max(start, from);
            if (length > 0) yield return new TextRun(length, run.Style);
            from += run.Length;
        }
    }

    // --- Paragraphs ---

    public bool IsParagraphStart(int index) => index == 0 || Text[index - 1] == '\n';

    /// <summary>The number of the paragraph a caret position is in, from 0.</summary>
    public int ParagraphAt(int index) => Text.AsSpan(0, index).Count('\n');

    public string BulletOf(int paragraph) => paragraph < Bullets.Count ? Bullets[paragraph] : "";

    /// <summary>The bullets of the paragraphs a range of characters touches.</summary>
    public IReadOnlyList<string> BulletsIn(int start, int end)
    {
        var (first, last) = ParagraphsIn(start, end);
        return [.. Enumerable.Range(first, last - first + 1).Select(BulletOf)];
    }

    /// <summary>Give the paragraphs a range of characters touches a bullet, or none ("").</summary>
    public TextContent WithBullet(int start, int end, string bullet)
    {
        ArgumentNullException.ThrowIfNull(bullet);
        var (first, last) = ParagraphsIn(start, end);
        string mark = CleanBullet(bullet);
        return Build(Text, Style, Runs,
            Enumerable.Range(0, Text.AsSpan().Count('\n') + 1).Select(p => p >= first && p <= last ? mark : BulletOf(p)), BoxWidth);
    }

    /// <summary>A range that stops right after a line break does not touch the next paragraph.</summary>
    private (int First, int Last) ParagraphsIn(int start, int end)
    {
        int first = ParagraphAt(start);
        return (first, Math.Max(first, ParagraphAt(end > start && IsParagraphStart(end) ? end - 1 : end)));
    }

    private static string CleanBullet(string? bullet) =>
        string.IsNullOrWhiteSpace(bullet) || bullet.Length > MaxBulletLength || bullet.Any(char.IsControl) ? "" : bullet;
}
