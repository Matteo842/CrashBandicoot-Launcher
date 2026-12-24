// The editor's window and main loop. Started by Program.cs (its own program, built from
// the source code) or by ModEntry.cs (the store mod, in a process of the game's program).
using Silk.NET.Maths;
using Silk.NET.Windowing;

namespace WideEditor;

static class App
{
    public static string Title => T("Crash Bandicoot - 16:9 Editor", "Crash Bandicoot - Editor 16:9");

    public static string LogFile => Path.Combine(Env.DataDir, "wideeditor.log");

    public static void Run(string[] args)
    {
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
