namespace RecompOne.Runtime.Modding.Store;

/// <summary>
/// File names that look like game data. Store mods must be the author's own work, so the
/// pack tool refuses them and the installer rejects zips that contain them.
/// </summary>
public static class GameDataRules
{
    public static readonly string[] BlockedExtensions =
        [".bin", ".cue", ".chd", ".iso", ".nsf", ".nsd", ".str", ".xa"];

    public static readonly string[] BlockedFolders = ["disc", "dumps", "captures"];

    /// <summary>Reason the relative path is refused, or null when it is fine.</summary>
    public static string? Check(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').Trim('/');
        if (rel.Length == 0) return null;
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (BlockedFolders.Contains(segments[i], StringComparer.OrdinalIgnoreCase))
                return $"'{rel}': folder '{segments[i]}/' may hold game data";
        }
        var ext = Path.GetExtension(segments[^1]);
        if (BlockedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return $"'{rel}': {ext} files look like game data";
        return null;
    }

    /// <summary>
    /// Game data under another name, from the first bytes of a file (2 KiB is enough).
    /// Used when an entry is reviewed; null when nothing is recognised, which proves nothing.
    /// </summary>
    public static string? CheckContent(ReadOnlySpan<byte> head, long fileSize)
    {
        if (head.StartsWith("MComprHD"u8)) return "is a CHD disc image";
        if (head.StartsWith("PS-X EXE"u8)) return "is a PlayStation executable";
        ReadOnlySpan<byte> sync = [0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0];
        if (head.StartsWith(sync)) return "is a raw disc image";
        if (fileSize > 0 && fileSize % 65536 == 0 && head.Length > 1 && head[0] == 0x34 && head[1] == 0x12)
            return "looks like a level (NSF) file";
        if (head.StartsWith("pBAV"u8) || head.StartsWith("pQES"u8)) return "is a PlayStation sound bank or sequence";
        return null;
    }

    /// <summary>Same as <see cref="Check"/> for a folder entry (name without a file).</summary>
    public static string? CheckFolder(string relativeFolder)
    {
        var rel = relativeFolder.Replace('\\', '/').Trim('/');
        foreach (var seg in rel.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (BlockedFolders.Contains(seg, StringComparer.OrdinalIgnoreCase))
                return $"'{rel}/': folder '{seg}/' may hold game data";
        }
        return null;
    }
}
