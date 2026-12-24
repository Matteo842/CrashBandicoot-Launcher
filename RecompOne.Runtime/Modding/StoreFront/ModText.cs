using System.Diagnostics;
using System.Globalization;
using System.Text;
using RecompOne.Runtime.Modding.Store;

namespace RecompOne.Runtime.Modding.StoreFront;

public enum ModTextKind { Heading, Paragraph, Item, Code }

/// <summary>
/// A piece of text. With <see cref="Link"/> set, <see cref="Text"/> is that same address: a link can
/// never show one place and open another.
/// </summary>
public sealed record ModTextSpan(string Text, bool Bold = false, bool Code = false, string? Link = null);

/// <summary><paramref name="Level"/>: 1–3 for a heading, 0–2 for the depth of a list item. <paramref name="Marker"/>: "•" or "3.".</summary>
public sealed record ModTextBlock(ModTextKind Kind, int Level, string Marker, IReadOnlyList<ModTextSpan> Spans);

/// <summary>
/// Reads the small part of Markdown that a mod's README may use: headings, paragraphs, lists, bold,
/// inline code, code blocks, links. The text is from strangers: everything else (HTML, images, tables)
/// stays plain text, nothing is ever loaded, and any input gives a short list of plain blocks.
/// </summary>
public static class ModText
{
    public const string Title = "How to use";
    public const string Byline = "Written by the author of the mod.";

    // More than any real README of ModDetails.MaxLength characters has.
    const int MaxBlocks = 400, MaxSpans = 1200, MaxUrl = 300;

    static readonly ModTextBlock Cut =
        new(ModTextKind.Paragraph, 0, "", [new("(The rest is left out: the text is too long.)")]);

    public static IReadOnlyList<ModTextBlock> Parse(string? text)
    {
        var clean = Clean(text, out bool cut);
        var blocks = new List<ModTextBlock>();
        int spans = 0;
        var open = new StringBuilder();   // text lines of the block being read
        var (kind, level, marker) = (ModTextKind.Paragraph, 0, "");

        void Add(ModTextKind k, int l, string m, List<ModTextSpan> s)
        {
            if (s.Count == 0) return;
            if (blocks.Count >= MaxBlocks || spans + s.Count > MaxSpans) { cut = true; return; }
            spans += s.Count;
            blocks.Add(new(k, l, m, s));
        }
        void Close()
        {
            if (open.Length > 0) Add(kind, level, marker, Inline(open.ToString()));
            open.Clear();
            (kind, level, marker) = (ModTextKind.Paragraph, 0, "");
        }

        var lines = clean.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = raw.Trim(' ');
            int indent = raw.Length - raw.TrimStart(' ').Length;

            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                Close();
                var fence = line[..3];
                var code = new List<string>();
                while (++i < lines.Length && !lines[i].TrimStart(' ').StartsWith(fence, StringComparison.Ordinal))
                    code.Add(lines[i].TrimEnd(' '));
                var body = string.Join('\n', code).Trim('\n');
                if (body.Length > 0) Add(ModTextKind.Code, 0, "", [new(body, Code: true)]);
                continue;
            }
            if (line.Length == 0) { Close(); continue; }

            if (open.Length > 0 && kind == ModTextKind.Paragraph && (Only(line, '=') || line.Length > 1 && Only(line, '-')))
            {
                (kind, level) = (ModTextKind.Heading, line[0] == '=' ? 1 : 2);   // title with a line under it
                Close();
                continue;
            }
            if (line.Length > 2 && (Only(line, '-') || Only(line, '*') || Only(line, '_'))) { Close(); continue; }

