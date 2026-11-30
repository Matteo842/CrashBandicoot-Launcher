using ImGuiNET;
using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Host.Window;

internal sealed class DisplayDevMenuSection : IDevMenuSection
{
    public string Id => "display";
    public string Title => "Display";
    public int Order => 10;

    public void Draw()
    {
        ImGui.BeginDisabled(GameRegion.IsPal);
        bool widescreen = ConfigManager.View.Widescreen;
        if (ImGui.Checkbox("Native widescreen (16:9)", ref widescreen))
        {
            ConfigManager.View.Widescreen = widescreen;
            HostWindow.ApplyWidescreen(widescreen);
            ConfigManager.SaveView(PanelManager.Panels);
        }
        ImGui.EndDisabled();
        if (GameRegion.IsPal)
            ImGuiEx.TextDisabled("Not on PAL yet: 4:3 only.");
        ImGuiEx.TextDisabled("Native 16:9 gameplay with a wider view.");
        ImGuiEx.TextDisabled("Crates and other objects stay visible in the extra view.");
        ImGuiEx.TextDisabled("Menus, map, and cutscenes stay 4:3.");

        bool dedither = ConfigManager.View.Dedither;
        if (ImGui.Checkbox("Dedither", ref dedither))
        {
            ConfigManager.View.Dedither = dedither;
            Hle.GpuHle.Dedither = dedither;
            ConfigManager.SaveView(PanelManager.Panels);
        }
        ImGuiEx.TextDisabled("Removes dither noise");

        bool dejitter = ConfigManager.View.Dejitter;
        if (ImGui.Checkbox("Dejitter", ref dejitter))
        {
            ConfigManager.View.Dejitter = dejitter;
            Hle.GpuHle.Dejitter = dejitter;
            ConfigManager.SaveView(PanelManager.Panels);
        }
        ImGuiEx.TextDisabled("Less polygon wobble");

        bool dejitterDebug = Hle.GpuHle.DejitterDebug;
        if (ImGui.Checkbox("Show uncorrected polygons", ref dejitterDebug))
            Hle.GpuHle.DejitterDebug = dejitterDebug;
        ImGuiEx.TextDisabled("Magenta = Dejitter could not fix it");

        ImGui.Spacing();
        FrameRateSetting.DrawCombo("dev-display");

        bool showBar = !ConfigManager.View.HideTopBar;
        if (ImGui.Checkbox("Show Menu Bar", ref showBar))
        {
            ConfigManager.View.HideTopBar = !showBar;
            ConfigManager.SaveView(PanelManager.Panels);
        }
        ImGuiEx.TextDisabled("Top bar with a Dev Menu button, off by default (F1)");

        bool crashMenus = ConfigManager.View.CrashMenuStyle;
        if (ImGui.Checkbox("Crash menu style", ref crashMenus))
        {
            ConfigManager.View.CrashMenuStyle = crashMenus;
            ConfigManager.SaveView(PanelManager.Panels);
        }
        ImGuiEx.TextDisabled("Launcher look for pause, Dev Menu and Settings");
        ImGuiEx.TextDisabled("More options: Rendering");
    }
}
