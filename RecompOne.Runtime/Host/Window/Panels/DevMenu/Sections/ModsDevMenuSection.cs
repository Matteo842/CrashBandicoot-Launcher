using System.Numerics;
using ImGuiNET;
using RecompOne.Runtime.Modding;

namespace RecompOne.Runtime.Host.Window;

/// <summary>Mods list, asset reload and mod-registered menus (their only home since the top bar was slimmed).</summary>
internal sealed class ModsDevMenuSection : IDevMenuSection
{
    public string Id => "mods";
    public string Title => "Mods";
    public int Order => 28;

    public void Draw()
    {
        ImGui.TextUnformatted($"{ModLoader.LoadedMods.Count} mod(s) loaded");
        ImGuiEx.TextDisabled("Enable mods or get new ones in Mods...; C# mods apply after a restart.");
        ImGui.Spacing();

        if (ImGui.Button("Mods...", new Vector2(-1, 0)))
            if (PanelManager.Get<ModsPopup>() is { } popup) popup.IsOpen = true;

        if (ImGui.Button("Reload assets", new Vector2(-1, 0)))
            ModLoader.ReloadAssets();
        ImGuiEx.TextDisabled("PNG / disc packs. C# hooks need a restart.");

        ImGui.Spacing();
        ImGui.TextUnformatted("HD textures");
        bool hd = Hle.HdTextures.ReplaceEnabled;
        if (ImGui.Checkbox("Use HD texture packs", ref hd))
        {
            Hle.HdTextures.ReplaceEnabled = hd;
            Config.ConfigManager.Game.HdTextures = hd;
            Config.ConfigManager.SaveGame();
        }
        ImGuiEx.TextDisabled($"{Hle.HdTextures.PackCount} HD texture(s) from active mods, {Hle.HdTextures.ReplacedThisSession} in use");
        bool dump = Hle.HdTextures.DumpEnabled;
        if (ImGui.Checkbox("Dump textures (for pack authors)", ref dump))
        {
            Hle.HdTextures.DumpEnabled = dump;
            Config.ConfigManager.Game.DumpTextures = dump;
            Config.ConfigManager.SaveGame();
        }
        ImGuiEx.TextDisabled(dump
            ? $"{Hle.HdTextures.DumpedCount} written to dumps/textures. Never share dumps."
            : "Writes each new texture once as PNG, named by hash.");

        if (!MenuRegistry.HasMenus) return;
        ImGui.Spacing();
        ImGui.TextUnformatted("Mod menus");
        MenuRegistry.DrawMenus();
    }
}
