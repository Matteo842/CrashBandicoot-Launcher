using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Memory;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecompOne.Runtime.Sdk;

public static class LibGpu
{
    static readonly DrawEnvEvent _drawEnvEvent = new();
    static readonly DispEnvEvent _dispEnvEvent = new();

    /// <summary>
    /// DrawOTag hands whole packets to <see cref="Gpu.WritePacket"/> (same
    /// decoder, same words). Hidden dev switch: CRASH_OT_FAST=0 restores the
    /// per-word GP0 feed.
    /// </summary>
    public static bool FastOrderingTable { get; set; } =
        Environment.GetEnvironmentVariable("CRASH_OT_FAST") != "0";

    /// <summary>
    /// A frame links about 2,000 slots and a few thousand primitives. A list that loops back
    /// on itself was followed for a million nodes, drawing each one: seconds per frame.
    /// </summary>
    const int MaxOtagNodes = 0x10000;

    public static void DrawOTag(CpuContext c, IMemory m)
    {
        var gpu = Runtime.Gpu;
        if (gpu == null) return;

        uint addr = c.A0 & 0x1FFFFCu;
        // Crash passes its 0x800-word ordering table; each slot word links the
        // primitives filed under it before the next slot.
        uint otBase = addr;
        // Fast path: packets straight from guest RAM. Reads that the RAM map /
        // memory editor log keep the per-word IMemory path.
        var psm = FastOrderingTable && !RamLogger.TrackReads ? m as PSMemory : null;
        byte[]? ram = psm?.RamBuffer;
        uint ramEnd = (uint)(ram?.Length ?? 0);
        Host.FramePacing.InterpMarkGpu(10);
        try
        {
            Host.FramePacing.CloseNativeWideHudRange(m);
            Host.FramePacing.DrawNativeWideWorld();
            for (int guard = 0; ; guard++)
            {
                if (guard >= MaxOtagNodes)
                {
                    Console.Error.WriteLine($"[GPU] ordering table 0x{otBase:X6} never ends (stopped at 0x{addr:X6})");
                    break;
                }
                uint count;
                uint header;
                bool rawHeader = ram != null && addr + 4u <= ramEnd;
                bool fast = false;
                if (rawHeader)
                {
                    header = Unsafe.ReadUnaligned<uint>(ref ram![addr]);
                    count = header >> 24;
                    fast = addr + 4u + count * 4u <= ramEnd;
                }
                else
                {
                    header = m.ReadU32(addr);
                    count = header >> 24;
                }
                if (addr - otBase < 0x2000u)
                {
                    int slot = (int)((addr - otBase) >> 2);
                    // Wide Editor triangles of the farther slots, after their scenery.
                    Host.FramePacing.DrawNativeWideUserCore(slot);
                    GpuHle.CurrentOtSlot = slot;
                }
                if (Host.FramePacing.IsNativeWideWorldPrimitive(addr))
                {
                    // Neighbour scenery in the 4:3 core goes after the background
                    // fill and under the retail world (no-op once drawn).
                    Host.FramePacing.DrawNativeWideCore();
                    GpuHle.CurrentPrimitiveKind = GpuHle.PrimitiveKind.World;
                    GpuHle.CurrentHudRange = -1;
                    GpuHle.CurrentCoreDepth = false;
                }
                else
                {
                    int hud = Host.FramePacing.NativeWideHudRangeOf(addr);
                    GpuHle.CurrentHudRange = hud;
                    GpuHle.CurrentPrimitiveKind = hud >= 0 ? GpuHle.PrimitiveKind.Hud : GpuHle.PrimitiveKind.Default;
                    GpuHle.CurrentCoreDepth = hud < 0 && Host.FramePacing.IsNativeWideCoreDepthPrimitive(addr);
                }
                if (GpuHle.NativeWideWholeFrame
                    && (GpuHle.CurrentPrimitiveKind == GpuHle.PrimitiveKind.World
                        || GpuHle.CurrentPrimitiveKind == GpuHle.PrimitiveKind.Hud && Host.FreeCam.HideHud))
                {
                    // Free camera: the whole-frame pass drew the world already.
                }
                else if (fast)
                {
                    psm!.CountAccesses(1 + (int)count);
                    if (count != 0)
                        gpu.WritePacket(MemoryMarshal.Cast<byte, uint>(ram.AsSpan((int)addr + 4, (int)count * 4)), addr + 4u);
                }
                else
                {
                    if (rawHeader) psm!.CountAccesses(1);
                    for (uint i = 0; i < count; i++)
                    {
                        uint wordAddr = addr + 4u + i * 4u;
                        gpu.WriteGp0(m.ReadU32(wordAddr), wordAddr);
                    }
                }
                uint next = header & 0xFFFFFFu;
                if (next == 0xFFFFFFu || (next & 0x800000u) != 0) break;
                addr = next & 0x1FFFFCu;
            }
            Host.FramePacing.DrawNativeWideUserCore(int.MaxValue);
        }
        finally
        {
            GpuHle.FinishWideWorldWinding();
            GpuHle.CurrentPrimitiveKind = GpuHle.PrimitiveKind.Default;
            GpuHle.CurrentHudRange = -1;
            GpuHle.CurrentOtSlot = -1;
            GpuHle.CurrentCoreDepth = false;
            Host.FramePacing.FinishNativeWideDraw();
        }

        // Next RTP batch belongs to a new frame (or pass) — allow cache regen.
        GteScreenCache.EndFrame();
        Host.FramePacing.InterpMarkGpu(11);
        Host.FramePacing.PatchTicksPerFrame(m);
    }

