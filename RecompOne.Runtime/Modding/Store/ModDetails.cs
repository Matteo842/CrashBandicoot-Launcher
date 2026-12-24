using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace RecompOne.Runtime.Modding.Store;

/// <summary>
/// The long description of a mod: the <c>README.md</c> next to its <c>mod.json</c>. The store index
/// holds a copy (<c>details</c>), an installed mod shows its own file.
/// </summary>
public static class ModDetails
{
    public const string FileName = "README.md";

    /// <summary>Longest text the store takes, in characters. Longer installed files are cut when shown.</summary>
    public const int MaxLength = 6000;

    // Always more than MaxLength characters, so a longer file is still seen as too long.
    const int MaxReadBytes = 64 * 1024;

    /// <summary>What a new mod starts with. Never shown or published while it is unchanged.</summary>
    public const string Starter =
        """
        ## What it does

        Write here what changes in the game, in one or two sentences.

        ## How to use

        1. Write here the first step, for example which button to hold.
        2. Write here what happens then.

        ## Settings

        Write here what can be changed and where. Delete this part if there is nothing to change.

        """;

    static readonly string[] StarterLines =
        [.. Normalize(Starter).Split('\n').Where(l => l.Contains("Write here", StringComparison.Ordinal))];

    /// <summary>One form for every copy: LF line ends, spaces for tabs, no BOM, no blank ends.</summary>
    public static string Normalize(string? text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Trim('\uFEFF', ' ', '\n');

    public static bool IsStarter(string? text) =>
        string.Join(' ', Normalize(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        == string.Join(' ', Normalize(Starter).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>True when lines of the starter are still there.</summary>
    public static bool HasStarterLines(string text) => StarterLines.Any(l => text.Contains(l, StringComparison.Ordinal));

    /// <summary>Why the store does not take this text, or null.</summary>
    public static string? Problem(string text)
    {
        if (text.Length > MaxLength) return $"is longer than {MaxLength} characters ({text.Length})";
        foreach (var r in text.EnumerateRunes())
            if (r.Value != '\n' && !IsVisible(r))
                return $"has control or invisible characters (U+{r.Value:X4})";
        return null;
    }

    /// <summary>False for control characters, text direction marks and other characters nobody sees.</summary>
    internal static bool IsVisible(Rune r) => r.Value == 0x200D /* joins emoji */ || Rune.GetUnicodeCategory(r)
        is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator);

    // ---- Reading ----

    static readonly ConcurrentDictionary<string, (DateTime Time, long Size, string? Text)> _cache = new();

    /// <summary>
    /// The README of a mod folder or a mod .zip, or null when there is none, it is empty, or it is
    /// the untouched starter. Never throws. Remembered until the file changes.
    /// </summary>
    public static string? Read(string? modPath)
    {
        if (string.IsNullOrEmpty(modPath)) return null;
        try
        {
            bool folder = Directory.Exists(modPath);
            if ((folder ? FindFile(modPath) : modPath) is not { } path) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget != null) return null;
            if (_cache.TryGetValue(file.FullName, out var known) && known.Time == file.LastWriteTimeUtc && known.Size == file.Length)
                return known.Text;
            string? text = folder ? ReadStream(file.OpenRead()) : ReadZip(file.FullName);
            _cache[file.FullName] = (file.LastWriteTimeUtc, file.Length, text);
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>README of every mod in mods/ that has one, by mod id.</summary>
    public static IReadOnlyDictionary<string, string> Installed()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var m in ModLoader.DiscoverInfos())
                if (Read(m.SourcePath) is { } text) map[m.Id] = text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return map;
    }

    /// <summary>Is this path, inside a mod, its README?</summary>
    public static bool IsReadme(string rel) => rel.Equals(FileName, StringComparison.OrdinalIgnoreCase);

    // "readme.md" counts too, also where file names are case-sensitive. The exact name wins.
    static string? FindFile(string folder) => Directory.EnumerateFiles(folder)
        .Where(p => IsReadme(Path.GetFileName(p)))
        .OrderBy(p => Path.GetFileName(p) == FileName ? 0 : 1).ThenBy(p => p, StringComparer.Ordinal).FirstOrDefault();

    static string? ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.Entries.Where(e => IsReadme(e.FullName))
            .OrderBy(e => e.FullName == FileName ? 0 : 1).ThenBy(e => e.FullName, StringComparer.Ordinal).FirstOrDefault();
        return entry == null ? null : ReadStream(entry.Open());
    }

    static string? ReadStream(Stream stream)
    {
        using var s = stream;
        var buf = new byte[MaxReadBytes];
        int n = s.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
        using var reader = new StreamReader(new MemoryStream(buf, 0, n), Encoding.UTF8);
        var text = Normalize(reader.ReadToEnd());
        return text.Length == 0 || IsStarter(text) ? null : text;
    }
}
