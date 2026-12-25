namespace RecompOne.Runtime.Config;

/// <summary>
/// Settings and memory card writes. They also run in the middle of a level (AutoTune,
/// FPS keys, the game's own save), where a file held for a moment by an antivirus, a
/// backup or a cloud sync used to throw into the game loop and close the game.
/// </summary>
static class SafeFile
{
    const int Attempts = 4;

    /// <summary>
    /// Replace <paramref name="path"/> with <paramref name="data"/> through a temporary
    /// file, so a write cut short never leaves half a file. False (and a log line) when
    /// it cannot be written; never throws for an I/O or access error.
    /// </summary>
    public static bool Write(string path, byte[] data)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= Attempts)
                {
                    Console.Error.WriteLine($"[Config] could not write {Path.GetFileName(path)}: {e.Message}");
                    return false;
                }
                Thread.Sleep(15 * attempt);
            }
        }
    }

    public static bool Write(string path, string text) =>
        Write(path, new System.Text.UTF8Encoding(false).GetBytes(text));
}