    public static void DrawSync(CpuContext c, IMemory m) => c.V0 = 0;

    public static void PutDrawEnv(CpuContext c, IMemory m)
    {
        var gpu = Runtime.Gpu;
        if (gpu == null) { c.V0 = c.A0; return; }

        // Keep widescreen / filter flags in sync before this frame's draws / GTE work.
        GpuHle.RefreshWideFov();

        uint env = c.A0;
        short clipX = S16(m, env + 0x00), clipY = S16(m, env + 0x02);
        short clipW = S16(m, env + 0x04), clipH = S16(m, env + 0x06);
        short ofsX = S16(m, env + 0x08), ofsY = S16(m, env + 0x0A);
        short twX = S16(m, env + 0x0C), twY = S16(m, env + 0x0E);
        short twW = S16(m, env + 0x10), twH = S16(m, env + 0x12);
        ushort tpage = m.ReadU16(env + 0x14);
        byte dtd = m.ReadU8(env + 0x16);
        byte dfe = m.ReadU8(env + 0x17);
        byte isbg = m.ReadU8(env + 0x18);
        GpuHle.DrawEnvClearsBackground = isbg != 0;
        byte r0 = m.ReadU8(env + 0x19), g0 = m.ReadU8(env + 0x1A), b0 = m.ReadU8(env + 0x1B);

        gpu.WriteGp0(GetCs(clipX, clipY));
        Host.FramePacing.InterpNoteDraw(clipX, clipY);
        gpu.WriteGp0(GetCe((short)(clipX + clipW - 1), (short)(clipY + clipH - 1)));
        gpu.WriteGp0(GetOfs(ofsX, ofsY));
        gpu.WriteGp0(GetMode(dfe, dtd, tpage));
        gpu.WriteGp0(GetTw(twX, twY, twW, twH));
        gpu.WriteGp0(0xE6000000u);

        if (isbg != 0)
        {
            // Expand clear into widescreen side margins (coords may be negative; GP0 0x60
            // uses 11-bit signed screen coords + draw offset, not VRAM Fill 0x02).
            int margin = GpuHle.WideMargin(clipW);
            int w = Math.Clamp(clipW + margin * 2, 0, VramShadow.Width - 1);
            int h = Math.Clamp((int)clipH, 0, VramShadow.Height - 1);
            int x = clipX - margin - ofsX, y = clipY - ofsY;
            gpu.WriteGp0(0x60000000u | ((uint)b0 << 16) | ((uint)g0 << 8) | r0);
            gpu.WriteGp0(((uint)(ushort)y << 16) | (ushort)x);
            gpu.WriteGp0(((uint)(ushort)h << 16) | (ushort)w);
        }

        if (Event.HasAnyListeners<DrawEnvEvent>())
        {
            var e = _drawEnvEvent;
            e.Context = c; e.Memory = m;
            e.ClipX = clipX; e.ClipY = clipY; e.ClipW = clipW; e.ClipH = clipH;
            e.OfsX = ofsX; e.OfsY = ofsY; e.IsBackground = isbg != 0;
            Event.Dispatch(e);
        }

        Host.FramePacing.PatchTicksPerFrame(m);
        c.V0 = c.A0;
    }

