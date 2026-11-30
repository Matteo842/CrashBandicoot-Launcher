namespace RecompOne.Runtime.Host;

/// <summary>
/// Which Crash Bandicoot disc is running. NTSC-U (SCUS-94900) is the reference:
/// every host feature and FramePacing hook is built on its addresses. PAL
/// (SCES-00344) runs the original game only (no delta time, no host features
/// that need guest addresses); the few addresses the low-level runtime needs are
/// mapped here (artifacts/pal/scripts/match.py: signature + call-site matching).
/// </summary>
public static class GameRegion
{
    public static bool IsPal { get; private set; }

    /// <summary>PsyQ vblank counter read by the VSync wait.</summary>
    public static uint VBlankCountAddr { get; private set; } = 0x800549F0u;
    /// <summary>Crash <c>ticks_elapsed</c> (17 per vblank).</summary>
    public static uint TicksElapsedAddr { get; private set; } = 0x80034520u;
    /// <summary>RA of GpuUpdate's 30 FPS limiter VSync(0).</summary>
    public static uint GpuLimiterVSyncRa { get; private set; } = 0x8001712Cu;
    /// <summary>.sbss global pointer.</summary>
    public static uint Gp { get; private set; } = 0x800563FCu;

    /// <summary>Call before the game starts. <paramref name="gameId"/> e.g. "SCES-00344".</summary>
    public static void Set(string? gameId)
    {
        IsPal = string.Equals(gameId, "SCES-00344", StringComparison.OrdinalIgnoreCase);
        if (!IsPal) return;
        VBlankCountAddr = 0x80054A6Cu;
        TicksElapsedAddr = 0x800347F0u;
        GpuLimiterVSyncRa = 0x80017604u;
        Gp = 0x800560BCu;
    }
}
