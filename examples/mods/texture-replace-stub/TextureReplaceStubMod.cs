using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Modding;

/// <summary>
/// Two texture systems, zero copyrighted art.
/// <para>
/// VRAM-Load replace (<c>assets.textures</c>, PNG→BGR555): stamps a magenta checker corner
/// into each large VRAM Load so you can see it without catalog rect fingerprints. On Crash's
/// 4/8-bit texture pages the stamp lands on palette indices and shows as coloured noise:
/// that is why this system only fits 16-bit uploads.
/// </para>
/// <para>
/// HD textures (<c>assets.hdTextures</c>, <c>textures-hd/&lt;hash&gt;.png</c>): the draw-time
/// system for real game art. The placeholder name in this stub matches nothing; the mod
/// only reports what the HD system loaded and uses (names come from the in-game dump).
/// </para>
/// </summary>
public sealed class TextureReplaceStubMod : IMod
{
    const int Stamp = 16;
    const int LogLimit = 12;

    ushort[]? _stamp;
    int _stampW, _stampH;
    int _logged;
    bool _announced;

    public void OnLoad()
    {
        RefreshStamp();
        Event.AddListener<VramTransferEvent>(OnVram);
        Event.AddListener<AssetsReloadedEvent>(OnAssetsReloaded);
        Console.WriteLine(
            "[texture-replace-stub] PNG stamp on Loads ≥16×16 (magenta checker corner)" +
            (_stamp != null ? "" : " — WARNING: demo_tile_a not registered"));
        ReportHd();
    }

    static void ReportHd() => Console.WriteLine(
        $"[texture-replace-stub] HD textures: {HdTextures.PackCount} name(s) from active packs, " +
        $"packs {(HdTextures.ReplaceEnabled ? "on" : "off")}, dump {(HdTextures.DumpEnabled ? "on" : "off")}");

    public void OnUnload()
    {
        Event.RemoveListener<VramTransferEvent>(OnVram);
        Event.RemoveListener<AssetsReloadedEvent>(OnAssetsReloaded);
    }

    void OnAssetsReloaded(AssetsReloadedEvent e)
    {
        RefreshStamp();
        _announced = false;
        Console.WriteLine(
            $"[texture-replace-stub] assets reloaded ({e.TextureCount} tex) — stamp refreshed" +
            (_stamp != null ? "" : " — WARNING: demo_tile_a missing"));
        ReportHd();
    }

    void RefreshStamp()
    {
        _stamp = null;
        if (TextureReplacements.TryGet("demo_tile_a", out var px, out int w, out int h))
        {
            _stamp = px;
            _stampW = w;
            _stampH = h;
        }
    }

    void OnVram(VramTransferEvent e)
    {
        if (e.Direction != VramTransfer.Load || e.Pixels == null) return;

        bool catalogHit = Catalog.Textures.Resolve(e, out var tex) && tex != null
            && tex.Id is "demo_tile_a" or "demo_tile_b";

        if (_stamp != null && e.W >= Stamp && e.H >= Stamp)
        {
            BlitStamp(e.Pixels, e.W, e.H);
            if (!_announced)
            {
                _announced = true;
                Console.WriteLine(
                    "[texture-replace-stub] OK — look for a magenta checker square on newly loaded textures");
            }
        }

        if (!catalogHit && _logged >= LogLimit) return;
        if (catalogHit || _logged < LogLimit)
        {
            if (_logged < LogLimit) _logged++;
            if (catalogHit)
                Console.WriteLine(
                    $"[texture-replace-stub] catalog id={tex!.Id} rect=({e.X},{e.Y}) {e.W}x{e.H}");
        }
    }

    void BlitStamp(ushort[] dest, int dw, int dh)
    {
        for (int row = 0; row < Stamp && row < dh; row++)
        {
            int sy = row * _stampH / Stamp;
            for (int col = 0; col < Stamp && col < dw; col++)
            {
                int sx = col * _stampW / Stamp;
                dest[row * dw + col] = _stamp![sy * _stampW + sx];
            }
        }
    }
}
