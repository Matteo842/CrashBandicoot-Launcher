using System.Numerics;
using ImGuiNET;
using RecompOne.Runtime.Modding;

namespace RecompOne.Runtime.Host.Window;

/// <summary>Draws <see cref="ModHud"/> on the game image, in the same style as the box counter.</summary>
internal static class ModHudOverlay
{
    public static void Draw()
    {
        var lines = ModHud.Lines();
        if (lines.Count == 0 || OutputPanel.ImageFrame != ImGui.GetFrameCount()) return;
        var min = OutputPanel.HudMin;
        var max = OutputPanel.HudMax;
        float h = max.Y - min.Y;
        if (h < 32f) return;

        ImGui.SetNextWindowPos(min);
        ImGui.SetNextWindowSize(max - min);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        if (ImGui.Begin("##mod-hud", Flags))
        {
            var dl = ImGui.GetWindowDrawList();
            float margin = h * 0.05f;
            float topY = min.Y + h * 0.16f;   // below the game's own fruit and lives row
            float rightY = topY;
            foreach (var line in lines)
            {
                bool top = line.Spot == HudSpot.Top;
                float px = Math.Max(14f, h * (top ? 0.06f : 0.042f));
                var size = CrashUi.HudTextSize(line.Text, px);
                float room = max.X - min.X - margin * 2f;
                if (size.X > room)
                {
                    px *= room / size.X;
                    size = CrashUi.HudTextSize(line.Text, px);
                }
                var pos = top
                    ? new Vector2((min.X + max.X - size.X) * 0.5f, topY)
                    : new Vector2(max.X - margin - size.X, rightY);
                CrashUi.HudText(dl, line.Text, pos, px, line.Color switch
                {
                    HudColor.Good => CrashUi.HudTone.Gem,
                    HudColor.Muted => CrashUi.HudTone.Lost,
                    _ => CrashUi.HudTone.Wumpa,
                });
                if (top) topY += size.Y * 1.15f;
                else rightY += size.Y * 1.15f;
            }
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    const ImGuiWindowFlags Flags =
        ImGuiWindowFlags.NoDecoration |
        ImGuiWindowFlags.NoInputs |
        ImGuiWindowFlags.NoBackground |
        ImGuiWindowFlags.NoSavedSettings |
        ImGuiWindowFlags.NoFocusOnAppearing |
        ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoDocking |
        ImGuiWindowFlags.NoMove;
}
