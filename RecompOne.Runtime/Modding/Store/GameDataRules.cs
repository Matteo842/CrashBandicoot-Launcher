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
