using RecompOne.Runtime.Context;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Host;

/// <summary>
/// Compile-time hooks of the PAL build (CrashBandicoot.pal.json). PAL has no
/// FramePacing hooks: each one here does only its host feature, nothing timing related.
/// </summary>
public static class PalHooks
{
    /// <summary>EU NsInit (0x80015FFC, NTSC-U 0x80015B58): Dev Menu warp bookkeeping.</summary>
    public static bool PreNsInit(CpuContext c, IMemory m)
    {
        Cheats.CheatManager.OnLevelLoad(c, m);
        return true;
    }
}
