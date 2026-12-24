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
            float topY = min.Y + h * 0.18f;   // below the game's own fruit and lives row (it ends at 0.165)
            float rightY = topY;
            foreach (var line in lines)
            {
                bool top = line.Spot == HudSpot.Top;
                float px = Math.Max(14f, h * (top ? 0.06f : 0.042f));
                var size = TextSize(line.Text, px, top);
                float room = max.X - min.X - margin * 2f;
                if (size.X > room)
                {
                    px *= room / size.X;
                    size = TextSize(line.Text, px, top);
                }
                var pos = top
                    ? new Vector2((min.X + max.X - size.X) * 0.5f, topY)
                    : new Vector2(max.X - margin - size.X, rightY);
                var tone = line.Color switch
                {
                    HudColor.Good => CrashUi.HudTone.Gem,
                    HudColor.Muted => CrashUi.HudTone.Lost,
                    _ => CrashUi.HudTone.Wumpa,
                };
                if (top) CrashUi.HudText(dl, line.Text, pos, px, tone);
                else DrawSteady(dl, line.Text, pos, px, tone);
                if (top) topY += size.Y * 1.15f;
                else rightY += size.Y * 1.15f;
            }
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    // The font's digits have different widths, so a running number at the right edge would
    // shake: there every digit gets the room of a 0, the widest one.

    static Vector2 TextSize(string text, float px, bool top)
    {
        var size = CrashUi.HudTextSize(text, px);
        if (top) return size;
        float cell = CrashUi.HudTextSize("0", px).X;
        foreach (char ch in text)
            if (char.IsAsciiDigit(ch)) size.X += cell - CrashUi.HudTextSize(ch.ToString(), px).X;
        return size;
    }

    static void DrawSteady(ImDrawListPtr dl, string text, Vector2 pos, float px, CrashUi.HudTone tone)
    {
        float cell = CrashUi.HudTextSize("0", px).X;
        for (int i = 0; i < text.Length;)
        {
            int end = i + 1;
            bool digit = char.IsAsciiDigit(text[i]);
            if (!digit)
                while (end < text.Length && !char.IsAsciiDigit(text[end])) end++;
            string part = text[i..end];
            float w = CrashUi.HudTextSize(part, px).X;
            CrashUi.HudText(dl, part, pos with { X = pos.X + (digit ? (cell - w) * 0.5f : 0f) }, px, tone);
            pos.X += digit ? cell : w;
            i = end;
        }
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
