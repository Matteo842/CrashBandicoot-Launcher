namespace RecompOne.Runtime.Modding;

/// <summary>
/// A window of a mod that runs apart from the game, such as an editor. The launcher's own
/// program is started a second time and only runs the tool, so it has the main thread, its
/// own OpenGL and ImGui contexts, and cannot stop or slow the game.
/// Started with <see cref="ModLoader.StartTool"/>. Not available on Android.
/// </summary>
public interface IModTool
{
    /// <summary>Runs on the main thread; the process ends when it returns.</summary>
    void Run(string[] args);
}
