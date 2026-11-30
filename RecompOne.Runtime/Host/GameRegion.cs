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

    /// <summary>Current level id (<c>Catalog.LevelIdAddr</c>; gp+0x314 NTSC-U, gp+0x334 PAL).</summary>
    public static uint LevelIdAddr { get; private set; } = 0x80056710u;
    /// <summary>CoreLoop <c>paused</c> (gp+4).</summary>
    public static uint PausedAddr { get; private set; } = 0x80056400u;
    /// <summary><c>ns.ldat</c>; the level id CoreLoop's can_pause tests is at +4.</summary>
    public static uint NsLdatAddr { get; private set; } = 0x8005C53Cu;
    /// <summary>GOOL TITLEPAUSESTATE.</summary>
    public static uint TitlePauseStateAddr { get; private set; } = 0x800619B4u;
    /// <summary>Attract demo <c>pbak_state</c>.</summary>
    public static uint PbakStateAddr { get; private set; } = 0x80061A30u;

    // Dev Menu (warp, cheats, guest watches). PAL values: same instruction in the
    // matched EU function (artifacts/pal/devmenu/refs.py, every code reference).
    /// <summary>c1 ns.c <c>next_lid</c> (main loop loads it when != -1).</summary>
    public static uint NextLevelIdAddr { get; private set; } = 0x80056714u;
    /// <summary>c1 level.c <c>bonus_return</c>.</summary>
    public static uint BonusReturnAddr { get; private set; } = 0x80056490u;
    /// <summary>Crash's object pointer.</summary>
    public static uint CrashPtrAddr { get; private set; } = 0x800566B4u;
    /// <summary>c1 level.c <c>savestate.lid</c> (level_state + 0x30).</summary>
    public static uint SaveStateLidAddr { get; private set; } = 0x800579A4u;
    /// <summary>c1 level.c <c>cur_zone</c>.</summary>
    public static uint CurZoneAddr { get; private set; } = 0x80057914u;
    /// <summary>c1 <c>frames_elapsed</c>.</summary>
    public static uint FramesElapsedAddr { get; private set; } = 0x80060E04u;
    /// <summary>PsyQ pad buffer 0 (dev watch only).</summary>
    public static uint Pads0Addr { get; private set; } = 0x8005E71Cu;
    /// <summary>
    /// GOOL globals array: PAL = NTSC-U address minus this (TITLEPAUSESTATE, pbak_state,
    /// box_count, game_state, title_state, item pools, checkpoint id, … all −0x320).
    /// </summary>
    public static uint GoolGlobalsShift { get; private set; }

    /// <summary>A GOOL global given by its NTSC-U address.</summary>
    public static uint GoolGlobal(uint usaAddr) => usaAddr - GoolGlobalsShift;

    /// <summary>Call before the game starts. <paramref name="gameId"/> e.g. "SCES-00344".</summary>
    public static void Set(string? gameId)
    {
        IsPal = string.Equals(gameId, "SCES-00344", StringComparison.OrdinalIgnoreCase);
        if (!IsPal) return;
        VBlankCountAddr = 0x80054A6Cu;
        TicksElapsedAddr = 0x800347F0u;
        GpuLimiterVSyncRa = 0x80017604u;
        Gp = 0x800560BCu;
        // CoreLoop can_pause, same instructions in both exes (USA 0x80012030, EU 0x80012050):
        // pbak_state, ns.ldat->lid, TITLEPAUSESTATE, paused. Level id: the lid == 0x19
        // test at USA 0x80029A5C / EU 0x80029B98 and the NsInit store.
        LevelIdAddr = 0x800563F0u;
        PausedAddr = 0x800560C0u;
        NsLdatAddr = 0x8005C21Cu;
        TitlePauseStateAddr = 0x80061694u;
        PbakStateAddr = 0x80061710u;
        NextLevelIdAddr = 0x800563F4u;
        BonusReturnAddr = 0x80056168u;
        CrashPtrAddr = 0x80056390u;
        SaveStateLidAddr = 0x80057684u;
        CurZoneAddr = 0x800575F4u;
        FramesElapsedAddr = 0x80060AE4u;
        Pads0Addr = 0x8005E3FCu;
        GoolGlobalsShift = 0x320u;
    }
}
