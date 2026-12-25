using ImGuiNET;
using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Host.Window;

internal sealed class FreeCamDevMenuSection : IDevMenuSection
{
    public string Id => "freecam";
    public string Title => "Free Camera";
    public int Order => 12;

    public void Draw()
    {
        bool active = FreeCam.Active;
        if (ImGui.Checkbox("Free camera", ref active))
        {
            if (active) FreeCam.Start();
            else FreeCam.Stop();
        }
        ImGuiEx.TextDisabled(GameRegion.IsPal ? "Not on PAL yet." : "Inside a level or on the island map.");

        bool stopped = FreeCam.TimeStopped;
        if (ImGui.Checkbox("Stop the game", ref stopped)) FreeCam.TimeStopped = stopped;
        bool hud = !FreeCam.HideHud;
        if (ImGui.Checkbox("Show the game's counters", ref hud)) FreeCam.HideHud = !hud;
        bool help = FreeCam.ShowHelp;
        if (ImGui.Checkbox("Show the controls on screen", ref help)) FreeCam.ShowHelp = help;

        float speed = (float)FreeCam.Speed;
        if (ImGui.SliderFloat("Speed", ref speed, 0.5f, 60f, "%.1f m/s", ImGuiSliderFlags.Logarithmic))
            FreeCam.Speed = speed;
        if (ImGui.Button("Back to the game's view")) FreeCam.ResetPose();

        ImGui.Separator();
        bool hotkey = ConfigManager.View.FreeCamHotkey;
        if (ImGui.Checkbox("F4 turns it on and off", ref hotkey))
        {
            ConfigManager.View.FreeCamHotkey = hotkey;
            ConfigManager.SaveView(PanelManager.Panels);
        }
    }
}
