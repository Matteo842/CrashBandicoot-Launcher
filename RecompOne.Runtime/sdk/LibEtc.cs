using System.Diagnostics;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Sdk;

public static class LibEtc
{
    static int _vcount;
    static readonly VSyncEvent _vsyncEvent = new();
    /// <summary>One vblank in Stopwatch ticks: 60 Hz NTSC-U, 50 Hz on the PAL disc.</summary>
    static long VblankTicks => GameRegion.IsPal ? Stopwatch.Frequency / 50 : Stopwatch.Frequency / 60;
    static long _lastVblankTs;
    static int _catchUpGuard;

    static uint VBlankCountAddr => GameRegion.VBlankCountAddr;
    static uint TicksElapsedAddr => GameRegion.TicksElapsedAddr;
    /// <summary>
    /// ticks_elapsed per vblank. The game's root-counter callback adds 1 per IRQ:
    /// ~1020 Hz on NTSC-U (17 per 60 Hz vblank; GpuUpdate steps 0x22 per frame,
    /// limiter at 0x19). The PAL exe steps 0x28 per frame with its limiter at
    /// 0x1E (EU 0x80017664 / 0x800175F0), so 20 per 50 Hz vblank (1000 Hz).
    /// </summary>
    static uint TicksPerVBlank => GameRegion.IsPal ? 20u : 17u;
    /// <summary>
    /// GpuUpdate's 30 FPS limiter: <c>if (ticks_elapsed - c2_p-&gt;draw_stamp &lt; 25) VSync(0)</c>.
    /// Return address of that second VSync(0) (the first returns to 0x800170FC).
    /// </summary>
    static uint GpuLimiterVSyncRa => GameRegion.GpuLimiterVSyncRa;
    /// <summary>PsyQ VSync (0x8003E4F0) does SP -= 0x20 and saves its RA at SP+0x18.</summary>
    const uint PsyqVSyncRaSlot = 0x18u;

    /// <summary>
    /// HLE for the PsyQ vblank wait at 0x8003E638 (not the public VSync entry).
    /// Unlocked gameplay skips the immediate pad wait so the loop can run at 60/120/240.
    /// ticks_elapsed advances by real dt (1020 ticks/s) per present.
    /// </summary>
    public static void VSync(CpuContext c, IMemory m)
    {
        // Unlocked: the limiter wait was a second present + throttle per loop,
        // so every preset simulated half its rate ("60 FPS" = 30 Hz loop with
        // dt≈34 flapping on the RefTicks-0.01 gates; 240 = 120 Hz).
        // Interpolated FPS, draw-only pass: the wait is over at once. No present, no
        // IRQ, no pad: the pass presents its own buffer after DrawOTag, and this
        // guest state (the counter too) is thrown away.
        if (FramePacing.InterpRenderPass)
        {
            FramePacing.InterpNoteRenderVSync();
            if (m.ReadU32(VBlankCountAddr) < c.A0)
                m.WriteU32(VBlankCountAddr, c.A0);
            c.V0 = 0;
            return;
        }
        if (FramePacing.IsActive(m) && IsGpuLimiterWait(c, m))
        {
            c.V0 = 0;
            return;
        }
        FramePacing.NoteSoftwareVblank();
        if (FramePacing.IsActive(m))
        {
            UnlockedVSync(c, m);
            return;
        }

        uint target = c.A0;
        uint count = m.ReadU32(VBlankCountAddr);
        while (count < target)
            count = AdvanceVBlank(c, m);
        c.V0 = 0;
    }

    static bool IsGpuLimiterWait(CpuContext c, IMemory m)
    {
        if ((c.SP & 0xFF000000u) != 0x80000000u) return false;
        try { return m.ReadU32(c.SP + PsyqVSyncRaSlot) == GpuLimiterVSyncRa; }
        catch { return false; }
    }

    static void UnlockedVSync(CpuContext c, IMemory m)
    {
        FramePacing.NoteGpuVSync();
        if (FramePacing.IsPadCall())
        {
            FramePacing.FinishGpuUpdate(m);
            c.V0 = 0;
            return;
        }

        uint target = c.A0;
        uint count = m.ReadU32(VBlankCountAddr);
        if (count >= target)
        {
            c.V0 = 0;
            return;
        }

        while (count < target)
            count = AdvanceUnlocked(c, m);

        c.V0 = 0;
    }