            int hashes = line.Length - line.TrimStart('#').Length;
            if (hashes is >= 1 and <= 6 && line.Length > hashes && line[hashes] == ' ')
            {
                Close();
                Add(ModTextKind.Heading, Math.Min(hashes, 3), "", Inline(line[hashes..].Trim(' ').TrimEnd('#').TrimEnd(' ')));
                continue;
            }
            if (ListMarker(line) is { Length: > 0 } mark)
            {
                Close();
                (kind, level) = (ModTextKind.Item, indent < 2 ? 0 : indent < 5 ? 1 : 2);
                marker = char.IsAsciiDigit(mark[0]) ? mark[..^1] + "." : "•";
                open.Append(line[mark.Length..].TrimStart(' '));
                continue;
            }
            if (line[0] == '>') line = line.TrimStart('>', ' ');
            if (line.Length == 0) { Close(); continue; }
            if (open.Length > 0) open.Append(open[^1] == '\n' ? "" : " ");
            open.Append(line);
            if (raw.EndsWith("  ", StringComparison.Ordinal)) open.Append('\n');   // two spaces: new line
        }
        Close();
        if (cut) blocks.Add(Cut);
        return blocks;
    }

    static bool Only(string line, char c) => line.AsSpan().TrimStart(c).IsEmpty;

    /// <summary>"-", "*", "+", "3." or "3)" when the line starts with one and a space, else "".</summary>
    static string ListMarker(string line)
    {
        int n = 0;
        if (line[0] is '-' or '*' or '+') n = 1;
        else
        {
            while (n < line.Length && n < 9 && char.IsAsciiDigit(line[n])) n++;
            n = n > 0 && n < line.Length && line[n] is '.' or ')' ? n + 1 : 0;
        }
        return n > 0 && n < line.Length && line[n] == ' ' ? line[..n] : "";
    }

    /// <summary>
    /// No control, direction or invisible characters, no broken surrogates, no piles of accents that
    /// would paint over other lines, never more than the store's limit.
    /// </summary>
    static string Clean(string? text, out bool cut)
    {
        // The raw text may be huge: cut before the work, then again at the exact limit.
        text ??= "";
        cut = text.Length > ModDetails.MaxLength * 4;
        text = ModDetails.Normalize(cut ? text[..(ModDetails.MaxLength * 4)] : text)
            .Replace('\u2028', '\n').Replace('\u2029', '\n');
        var sb = new StringBuilder(Math.Min(text.Length, ModDetails.MaxLength));
        int marks = 0;
        foreach (var r in text.EnumerateRunes())
        {
            if (r.Value != '\n' && !ModDetails.IsVisible(r)) continue;
            marks = Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ? marks + 1 : 0;
            if (marks > 3) continue;
            if (sb.Length + r.Utf16SequenceLength > ModDetails.MaxLength) { cut = true; break; }
            sb.Append(r.ToString());
        }
        return sb.ToString();
    }

    // ---- Inside a paragraph ----

    static List<ModTextSpan> Inline(string s)
    {
        var list = new List<ModTextSpan>();
        var sb = new StringBuilder();
        string? bold = null, italic = null;   // the marker that ends it
        void Flush()
        {
            if (sb.Length > 0) list.Add(new(sb.ToString(), Bold: bold != null));
            sb.Clear();
        }
        void Link(string url)
        {
            Flush();
            list.Add(new(url, Link: url));
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '\\' when i + 1 < s.Length && !char.IsAsciiLetterOrDigit(s[i + 1]) && s[i + 1] is > ' ' and < '\u007F':
                    sb.Append(s[++i]);
                    continue;

                case '`':
                {
                    int n = 1;
                    while (i + n < s.Length && s[i + n] == '`') n++;
                    int end = s.IndexOf(new string('`', n), i + n, StringComparison.Ordinal);
                    if (end > i + n)
                    {
                        Flush();
                        list.Add(new(s[(i + n)..end], Bold: bold != null, Code: true));
                        i = end + n - 1;
                        continue;
                    }
                    sb.Append('`', n);
                    i += n - 1;
                    continue;
                }

                case '*' or '_':
                {
                    var mark = i + 1 < s.Length && s[i + 1] == c ? new string(c, 2) : c.ToString();
                    if (mark == (mark.Length == 2 ? bold : italic) && i > 0 && s[i - 1] != ' ')
                    {
                        Flush();
                        if (mark.Length == 2) bold = null; else italic = null;
                        i += mark.Length - 1;
                        continue;
                    }
                    if ((mark.Length == 2 ? bold : italic) == null && Opens(s, i, mark))
                    {
                        Flush();
                        if (mark.Length == 2) bold = mark; else italic = mark;
                        i += mark.Length - 1;
                        continue;
                    }
                    sb.Append(mark);
                    i += mark.Length - 1;
                    continue;
                }

                case '!' when i + 1 < s.Length && s[i + 1] == '[' && Target(s, i + 1) is { } image:
                    // A picture is never loaded: only its text stays.
                    sb.Append(image.Label);
                    i = image.End;
                    continue;

                case '[' when Target(s, i) is { } link:
                {
                    var label = link.Label;
                    if (label.StartsWith("![", StringComparison.Ordinal) && Target(label, 1) is { } badge) label = badge.Label;
                    label = label.Replace("*", "").Replace("`", "").Trim();
                    i = link.End;
                    var url = SafeUrl(link.Url);
                    // The words of the link, then where it really goes. Only the address can be clicked.
                    bool words = label.Length > 0 && (url == null || SafeUrl(label) != url);
                    bool target = link.Url.Length > 0 && link.Url[0] != '#';
                    if (words) sb.Append(label).Append(target ? " (" : "");
                    if (url != null) Link(url);
                    else if (target) sb.Append(link.Url);
                    if (words && target) sb.Append(')');
                    continue;
                }

                case '<' when s.IndexOf('>', i) is var gt && gt > 0 && SafeUrl(s[(i + 1)..gt]) is { } auto:
                    Link(auto);
                    i = gt;
                    continue;

                case 'h' when string.CompareOrdinal(s, i, "https://", 0, 8) == 0 && (i == 0 || !char.IsLetterOrDigit(s[i - 1])):
                {
                    int end = i;
                    while (end < s.Length && s[end] is not (' ' or '\n' or '<' or '>' or '"' or '`' or '*' or '|')) end++;
                    while (s[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or '\''
                           || s[end - 1] == ')' && !s.AsSpan(i, end - i).Contains('(')) end--;
                    if (SafeUrl(s[i..end]) is { } bare) Link(bare);
                    else sb.Append(s, i, end - i);
                    i = end - 1;
                    continue;
                }
            }
            sb.Append(c);
        }
        Flush();
        return list.Any(x => !string.IsNullOrWhiteSpace(x.Text)) ? list : [];
    }

    /// <summary>A bold/italic marker counts only when it touches a word and another one closes it.</summary>
    static bool Opens(string s, int i, string mark)
    {
        int next = i + mark.Length;
        if (next >= s.Length || s[next] is ' ' or '\n') return false;
        if (mark[0] == '_' && i > 0 && char.IsLetterOrDigit(s[i - 1])) return false;   // snake_case
        for (int end = s.IndexOf(mark, next + 1, StringComparison.Ordinal), tries = 0;
             end > 0 && tries < 20; end = s.IndexOf(mark, end + 1, StringComparison.Ordinal), tries++)
            if (s[end - 1] != ' ') return true;
        return false;
    }

    /// <summary>"[label](url)" at <paramref name="i"/>, or null. <c>End</c> is the last character of it.</summary>
    static (string Label, string Url, int End)? Target(string s, int i)
    {
        int depth = 0, close = -1, stop = Math.Min(s.Length, i + 600);
        for (int k = i; k < stop && close < 0; k++)
        {
            if (s[k] == '[') depth++;
            else if (s[k] == ']' && --depth == 0) close = k;
        }
        if (close < 0 || close + 1 >= s.Length || s[close + 1] != '(') return null;
        depth = 0;
        for (int k = close + 1; k < Math.Min(s.Length, close + 1200); k++)
        {
            if (s[k] == '(') depth++;
            else if (s[k] == ')' && --depth == 0)
            {
                var url = s[(close + 2)..k].Trim();
                int space = url.IndexOf(' ');   // [label](url "title")
                if (space > 0) url = url[..space];
                return (s[(i + 1)..close], url.Trim('<', '>'), k);
            }
        }
        return null;
    }

    /// <summary>
    /// The address as it may be shown and opened, or null: only https, no user name in it
    /// (https://github.com@other.site), look-alike letters of the host written out (xn--…).
    /// </summary>
    public static string? SafeUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxUrl
            || !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || text.Any(c => c is ' ' or '\\' || char.IsControl(c))
            || !Uri.TryCreate(text, UriKind.Absolute, out var u)
            || u.Scheme != Uri.UriSchemeHttps || u.UserInfo.Length > 0 || u.IdnHost.Length == 0) return null;
        var port = u.IsDefaultPort ? "" : ":" + u.Port.ToString(CultureInfo.InvariantCulture);
        var url = $"https://{(u.HostNameType == UriHostNameType.IPv6 ? u.Host : u.IdnHost)}{port}{u.PathAndQuery}{u.Fragment}";
        return url.Length <= MaxUrl && url.All(c => c is > ' ' and < '\u007F') ? url : null;
    }

    /// <summary>Every address in the text, for the person who reviews a submission.</summary>
    public static IReadOnlyList<string> Links(IEnumerable<ModTextBlock> blocks) =>
        [.. blocks.SelectMany(b => b.Spans).Select(s => s.Link).OfType<string>().Distinct()];

    /// <summary>Desktop: open a link the user chose in the default browser. Checked again here.</summary>
    public static void OpenLink(string? url)
    {
        if (SafeUrl(url) is not { } safe) return;
        try { Process.Start(new ProcessStartInfo(safe) { UseShellExecute = true })?.Dispose(); }
        catch { /* no browser */ }
    }
}