    public static void PutDispEnv(CpuContext c, IMemory m)
    {
        var gpu = Runtime.Gpu;
        if (gpu == null) { c.V0 = c.A0; return; }

        uint env = c.A0;
        short dispX = S16(m, env + 0x00), dispY = S16(m, env + 0x02);
        short dispW = S16(m, env + 0x04), dispH = S16(m, env + 0x06);
        short scrX = S16(m, env + 0x08), scrY = S16(m, env + 0x0A);
        short scrW = S16(m, env + 0x0C), scrH = S16(m, env + 0x0E);
        byte isinter = m.ReadU8(env + 0x10);
        byte isrgb24 = m.ReadU8(env + 0x11);
        // PsyQ PutDispEnv takes the TV standard from GetVideoMode(), which the PAL
        // disc sets to MODE_PAL. The GP1(08) PAL bit is only written below, so
        // gpu.Pal alone never turned on: 256 lines were clamped to the NTSC range.
        bool pal = gpu.Pal || Host.GameRegion.IsPal;

        gpu.WriteGp1(0x05000000u | (((uint)dispY & 0x3FF) << 10) | ((uint)dispX & 0x3FF));
        Host.FramePacing.InterpNoteDisp(dispX, dispY);

        int hStart = scrX * 10 + 0x260;
        int vStart = scrY + (pal ? 0x13 : 0x10);
        int hEnd = hStart + (scrW != 0 ? scrW * 10 : 2560);
        int vEnd = vStart + (scrH != 0 ? scrH : 240);
        hStart = Math.Clamp(hStart, 500, 3290);
        hEnd = Math.Clamp(hEnd, hStart + 0x50, 3290);
        vStart = Math.Clamp(vStart, 0x10, pal ? 310 : 256);
        vEnd = Math.Clamp(vEnd, vStart + 2, pal ? 312 : 258);
        gpu.WriteGp1(0x06000000u | (((uint)hEnd & 0xFFF) << 12) | ((uint)hStart & 0xFFF));
        gpu.WriteGp1(0x07000000u | (((uint)vEnd & 0x3FF) << 10) | ((uint)vStart & 0x3FF));

        uint mode = 0x08000000u;
        if (pal) mode |= 0x8;
        if (isrgb24 != 0) mode |= 0x10;
        if (isinter != 0) mode |= 0x20;
        if (dispW <= 280) { }
        else if (dispW <= 352) mode |= 1;
        else if (dispW <= 400) mode |= 0x40;
        else if (dispW <= 560) mode |= 2;
        else mode |= 3;
        if (dispH > (pal ? 288 : 256)) mode |= 0x24;
        gpu.WriteGp1(mode);

        GpuHle.NotifyDisplay(dispX, dispY, dispW, dispH);

        if (Event.HasAnyListeners<DispEnvEvent>())
        {
            var e = _dispEnvEvent;
            e.Context = c; e.Memory = m;
            e.X = dispX; e.Y = dispY; e.W = dispW; e.H = dispH;
            Event.Dispatch(e);
        }

        c.V0 = c.A0;
    }

    static short S16(IMemory m, uint addr) => (short)m.ReadU16(addr);

    static uint GetCs(short x, short y)
    {
        x = short.Clamp(x, 0, VramShadow.Width - 1);
        y = short.Clamp(y, 0, VramShadow.Height - 1);
        return 0xE3000000u | (((uint)y & 0x3FF) << 10) | ((uint)x & 0x3FF);
    }

    static uint GetCe(short x, short y)
    {
        x = short.Clamp(x, 0, VramShadow.Width - 1);
        y = short.Clamp(y, 0, VramShadow.Height - 1);
        return 0xE4000000u | (((uint)y & 0x3FF) << 10) | ((uint)x & 0x3FF);
    }

    static uint GetOfs(short x, short y)
        => 0xE5000000u | (((uint)y & 0x7FF) << 11) | ((uint)x & 0x7FF);

    static uint GetMode(int dfe, int dtd, ushort tpage)
        => (dtd != 0 ? 0xE1000200u : 0xE1000000u) | (dfe != 0 ? 0x400u : 0u) | ((uint)tpage & 0x9FF);

    static uint GetTw(short x, short y, short w, short h)
    {
        uint c0 = ((uint)x & 0xFF) >> 3;
        uint c1 = ((uint)y & 0xFF) >> 3;
        uint c2 = ((uint)(-w) & 0xFF) >> 3;
        uint c3 = ((uint)(-h) & 0xFF) >> 3;
        return 0xE2000000u | (c1 << 15) | (c0 << 10) | (c3 << 5) | c2;
    }
}
