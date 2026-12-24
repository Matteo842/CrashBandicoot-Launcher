// The editor as a mod: the launcher compiles these sources and runs the editor in a
// process of its own, with the libraries it already has. make_mod.py collects the files.
global using System.IO;
global using System.Threading;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Modding;

namespace WideEditor;

public sealed class ModEntry : IMod, IModTool
{
    const string Id = "matteo842.wide-editor";

    /// <summary>In the game: holding F12 opens the editor at the camera on screen.</summary>
    public void OnLoad() => FramePacing.WideEditorStarter = camera => ModLoader.StartTool(Id, "--goto", camera)?.Dispose();

    public void OnUnload() => FramePacing.WideEditorStarter = null;

    /// <summary>In the editor's own process.</summary>
    public void Run(string[] args)
    {
        Env.UseGameFolder();
        App.Run(args);
    }
}
