// The editor's window and main loop. Started by Program.cs (its own program, built from
// the source code) or by ModEntry.cs (the store mod, in a process of the game's program).
using RecompOne.Runtime;
using Silk.NET.Maths;
using Silk.NET.Windowing;

namespace WideEditor;

static class App
{
    public static string Title => T("Crash Bandicoot - 16:9 Editor", "Crash Bandicoot - Editor 16:9");

    public static string LogFile => Path.Combine(Env.DataDir, "wideeditor.log");

    /// <summary>One editor per game folder: a second one would write over the first one's files.
    /// With the project's own build nothing changes.</summary>
    static bool ShowOpenEditor(string[] args)
    {
        if (Env.Repo != null) return false;
        string folder = Path.Combine(AppPaths.Root, "WideEdits"), marker = Path.Combine(folder, "editor_open");
        // The open one writes its marker again every two seconds.
        if (!File.Exists(marker) || DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) > TimeSpan.FromSeconds(10)) return false;
        if (!args.Contains("--goto")) File.WriteAllText(Path.Combine(folder, "editor_goto.json"), "{}");
        return true;
    }

    public static void Run(string[] args)
    {
        if (ShowOpenEditor(args)) return;
        var prefs = Prefs.Load();
        Use(prefs.Language);
        var options = WindowOptions.Default with
        {
            Title = Title,
            Size = new Vector2D<int>(1600, 900),
            WindowState = WindowState.Maximized,
            API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(3, 3)),
            VSync = true,
        };
        var window = Window.Create(options);
        Editor? editor = null;
        window.Load += () => editor = new Editor(window, args, prefs);
        window.Render += dt => editor?.Frame(dt);
        window.Closing += () =>
        {
            editor?.Close();
            editor?.Dispose();
            editor = null;
        };
        try
        {
            window.Run();
        }
        catch (Exception e)
        {
            Directory.CreateDirectory(Env.DataDir);
            File.AppendAllText(LogFile, $"{DateTime.Now}: {e}\n");
            throw;
        }
        window.Dispose();
    }
}
