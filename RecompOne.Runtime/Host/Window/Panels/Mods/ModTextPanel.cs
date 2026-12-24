using System.Numerics;
using ImGuiNET;
using RecompOne.Runtime.Host.Window;
using RecompOne.Runtime.Modding.StoreFront;

namespace RecompOne.Runtime.Modding;

/// <summary>
/// "How to use" (README.md of a mod) in the in-game Mods window. The words go to the draw list, never
/// through ImGui calls that read a format string or an id from their text.
/// </summary>
internal sealed class ModTextPanel
{
    static readonly Vector4 CodeColor = new(0.80f, 0.84f, 0.75f, 1f);

    string? _text;
    IReadOnlyList<ModTextBlock> _blocks = [];
    ModTextLayout? _layout;
    (float Width, float Px, bool Style) _for;

    static float Size(ModTextStyle s, float px) => s switch
    {
        ModTextStyle.Heading1 => px * 1.3f,
        ModTextStyle.Heading2 => px * 1.18f,
        ModTextStyle.Heading3 => px * 1.06f,
        ModTextStyle.Code => px * 0.95f,
        _ => px,
    };

    // The game's fonts only have the Latin letters: typographic quotes and dashes would show as "?".
    static string Plain(string s) => s.Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"')
        .Replace('–', '-').Replace('—', '-').Replace("…", "...").Replace("→", "->");

    /// <summary>Draw the text in its frame at the cursor. Call inside a scrolling child window.</summary>
    public void Draw(string text, float ui)
    {
        float px = ImGui.GetFontSize(), pad = 10 * ui, width = ImGui.GetContentRegionAvail().X;
        var body = ImGui.GetFont();
        var bold = body;
        if (CrashUi.Enabled && CrashUi.PushBodyBold())
        {
            bold = ImGui.GetFont();
            ImGui.PopFont();
        }

        if (_text != text)
        {
            _text = text;
            _blocks = ModText.Parse(text);
            _layout = null;
        }
        if (_layout == null || _for != (width, px, CrashUi.Enabled))
        {
            _for = (width, px, CrashUi.Enabled);
            _layout = new ModTextLayout(_blocks, width - pad * 2, ui,
                (t, s) => Font(s).CalcTextSizeA(Size(s, px), float.MaxValue, 0f, t == "•" ? "*" : Plain(t)).X,
                s => Size(s, px) * 1.3f);
        }
        ImFontPtr Font(ModTextStyle s) => s is ModTextStyle.Body or ModTextStyle.Code ? body : bold;

        var dl = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        float head = px * 2.7f, height = head + _layout.Height + pad;
        uint sand = ImGui.GetColorU32(ImGuiCol.Text), dim = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        uint link = ImGui.GetColorU32(CrashUi.WumpaHot), code = ImGui.GetColorU32(CodeColor);
        dl.AddRectFilled(start, start + new Vector2(width, height), ImGui.GetColorU32(new Vector4(0.07f, 0.055f, 0.047f, 0.9f)));
        dl.AddRect(start, start + new Vector2(width, height), ImGui.GetColorU32(CrashUi.Wumpa with { W = 0.4f }));
        dl.AddText(bold, px, start + new Vector2(pad, px * 0.45f), ImGui.GetColorU32(CrashUi.Wumpa), ModText.Title);
        dl.AddText(body, px * 0.85f, start + new Vector2(pad, px * 1.5f), dim, ModText.Byline);

        var at = start + new Vector2(pad, head);
        foreach (var b in _layout.CodeBoxes)
            dl.AddRectFilled(at + new Vector2(b.X, b.Y), at + new Vector2(b.X + b.Width, b.Y + b.Height),
                ImGui.GetColorU32(new Vector4(0.14f, 0.115f, 0.10f, 1f)));
        float top = ImGui.GetWindowPos().Y, bottom = top + ImGui.GetWindowHeight();
        foreach (var r in _layout.Runs)
        {
            var p = at + new Vector2(r.X, r.Y);
            if (p.Y + r.Height < top || p.Y > bottom) continue;
            if (r.Text == "•")
            {
                dl.AddCircleFilled(p + new Vector2(px * 0.2f, r.Height * 0.4f), px * 0.14f, sand);
                continue;
            }
            uint color = r.Link >= 0 ? link : r.Style == ModTextStyle.Code ? code : sand;
            dl.AddText(Font(r.Style), Size(r.Style, px), p, color, Plain(r.Text));
            if (r.Link >= 0) dl.AddLine(p + new Vector2(0, r.Height * 0.85f), p + new Vector2(r.Width, r.Height * 0.85f), color);
        }

        // Links are buttons. Between them, invisible stops a few lines apart let the arrow keys and the
        // pad scroll: without anything to focus, ImGui would jump over the whole text.
        ImGui.PushID("modtext");
        float gap = Math.Max(px * 6, 60 * ui);
        for (int i = 0; i * gap < _layout.Height; i++)
        {
            float y = i * gap, h = Math.Min(gap, _layout.Height - y);
            if (h < 1) break;
            ImGui.SetCursorScreenPos(at + new Vector2(-pad * 0.5f, y));
            ImGui.PushID(i);
            ImGui.SetNextItemAllowOverlap();
            ImGui.InvisibleButton("stop", new Vector2(width - pad, h));
            ImGui.PopID();
        }
        bool canOpen = !OperatingSystem.IsAndroid();   // there the address is only shown
        for (int i = 0; canOpen && i < _layout.Links.Count; i++)
        {
            var (url, boxes) = _layout.Links[i];
            ImGui.PushID(1000 + i);
            for (int k = 0; k < boxes.Count; k++)
            {
                ImGui.PushID(k);
                ImGui.SetCursorScreenPos(at + new Vector2(boxes[k].X, boxes[k].Y));
                if (ImGui.InvisibleButton("link", new Vector2(Math.Max(1, boxes[k].Width), boxes[k].Height)))
                    ModText.OpenLink(url);
                if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                ImGui.PopID();
            }
            ImGui.PopID();
        }
        ImGui.PopID();
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(width, height));
    }
}