    static uint AdvanceUnlocked(CpuContext? c, IMemory m)
    {
        _catchUpGuard++;
        try
        {
            uint ticks = FramePacing.AdvanceWallClock(m);
            m.WriteU32(TicksElapsedAddr, ticks);
            Runtime.PresentFrame();
            _catchUpsSincePresent = 0;
            FramePacing.NoteGpuPresent();
            return TickCounters(c, m, addTicks: false);
        }
        finally
        {
            _catchUpGuard--;
        }
    }

    /// <summary>Catch-up vblanks since the last presented one (original vblank only).</summary>
    static int _catchUpsSincePresent;

    public static void MaybeCatchUpVBlank()
    {
        if (_catchUpGuard != 0 || Runtime.Mem == null) return;
        if (!CpuLooksSafeForIrq()) return;
        long now = Stopwatch.GetTimestamp();
        if (_lastVblankTs == 0)
        {
            _lastVblankTs = now;
            return;
        }
        if (now - _lastVblankTs < VblankTicks) return;
        // Interpolated FPS: a draw-only pass is stuck in a guest wait that only a
        // vblank ends. Let it through; the pass is thrown away and the mode backs off.
        FramePacing.InterpNoteStall();

        _catchUpGuard++;
        try
        {
            var m = Runtime.Mem;
            if (m == null) return;
            // Unlocked: keep SPU/sequencer alive during long CPU work, but never
            // advance ticks_elapsed — that is owned by the present step.
            if (FramePacing.IsActive(m))
            {
                _lastVblankTs = now;
                DispatchVblankIrq();
                FramePacing.NoteVblankIrq();
                return;
            }
            // Original vblank (#248): a 30 FPS frame has two vblanks of budget, but its
            // whole CPU work runs in the gap after the second present. Ticking at one
            // vblank there advanced the counter with no present, the game's next wait
            // ended a present early and one image stayed up 1 vblank instead of 2
            // (judder on slow phones). The first tick after a present therefore waits
            // for two vblanks and then catches both up, so time, music and a guest
            // stuck in a wait still get every vblank.
            int due = 1;
            if (_catchUpsSincePresent == 0 && !FramePacing.InterpEngaged)
            {
                if (now - _lastVblankTs < 2 * VblankTicks) return;
                due = 2;
            }
            for (int i = 0; i < due; i++)
            {
                TickSequencer(Runtime.Cpu, m);
                _catchUpsSincePresent++;
            }
        }
        finally
        {
            _catchUpGuard--;
        }
    }

    /// <summary>
    /// Interpolated FPS: the wall time between two logic steps is not a slow
    /// frame. Restart the catch-up clock at the start of every loop iteration,
    /// <paramref name="vblanks"/> ahead for a draw-only pass, so only a guest
    /// that really waits (level change, cutscene skip) gets the extra vblanks.
    /// </summary>
    internal static void HoldCatchUp(int vblanks) =>
        _lastVblankTs = Stopwatch.GetTimestamp() + vblanks * VblankTicks;

    public static uint AdvanceVBlank(CpuContext? c, IMemory m)
    {
        _catchUpGuard++;
        try
        {
            Runtime.PresentFrame();
            _catchUpsSincePresent = 0;
            return TickCounters(c, m, addTicks: true);
        }
        finally
        {
            _catchUpGuard--;
        }
    }

    static uint TickSequencer(CpuContext? c, IMemory m)
    {
        _lastVblankTs = Stopwatch.GetTimestamp();
        DispatchVblankIrq();
        FramePacing.NoteVblankIrq();
        return TickCounters(c, m, addTicks: true);
    }

    /// <summary>Vblank-clocked audio renders and dispatches whatever IRQs are due.</summary>
    static void DispatchVblankIrq()
    {
        if (SpuStream.Enabled) SpuStream.PumpVblanks();
        else Runtime.DispatchIrq(0);
    }

    static uint TickCounters(CpuContext? c, IMemory m, bool addTicks)
    {
        _lastVblankTs = Stopwatch.GetTimestamp();
        uint count = m.ReadU32(VBlankCountAddr) + 1;
        m.WriteU32(VBlankCountAddr, count);
        if (addTicks)
            m.WriteU32(TicksElapsedAddr, m.ReadU32(TicksElapsedAddr) + TicksPerVBlank);
        _vcount = (int)count;

        if (c != null && Event.HasAnyListeners<VSyncEvent>())
        {
            var e = _vsyncEvent;
            e.Context = c;
            e.Memory = m;
            e.Frame = _vcount;
            Event.Dispatch(e);
        }
        return count;
    }

    static bool CpuLooksSafeForIrq()
    {
        var c = Runtime.Cpu;
        if (c == null) return false;
        return (c.GP & 0xFF000000u) == 0x80000000u
            && (c.SP & 0xFF000000u) == 0x80000000u;
    }
}
