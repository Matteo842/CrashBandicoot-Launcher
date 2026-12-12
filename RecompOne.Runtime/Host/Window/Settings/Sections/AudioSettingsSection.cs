using ImGuiNET;
using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Host.Window;

internal sealed class AudioSettingsSection : ISettingsSection
{
    public string Id => "audio";
    public string Title => "Audio";
    public int Order => 10;

    public void Draw()
    {
        var game = ConfigManager.Game;

        float volume = game.MasterVolume;
        if (ImGui.SliderFloat("Master Volume", ref volume, 0f, 1f, "%.2f"))
        {
            game.MasterVolume = Math.Clamp(volume, 0f, 1f);
            Audio.SetMasterVolume(game.Muted ? 0f : game.MasterVolume);
            ConfigManager.SaveGame();
        }

        bool muted = game.Muted;
        if (ImGui.Checkbox("Mute", ref muted))
        {
            game.Muted = muted;
            Audio.SetMasterVolume(muted ? 0f : game.MasterVolume);
            ConfigManager.SaveGame();
        }

        bool lowLatency = game.LowLatencyAudio;
        if (ImGui.Checkbox("Low-latency audio", ref lowLatency))
        {
            game.LowLatencyAudio = lowLatency;
            ConfigManager.SaveGame();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Sounds play about 0.15 s sooner. Turn off if the sound crackles. Applies on next game start.");
    }
}
