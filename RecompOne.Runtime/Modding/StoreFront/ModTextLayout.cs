using System.Globalization;

namespace RecompOne.Runtime.Modding.StoreFront;

public enum ModTextStyle { Body, Bold, Code, Heading1, Heading2, Heading3 }

/// <summary>One word at its place. <paramref name="Link"/>: index in <see cref="ModTextLayout.Links"/>, or -1.</summary>
public readonly record struct ModTextRun(string Text, ModTextStyle Style, float X, float Y, float Width, float Height, int Link);

public readonly record struct ModTextBox(float X, float Y, float Width, float Height)
{
    public bool Contains(float x, float y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>
/// Lines of a <see cref="ModText"/> for one width. The Windows, Avalonia and in-game pages paint it
/// with their own fonts, so they all wrap long words, link and scroll in the same way.
/// </summary>
public sealed class ModTextLayout
{
    public List<ModTextRun> Runs { get; } = [];

    /// <summary>Backgrounds of code blocks.</summary>
    public List<ModTextBox> CodeBoxes { get; } = [];

    /// <summary>Address and place of every link. A link on two lines has two boxes.</summary>
    public List<(string Url, List<ModTextBox> Boxes)> Links { get; } = [];

    public float Height { get; private set; }

    readonly Func<string, ModTextStyle, float> _measure;
    readonly Func<ModTextStyle, float> _line;
    readonly Dictionary<(string, ModTextStyle), float> _widths = [];
    float _x, _y, _left, _right, _lineHeight;

    /// <param name="measure">Width of a text in a style.</param>
    /// <param name="line">Line height of a style.</param>
    /// <param name="unit">Size of one design pixel (1 on the desktop, the UI scale in the game).</param>
    public ModTextLayout(IReadOnlyList<ModTextBlock> blocks, float width, float unit,
        Func<string, ModTextStyle, float> measure, Func<ModTextStyle, float> line)
    {
        (_measure, _line) = (measure, line);
        width = Math.Max(width, 60 * unit);
        ModTextBlock? before = null;
        foreach (var b in blocks)
        {
            if (before != null)
                _y += unit * (b.Kind == ModTextKind.Heading ? 16 : b.Kind == ModTextKind.Item && before.Kind == ModTextKind.Item ? 4 : 9);
            before = b;
            var style = b.Kind == ModTextKind.Heading
                ? b.Level switch { 1 => ModTextStyle.Heading1, 2 => ModTextStyle.Heading2, _ => ModTextStyle.Heading3 }
                : ModTextStyle.Body;
            (_left, _right, _lineHeight) = (0, width, line(style));

            if (b.Kind == ModTextKind.Code)
            {
                float top = _y, pad = 8 * unit;
                (_left, _right, _lineHeight) = (pad, width - pad, line(ModTextStyle.Code));
                _y += pad;
                _x = _left;
                foreach (var s in b.Spans) Flow(s.Text, ModTextStyle.Code, -1, keepSpaces: true);
                _y += _lineHeight + pad;
                CodeBoxes.Add(new(0, top, width, _y - top));
                continue;
            }
            if (b.Kind == ModTextKind.Item)
            {
                float indent = Math.Min((4 + b.Level * 20) * unit, width / 4);
                float mark = Measure(b.Marker, ModTextStyle.Bold);
                Runs.Add(new(b.Marker, ModTextStyle.Bold, indent, _y, mark, _lineHeight, -1));
                _left = Math.Min(indent + Math.Max(mark + 8 * unit, 22 * unit), width / 2);
            }
            _x = _left;
            foreach (var s in b.Spans)
            {
                int link = -1;
                if (s.Link != null)
                {
                    link = Links.Count;
                    Links.Add((s.Link, []));
                }
                Flow(s.Text, s.Code ? ModTextStyle.Code : s.Bold && style == ModTextStyle.Body ? ModTextStyle.Bold : style, link);
            }
            _y += _lineHeight;
        }
        Height = _y;
    }

    float Measure(string text, ModTextStyle style)
    {
        if (!_widths.TryGetValue((text, style), out var w))
            _widths[(text, style)] = w = _measure(text, style);
        return w;
    }

    void NewLine()
    {
        _x = _left;
        _y += _lineHeight;
    }

    void Flow(string text, ModTextStyle style, int link, bool keepSpaces = false)
    {
        float space = Measure(" ", style);
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == '\n') { NewLine(); i++; continue; }
            if (text[i] == ' ')
            {
                if (_x > _left || keepSpaces) _x += space;
                i++;
                continue;
            }
            int end = i;
            while (end < text.Length && text[end] is not (' ' or '\n')) end++;
            Word(text[i..end], style, link, glued: i == 0);
            i = end;
        }
    }

    void Word(string word, ModTextStyle style, int link, bool glued)
    {
        float w = Measure(word, style);
        // A full stop right after a link or a bold word stays on its line.
        bool stays = glued && word.Length == 1 && char.IsPunctuation(word[0]) && word[0] != '(';
        if (_x + w > _right && _x > _left && !stays) NewLine();
        while (_x + w > _right && word.Length > 1)
        {
            // Longer than a whole line: cut it, never through a letter with its accents or an emoji.
            int fit = Fit(word, style);
            if (fit >= word.Length) break;
            Put(word[..fit], style, link, _measure(word[..fit], style));
            word = word[fit..];
            w = _measure(word, style);
            NewLine();
        }
        Put(word, style, link, w);
    }

    int Fit(string word, ModTextStyle style)
    {
        var at = StringInfo.ParseCombiningCharacters(word);
        int lo = 1, hi = Math.Min(at.Length, 500);   // number of whole letters that fit, at least one
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            int length = mid < at.Length ? at[mid] : word.Length;
            if (_x + _measure(word[..length], style) <= _right) lo = mid; else hi = mid - 1;
        }
        return lo < at.Length ? at[lo] : word.Length;
    }

    void Put(string text, ModTextStyle style, int link, float width)
    {
        // Code has a smaller font: lower it to the base of the words around it.
        float height = style == ModTextStyle.Code ? Math.Min(_line(style), _lineHeight) : _lineHeight;
        Runs.Add(new(text, style, _x, _y + (_lineHeight - height) * 0.7f, width, height, link));
        if (link >= 0) Links[link].Boxes.Add(new(_x, _y, width, _lineHeight));
        _x += width;
    }

    /// <summary>Link under a point, or -1.</summary>
    public int LinkAt(float x, float y) => Links.FindIndex(l => l.Boxes.Any(b => b.Contains(x, y)));

    /// <summary>
    /// What Up/Down does while the text has the focus: choose the next link when it is on screen, else
    /// scroll, and leave the text only at its end. So every link and every line can be reached with two
    /// keys. All values are in the layout's own coordinates; <paramref name="viewTop"/> is the first visible
    /// line and may be negative when the text starts lower on the page.
    /// </summary>
    public (int Link, float Scroll, bool Leave) Step(bool down, int link, float viewTop, float viewHeight)
    {
        float viewBottom = viewTop + viewHeight, step = Math.Max(40, Math.Min(viewHeight * 0.6f, 160));
        bool Visible(int i) => Links[i].Boxes is { Count: > 0 } b && b[0].Y >= viewTop - 1 && b[0].Y + b[0].Height <= viewBottom + 1;
        if (link >= 0 && (link >= Links.Count || !Visible(link))) link = -1;   // scrolled away with the mouse
        if (down)
        {
            int next = link + 1;
            if (link < 0) while (next < Links.Count && !Visible(next) && Links[next].Boxes is { Count: > 0 } b && b[0].Y < viewTop) next++;
            if (next < Links.Count && Visible(next)) return (next, 0, false);
            float rest = Height - viewBottom;
            return rest > 1 ? (link, Math.Min(step, rest), false) : (link, 0, true);
        }
        int prev = link < 0 ? Links.Count - 1 : link - 1;
        if (link < 0) while (prev >= 0 && !Visible(prev) && Links[prev].Boxes is { Count: > 0 } b && b[0].Y > viewTop) prev--;
        if (prev >= 0 && Visible(prev)) return (prev, 0, false);
        return viewTop > 1 ? (link, -Math.Min(step, viewTop), false) : (link, 0, true);
    }
}
