using System.IO.Compression;

namespace RecompOne.Runtime.Modding.Store;

/// <summary>
/// Zip extraction for downloaded mods. Rejects path traversal, absolute paths, drive
/// letters, alternate data streams, symlinks, duplicate names, game-data files and zip
/// bombs (entry count, total size, compression ratio, real bytes vs declared size).
/// </summary>
public static class SafeZip
{
    public const int MaxEntries = 20_000;
    public const long MaxTotalBytes = 2L << 30;      // 2 GiB unpacked
    public const long MaxEntryBytes = 1L << 30;      // 1 GiB per file
    public const int MaxRatio = 200;                 // uncompressed / compressed
    const long RatioFloor = 1L << 20;                // ratio checked above 1 MiB

    /// <summary>
    /// Extract <paramref name="zipPath"/> into the empty folder <paramref name="destDir"/>.
    /// When the zip has no root <c>mod.json</c> but one top folder holding it, that folder
    /// is stripped. Returns an error text, or null on success.
    /// </summary>
    public static string? ExtractMod(string zipPath, string destDir, CancellationToken ct = default)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            return ExtractMod(zip, destDir, ct);
        }
        catch (InvalidDataException ex) { return $"not a valid zip: {ex.Message}"; }
        catch (IOException ex) { return $"zip read failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { return $"zip write failed: {ex.Message}"; }
    }

    static string? ExtractMod(ZipArchive zip, string destDir, CancellationToken ct)
    {
        if (zip.Entries.Count > MaxEntries)
            return $"zip has {zip.Entries.Count} entries (max {MaxEntries})";

        var files = new List<(ZipArchiveEntry Entry, string Rel)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long declared = 0;
        foreach (var e in zip.Entries)
        {
            var err = CheckName(e.FullName, out var rel, out bool isDir);
            if (err != null) return err;
            if (IsSymlink(e)) return $"'{e.FullName}': symbolic links are not allowed";
            if (isDir) continue;
            if (!seen.Add(rel)) return $"'{rel}': duplicate entry";
            if (e.Length < 0 || e.Length > MaxEntryBytes) return $"'{rel}': file too large";
            declared += e.Length;
            if (declared > MaxTotalBytes) return "zip unpacks to more than 2 GiB";
            if (e.Length > RatioFloor && e.CompressedLength > 0 && e.Length / e.CompressedLength > MaxRatio)
                return $"'{rel}': suspicious compression ratio";
            files.Add((e, rel));
        }

        string prefix = "";
        if (!seen.Contains("mod.json"))
        {
            var tops = files.Select(f => f.Rel.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (tops.Count == 1 && files.All(f => f.Rel.Contains('/')) && seen.Contains(tops[0] + "/mod.json"))
                prefix = tops[0] + "/";
            else
                return "mod.json not found at the zip root";
        }

        foreach (var (_, rel) in files)
        {
            var g = GameDataRules.Check(rel[prefix.Length..]);
            if (g != null) return $"refused, {g}";
        }

        var root = Path.GetFullPath(destDir);
        Directory.CreateDirectory(root);
        var rootSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        long written = 0;
        var buffer = new byte[81920];
        foreach (var (entry, relFull) in files)
        {
            ct.ThrowIfCancellationRequested();
            var rel = relFull[prefix.Length..];
            var target = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(rootSep, cmp))
                return $"'{relFull}': path leaves the mod folder";
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            long thisFile = 0;
            using (var src = entry.Open())
            using (var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int n;
                while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    thisFile += n;
                    written += n;
                    if (thisFile > entry.Length || written > MaxTotalBytes)
                        return $"'{relFull}': unpacks to more than its declared size";
                    dst.Write(buffer, 0, n);
                }
            }
            if (thisFile != entry.Length)
                return $"'{relFull}': size does not match the zip directory";
        }
        return null;
    }

    /// <summary>Validate one entry name. Directory entries end with '/'.</summary>
    internal static string? CheckName(string fullName, out string rel, out bool isDir)
    {
        rel = "";
        isDir = false;
        if (string.IsNullOrEmpty(fullName)) return "empty entry name";
        if (fullName.IndexOf('\0') >= 0) return "entry name contains NUL";
        var name = fullName.Replace('\\', '/');
        if (name.StartsWith('/')) return $"'{fullName}': absolute path";
        if (name.Length >= 2 && name[1] == ':') return $"'{fullName}': drive path";
        isDir = name.EndsWith('/');
        var segments = name.TrimEnd('/').Split('/');
        foreach (var s in segments)
        {
            if (s.Length == 0) return $"'{fullName}': empty path segment";
            if (s == "." || s == "..") return $"'{fullName}': path traversal";
            if (s.IndexOf(':') >= 0) return $"'{fullName}': ':' not allowed in names";
            if (s.Any(c => c < 0x20)) return $"'{fullName}': control character in name";
        }
        rel = string.Join('/', segments);
        if (Path.IsPathRooted(rel)) return $"'{fullName}': absolute path";
        return null;
    }

    static bool IsSymlink(ZipArchiveEntry e)
    {
        int unixMode = (e.ExternalAttributes >> 16) & 0xFFFF;
        return (unixMode & 0xF000) == 0xA000;
    }
}
