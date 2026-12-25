using System.Numerics;
using ImGuiNET;

namespace RecompOne.Runtime.Host.Window;

/// <summary>Controls of the free camera, bottom left. H hides them for a clean screenshot.</summary>
internal static class FreeCamOverlay
{
    const ImGuiWindowFlags Flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize
        | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav
        | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoDocking;

    public static void Draw()
    {
        if (!FreeCam.Active || !FreeCam.ShowHelp) return;
        var vp = ImGui.GetMainViewport();
        float ui = Math.Clamp(ImGui.GetIO().FontGlobalScale, 1f, 2.5f);
        ImGui.SetNextWindowPos(vp.WorkPos + new Vector2(12 * ui, vp.WorkSize.Y - 12 * ui), ImGuiCond.Always, new Vector2(0f, 1f));
        ImGui.SetNextWindowBgAlpha(0.6f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        if (ImGui.Begin("##free-cam", Flags))
        {
            ImGui.TextUnformatted($"FREE CAMERA   {(FreeCam.TimeStopped ? "game stopped" : "game running")}   {FreeCam.Speed:0.#} m/s");
            if (InputManager.IsConnected)
            {
                ImGuiEx.TextDisabled("Left stick move, right stick look, L2/R2 down/up, R1 fast, L1 slow");
                ImGuiEx.TextDisabled("Triangle stop/run the game, Square reset, Circle exit");
            }
            ImGuiEx.TextDisabled("WASD move, Q/E down/up, drag the mouse or arrows to look");
            ImGuiEx.TextDisabled("Wheel speed, Shift fast, Ctrl slow, T stop/run the game");
            ImGuiEx.TextDisabled("J counters, R reset, H hide this, "
                + (Config.ConfigManager.View.FreeCamHotkey ? "F4 exit" : "exit from the Developer Menu"));
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }
}
