namespace RecompOne.Runtime.Modding;

/// <summary>
/// Files a mod keeps for the user, such as settings and records. They live in
/// <c>mods/.data/&lt;id&gt;/</c>, not in the mod's own folder: an update replaces that one.
/// </summary>
public static class ModData
{
    /// <summary>The mod's data folder, created when missing.</summary>
    public static string Folder(string modId)
    {
        if (!Store.ModPackager.IsValidId(modId)) throw new ArgumentException($"not a mod id: '{modId}'", nameof(modId));
        return Directory.CreateDirectory(Path.Combine(AppPaths.ModsDir, ".data", modId)).FullName;
    }

    /// <summary>The text of a data file, or null when there is none or it cannot be read.</summary>
    public static string? Read(string modId, string file)
    {
        try { return File.ReadAllText(FilePath(modId, file)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Write a data file in one step: a crash leaves the old one, never half of the new one.</summary>
    public static bool Write(string modId, string file, string text)
    {
        try
        {
            var path = FilePath(modId, file);
            File.WriteAllText(path + ".tmp", text);
            File.Move(path + ".tmp", path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[Mods] {modId}: could not save {file}: {ex.Message}");
            return false;
        }
    }

    static string FilePath(string modId, string file)
    {
        if (file.Length == 0 || file != Path.GetFileName(file) || file.StartsWith('.'))
            throw new ArgumentException($"not a plain file name: '{file}'", nameof(file));
        return Path.Combine(Folder(modId), file);
    }
}
