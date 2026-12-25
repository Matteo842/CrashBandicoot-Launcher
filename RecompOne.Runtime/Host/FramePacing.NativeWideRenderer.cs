using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Host;

public static partial class FramePacing
{
    const uint NativeWideProjectionAddr = 0x800578D0u;
    const uint NativeWideMatrixAddr = 0x800577E4u;
    const uint NativeWideUvMapAddr = 0x80051774u;
    readonly record struct NativeWidePrimRange(uint Start, uint End);
    static readonly List<NativeWidePrimRange> _nativeWideWorldRanges = [];
    static uint _nativeWideRangeStart;
    static bool _nativeWideRangeOpen;
    static int _nativeWideLogCount;
    static readonly List<NativeWideTriangle> _nativeWidePending = [];
    static readonly List<NativeWideTriangle> _nativeWideOpaque = new(1024);
    static readonly List<NativeWideTriangle> _nativeWideTransparent = new(128);
    static readonly List<NativeWideTriangle> _nativeWideExtensions = new(256);
    static readonly List<NativeWideTriangle> _nativeWideUnderBackdrop = new(256);
    // N. Sanity Beach's sky haze, drawn before the fills under its sky.
    static readonly List<NativeWideTriangle> _nativeWideHaze = new(64);
    // Neighbour-zone scenery inside the 4:3 core (#105), submitted just before
    // the first retail world primitive so the original image paints over it.
    static readonly List<NativeWideTriangle> _nativeWideCorePending = new(512);
    static readonly List<NativeWideTriangle> _nativeWideCoreOpaque = new(512);
    static readonly List<NativeWideTriangle> _nativeWideCoreTransparent = new(64);
    // Semi-transparent island map polygons the core fill leaves out (#221).
    static readonly List<NativeWideTriangle> _nativeWideCoreDropped = new(64);
    // Wide Editor triangles marked "also in the 4:3 core", by ordering-table slot:
    // LibGpu.DrawOTag draws each after the retail primitives of its slot.
    readonly record struct NativeWideUserCoreTriangle(int Slot, NativeWideTriangle Triangle);
    static readonly List<NativeWideUserCoreTriangle> _nativeWideUserCore = new(64);
    static readonly List<NativeWideTriangle> _nativeWideUserCoreScratch = new(8);
    // Depth only: the zone's own scenery under those triangles (CoreDepthOnly).
    static readonly List<NativeWideTriangle> _nativeWideUserCoreDepth = new(512);
    static int _nativeWideUserCoreNext;
    static readonly short[] _nativeWideMatrix = new short[9];
    // Eight meshes of the current zone plus resident meshes of its neighbours.
    const int NativeWideMaxWorlds = 16;
    const uint NativeWideCamTransAddr = 0x80057864u;
    const uint NativeWideWorldMatrixAddr = 0x80057804u;
    const uint NativeWideZdatType = 7;
    const uint NativeWideWgeoType = 3;
    const uint NativeWideShaderMask = 0x710u;
    static readonly NativeWideWorld[] _nativeWideWorldPool =
        [.. Enumerable.Range(0, NativeWideMaxWorlds).Select(_ => new NativeWideWorld())];
    static readonly NativeWideClipVertex[][] _nativeWideCameraVertices = new NativeWideClipVertex[NativeWideMaxWorlds][];
    // Shaded this frame when the entry equals _nativeWideShadeStamp: no per-frame clear.
    static readonly int[][] _nativeWideVertexShaded = new int[NativeWideMaxWorlds][];
    static int _nativeWideShadeStamp;
    // Diagnostics (WideProbe WIDEVERIFY): false takes the original slow paths, which must
    // submit exactly the same triangles.
    static bool _nativeWideFastPaths = true;
    // Each camera vertex's screen position, projected once per frame instead of once
    // per polygon that uses it (three to six divisions per polygon before).
    static readonly float[][] _nativeWideScreenX = new float[NativeWideMaxWorlds][];
    static readonly float[][] _nativeWideScreenY = new float[NativeWideMaxWorlds][];
    static byte[]? _nativeWideRam;
    static int _nativeWideRamMask;
    public static double LastNativeWideCpuMs { get; private set; }
    public static double LastNativeWideCpuPeakMs { get; private set; }
    static int _nativeWideDrawX, _nativeWideDrawY;
    enum NativeWideShader { Normal, Fog, Ripple, Tint, FogTint, Lamp }
    static NativeWideShader _nativeWideShader;
    static readonly int[] _nativeWideRipple = new int[16];
    static readonly int[] _nativeWideFarColor = new int[3];
    static readonly int[] _nativeWideLighting = new int[8];
    static int _nativeWideFogFar, _nativeWideFogShift;
    static uint? _nativeWideFogBackground;
    // The game's background fill of the top screen rows (colour, rows) and,
    // optionally, of the rows below, when the side bands must show it too.
    static (uint Color, int Rows, uint? Lower)? _nativeWideSkyFill;
    static int _nativeWideOtFar;
    // Projection of this frame's side pass, for object additions made after it.
    readonly record struct NativeWideView(int Projection, int ScreenX, int ScreenY, int DrawX, int DrawY,
        float CenterX, float CenterY, float CoreHalf, float WideHalf, float HalfHeight);
    static NativeWideView? _nativeWideView;
    sealed class NativeWideWorld
    {
        public int PolyCount;
        public int VertexCount;
        public int TexinfoCount;
        public int TpageCount;
        public uint Header;
        public uint Polygons;
        public uint Vertices;
        public uint Texinfos;
        public uint Tpages;
        public int X;
        public int Y;
        public int Z;
        public int FogFar;
        public int FogShift;
        // Neighbour meshes are not in the zone's world list, so their texture
        // page words are resolved here instead of read from the zone.
        public bool Neighbor;
        // Only these polygons are drawn (Sunset Vista's neighbours: the far forest strip).
        public int[]? Only;
        public readonly uint[] NeighborTpages = new uint[8];
        public NativeWideClipVertex[]? CameraVertices;
        public int[]? VertexShaded;
        // NativeWideProjectAxis of CameraVertices[0..ScreenCount) for this projection and origin.
        public float[]? ScreenX;
        public float[]? ScreenY;
        public int ScreenCount;
        public int ScreenProjection;
        public int ScreenOriginX;
        public int ScreenOriginY;
    }

    readonly record struct NativeWideTriangle(
        HleVertex A,
        HleVertex B,
        HleVertex C,
        PrimFlags Flags,
        float Depth);

    readonly record struct NativeWideClipVertex(
        float X,
        float Y,
        float Z,
        float R,
        float G,
        float B,
        float U,
        float V);

    static void BeginNativeWideWorldPass(IMemory m)
    {
        InterpMarkGpu(6);
        _nativeWideRangeOpen = false;
        _nativeWidePending.Clear();
        _nativeWideCorePending.Clear();
        ClearNativeWideUserCore();
        _nativeWideFogBackground = null;
        _nativeWideSkyFill = null;
        _nativeWideView = null;
        ClearNativeWideCoreDepth();
        GpuHle.NativeWideRendererActive = false;
        if (!GpuHle.WideFovActive)
        {
            ResetNativeWideRenderer();
            return;
        }
        // SPIN_DEATH hides worlds (Crash on black). Do not fill the 16:9
        // gutters with leftover scenery around the orbit.
        if ((m.ReadU32(DisplayFlagsAddr) & FlagSpinDeath) != 0)
            return;
        // After the loading screen (draw_skip_counter = 2) GpuUpdate neither
        // swaps nor draws this frame's ordering table; the DrawOTag that still
        // runs walks the other buffer's empty one. Side scenery drawn there sat
        // beside the LOADING picture, shown one frame before the level (#82).
        if (m.ReadU32(DrawSkipAddr) != 0)
            return;
        uint zoneEntry = m.ReadU32(CamZoneAddr);
        uint zone = NativeWideGuestPointer(zoneEntry) ? EntryItem(m, zoneEntry, 0) : 0;
        uint level = m.ReadU32(Catalog.LevelIdAddr);
        uint shaderFlags = NativeWideGuestPointer(zone) ? m.ReadU32(zone + 0x2FCu) : 0;
        bool supported = GpuHle.WideFovActive
            && (NativeWideLevelSupported(level) || IslandMapShowing(m) || TitleMenuWorldShowing(m))
            && NativeWideGuestPointer(zone);
        GpuHle.NativeWideRendererActive = supported;
        _nativeWideShader = (shaderFlags & 0x400u) != 0 ? NativeWideShader.Lamp
            : (shaderFlags & 0x210u) == 0x210u ? NativeWideShader.FogTint
            : (shaderFlags & 0x10u) != 0 ? NativeWideShader.Fog
            : (shaderFlags & 0x100u) != 0 ? NativeWideShader.Ripple
            : (shaderFlags & 0x200u) != 0 ? NativeWideShader.Tint : NativeWideShader.Normal;

        if (!supported) return;
        CaptureNativeWideWorldStart(m);
    }

    static void EndNativeWideWorldPass(IMemory m)
    {
        InterpMarkGpu(7);
        if (!_nativeWideRangeOpen) return;
        CaptureNativeWideWorldEnd(m);
        // Read the shader inputs after the original pass has prepared them.
        // In particular, water must use this frame's wave, not the previous one.
        try
        {
            if (!RenderNativeWideWorldSides(m))
            {
                _nativeWidePending.Clear();
                _nativeWideCorePending.Clear();
                ClearNativeWideUserCore();
                GpuHle.NativeWideRendererActive = false;
            }
        }
        catch (Exception ex)
        {
            _nativeWidePending.Clear();
            _nativeWideCorePending.Clear();
            ClearNativeWideUserCore();
            GpuHle.NativeWideRendererActive = false;
            if (_nativeWideLogCount < 8)
            {
                _nativeWideLogCount++;
                PaceLog($"native-wide renderer {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    // World transforms run before GpuUpdate switches the double-buffered draw
    // environment. Submit only after PutDrawEnv, alongside the matching OT.
    public static void DrawNativeWideWorld()
    {
        var gpu = Runtime.Gpu;
        var backend = GpuHle.Backend;
        bool whole = GpuHle.NativeWideRendererActive && FreeCam.Drawing;
        if (GpuHle.NativeWideWholeFrame != whole)
        {
            // Batches still waiting belong to a frame drawn the other way.
            if (backend is { Ready: true }) backend.Flush();
            GpuHle.NativeWideWholeFrame = whole;
        }
        if (!GpuHle.WideFovActive || gpu == null || backend is not { Ready: true }) return;
        backend.SetDrawEnv(gpu.CurrentHleDrawEnv);
        uint? clearColor = GpuHle.DrawEnvClearsBackground ? null : 0u;
        if (GpuHle.NativeWideRendererActive && _nativeWideFogBackground is uint fogColor) clearColor = fogColor;
        backend.BeginWideDepth(clearColor);
        if (GpuHle.NativeWideRendererActive && _nativeWideFogBackground == null && _nativeWideSkyFill is { } sky)
        {
            var env = gpu.CurrentHleDrawEnv;
            backend.FillWideBands(env.ClipY0, sky.Rows, sky.Color);
            if (sky.Lower is uint lower)
                backend.FillWideBands(env.ClipY0 + sky.Rows, env.ClipY1 + 1 - env.ClipY0 - sky.Rows, lower);
        }
        InterpNoteWide(_nativeWidePending.Count, GpuHle.NativeWideRendererActive);
        float dx = gpu.DrawOffsetX - _nativeWideDrawX;
        float dy = gpu.DrawOffsetY - _nativeWideDrawY;
        foreach (ref readonly var triangle in CollectionsMarshal.AsSpan(_nativeWidePending))
        {
            var a = triangle.A; var b = triangle.B; var c = triangle.C;
            a.X += dx; a.Y += dy;
            b.X += dx; b.Y += dy;
            c.X += dx; c.Y += dy;
            backend.DrawTri(a, b, c, triangle.Flags);
        }
        _nativeWidePending.Clear();
    }

    /// <summary>
    /// The 4:3 core draws only the camera zone's world list, so a doorway of
    /// the next zone at the end of a corridor stays black until the camera
    /// crosses into that zone (#105, retail behaviour). Fill the core with
    /// the resident neighbour meshes just before the first retail world
    /// primitive: after the background fill, under everything the game draws.
    /// </summary>
    public static void DrawNativeWideCore()
    {
        if (_nativeWideCorePending.Count == 0) return;
        var gpu = Runtime.Gpu;
        var backend = GpuHle.Backend;
        if (GpuHle.WideFovActive && gpu != null && backend is { Ready: true })
        {
            backend.SetDrawEnv(gpu.CurrentHleDrawEnv);
            float dx = gpu.DrawOffsetX - _nativeWideDrawX;
            float dy = gpu.DrawOffsetY - _nativeWideDrawY;
            foreach (ref readonly var triangle in CollectionsMarshal.AsSpan(_nativeWideCorePending))
            {
                var a = triangle.A; var b = triangle.B; var c = triangle.C;
                a.X += dx; a.Y += dy;
                b.X += dx; b.Y += dy;
                c.X += dx; c.Y += dy;
                backend.DrawTri(a, b, c, triangle.Flags);
            }
        }
        _nativeWideCorePending.Clear();
    }

    // Semi-transparent with an additive blend (B+F or B+F/4): light, never a solid surface.
    static bool NativeWideAdditiveGlow(in PrimFlags flags) =>
        flags.SemiTrans && flags.BlendMode is 1 or 3;

    static void ClearNativeWideUserCore()
    {
        _nativeWideUserCore.Clear();
        _nativeWideUserCoreDepth.Clear();
        _nativeWideUserCoreNext = 0;
    }

    /// <summary>
    /// Wide Editor triangles the user marked for the 4:3 core (16:9 only). The core has
    /// no depth: the game paints its ordering table from the farthest slot to the
    /// nearest. Each triangle was filed under the slot the game gives a world polygon
    /// at its distance, so it is painted as if it were one: after the farther
    /// scenery, before nearer scenery, Crash and objects. Called on every slot word of
    /// the walk with that slot, and with int.MaxValue at its end.
    /// </summary>
    public static void DrawNativeWideUserCore(int slot)
    {
        if (_nativeWideUserCoreNext >= _nativeWideUserCore.Count
            || _nativeWideUserCore[_nativeWideUserCoreNext].Slot >= slot) return;
        // Neighbour fills (and the user's own core fills) stay under them.
        DrawNativeWideCore();
        var gpu = Runtime.Gpu;
        var backend = GpuHle.Backend;
        bool draw = GpuHle.WideFovActive && gpu != null && backend is { Ready: true };
        float dx = 0, dy = 0;
        if (draw)
        {
            backend!.SetDrawEnv(gpu!.CurrentHleDrawEnv);
            dx = gpu.DrawOffsetX - _nativeWideDrawX;
            dy = gpu.DrawOffsetY - _nativeWideDrawY;
            // First call of the frame: the scenery's depth, so a triangle the ordering
            // table paints over nearer scenery is still hidden behind it.
            foreach (ref readonly var triangle in CollectionsMarshal.AsSpan(_nativeWideUserCoreDepth))
            {
                var a = triangle.A; var b = triangle.B; var c = triangle.C;
                a.X += dx; a.Y += dy;
                b.X += dx; b.Y += dy;
                c.X += dx; c.Y += dy;
                backend!.DrawTri(a, b, c, triangle.Flags);
            }
        }
        _nativeWideUserCoreDepth.Clear();
        var list = CollectionsMarshal.AsSpan(_nativeWideUserCore);
        while (_nativeWideUserCoreNext < list.Length && list[_nativeWideUserCoreNext].Slot < slot)
        {
            var triangle = list[_nativeWideUserCoreNext++].Triangle;
            if (!draw) continue;
            var a = triangle.A; var b = triangle.B; var c = triangle.C;
            a.X += dx; a.Y += dy;
            b.X += dx; b.Y += dy;
            c.X += dx; c.Y += dy;
            backend!.DrawTri(a, b, c, triangle.Flags);
        }
    }

    static void CaptureNativeWideWorldStart(IMemory m)
    {
        _nativeWideRangeOpen = false;
        if (!GpuHle.NativeWideRendererActive) return;
        if (!TryReadNativeWidePrimsTail(m, out uint tail)) return;
        _nativeWideRangeStart = tail & 0x1FFFFCu;
        _nativeWideRangeOpen = true;
    }

    static void CaptureNativeWideWorldEnd(IMemory m)
    {
        if (!_nativeWideRangeOpen) return;
        _nativeWideRangeOpen = false;
        if (!TryReadNativeWidePrimsTail(m, out uint tail)) return;
        uint end = tail & 0x1FFFFCu;
        if (end > _nativeWideRangeStart)
            _nativeWideWorldRanges.Add(new NativeWidePrimRange(_nativeWideRangeStart, end));
    }

    static bool TryReadNativeWidePrimsTail(IMemory m, out uint tail)
    {
        tail = 0;
        uint context = m.ReadU32(GfxCurAddr);
        if (!NativeWideGuestPointer(context)) return false;
        tail = m.ReadU32(context + 0x78u);
        return NativeWideGuestPointer(tail);
    }

    /// <summary>
    /// Camera depth of the world triangles filed under ordering-table slot
    /// <paramref name="slot"/>. RGteTransformWorlds files a triangle under
    /// 0x800 - proj/2 - (sz0 + sz1 + sz2) / 32. Returns 0 when unknown.
    /// </summary>
    public static float NativeWideOtDepth(int slot) =>
        slot < 0 || _nativeWideOtFar <= 0 ? 0f : Math.Max(1f, (_nativeWideOtFar - slot) * 32f / 3f);

    public static bool IsNativeWideWorldPrimitive(uint physicalAddress)
    {
        foreach (ref readonly var range in CollectionsMarshal.AsSpan(_nativeWideWorldRanges))
            if (physicalAddress >= range.Start && physicalAddress < range.End)
                return true;
        return false;
    }

    public static void FinishNativeWideDraw()
    {
        _nativeWideWorldRanges.Clear();
        _nativeWideRangeOpen = false;
        _nativeWidePending.Clear();
        _nativeWideCorePending.Clear();
        ClearNativeWideUserCore();
        _nativeWideView = null;
        ClearNativeWideHudRanges();
        ClearNativeWideCoreDepth();
        GpuHle.NativeWideRendererActive = false;
    }

    static void ResetNativeWideRenderer()
    {
        RestoreNativeWideObjectFrustum(Runtime.Mem);
        FinishNativeWideDraw();
        ResetNativeWideHud();
        _nativeWideLogCount = 0;
        _nativeWideSceneryRepairs.Clear();
        _nativeWideSkyArcs.Clear();
        _nativeWideCoreOccluders.Clear();
    }

    /// <summary>
    /// Native-wide pass using the original scene's world shader inputs. Enumerates the loaded
    /// WGEO meshes independently of the authored 4:3 visibility list. Submits
    /// each front-facing triangle that reaches
    /// either side band, with original vertex colours, animated UV regions,
    /// TPAGE/CLUT state and camera-space depth. The GL backend discards the 4:3
    /// centre for this pass and resolves overlap with its depth attachment.
    /// </summary>
    static bool RenderNativeWideWorldSides(IMemory m)
    {
        if (!GpuHle.NativeWideRendererActive) return false;
        var gpu = Runtime.Gpu;
        var backend = GpuHle.Backend;
        if (gpu == null || backend is not { Ready: true }) return false;
        long cpuStart = Stopwatch.GetTimestamp();
        try
        {
            _nativeWideRam = m is PSMemory psm ? psm.RamBuffer : null;
            _nativeWideRamMask = (_nativeWideRam?.Length ?? 1) - 1;
            uint zoneEntry = m.ReadU32(CamZoneAddr);
        if (!NativeWideGuestPointer(zoneEntry)) return false;
        uint zone = EntryItem(m, zoneEntry, 0);
        if (!NativeWideGuestPointer(zone)) return false;
        int worldCount = (int)m.ReadU32(zone);
        if (worldCount is <= 0 or > 8) return false;
        for (int i = 0; i < 3; i++) _nativeWideFarColor[i] = (int)Gte.ReadControl(21 + i);
        // Beyond the bridges' finite sky cylinder, the atmosphere converges to
        // the game's far colour. The wider view must not expose a black void
        // underneath an otherwise opaque bank of distance fog.
        if (_nativeWideShader == NativeWideShader.Fog && m.ReadU32(Catalog.LevelIdAddr) is 20 or 22)
            _nativeWideFogBackground = (uint)(Math.Clamp(_nativeWideFarColor[0] >> 4, 0, 255)
                | Math.Clamp(_nativeWideFarColor[1] >> 4, 0, 255) << 8
                | Math.Clamp(_nativeWideFarColor[2] >> 4, 0, 255) << 16);
        // Pinstripe's skylights have transparent panes: the sky seen through
        // them is the game's background fill, not scenery (#116). The Tawna
        // rounds' sky strip shows both fills above and below it (#126). The
        // island map's sea is the lower fill (#189).
        bool whole = FreeCam.Drawing;
        if (whole)
            _nativeWideSkyFill = NativeWideSkyFillOf(m, zone, lower: true);
        else if (m.ReadU32(Catalog.LevelIdAddr) is 8 or 36 or 51 or LidTitleMap)
            _nativeWideSkyFill = NativeWideSkyFillOf(m, zone, lower: m.ReadU32(Catalog.LevelIdAddr) != 8);
        if (_nativeWideShader == NativeWideShader.Ripple)
            for (int i = 0; i < 16; i++) _nativeWideRipple[i] = (int)m.ReadU32(0x1F800048u + (uint)i * 4u);
        if (_nativeWideShader is NativeWideShader.Tint or NativeWideShader.FogTint or NativeWideShader.Lamp)
            for (int i = 0; i < 8; i++) _nativeWideLighting[i] = (int)m.ReadU32(0x1F800048u + (uint)i * 4u);
        if (_nativeWideShader == NativeWideShader.FogTint)
        {
            for (int i = 0; i < 3; i++) _nativeWideFarColor[i] = (int)m.ReadU32(0x1F8000E4u + (uint)i * 4u);
            _nativeWideFogShift = (int)m.ReadU32(zone + 0x2ECu) & 31;
            uint visibility = m.ReadU32(zone + 0x2E8u);
            _nativeWideFogFar = m.ReadU32(Catalog.LevelIdAddr) is 20 or 22
                ? (int)((visibility - (3200u * m.ReadU32(0x80061898u) + 409600u)) >> 8)
                : ((int)(visibility - 204800u) >> 8) - (_nativeWideFogShift == 1 ? 1200 : 0);
        }

        var worlds = _nativeWideWorldPool;
        int totalPolygons = 0;
        for (int wi = 0; wi < worldCount; wi++)
        {
            var slot = worlds[wi];
            slot.Neighbor = false;
            slot.Only = null;
            uint world = zone + 4u + (uint)wi * 0x40u;
            uint header = FastU32(m, world + 0x10u);
            uint polygons = FastU32(m, world + 0x14u);
            uint vertices = FastU32(m, world + 0x18u);
            uint texinfos = FastU32(m, world + 0x1Cu);
            // Cortex's arena includes an empty WGEO placeholder. It must not
            // invalidate the other, populated meshes in the same zone.
            if (NativeWideGuestPointer(header) && FastU32(m, header + 0x0Cu) == 0)
            {
                slot.PolyCount = 0;
                slot.VertexCount = 0;
                slot.CameraVertices = null;
                continue;
            }
            if (!NativeWideGuestPointer(header) || !NativeWideGuestPointer(polygons)
                || !NativeWideGuestPointer(vertices) || !NativeWideGuestPointer(texinfos))
                return false;
            int polyCount = (int)FastU32(m, header + 0x0Cu);
            int vertexCount = (int)FastU32(m, header + 0x10u);
            int texinfoCount = (int)FastU32(m, header + 0x14u);
            int tpageCount = (int)FastU32(m, header + 0x18u);
            if (polyCount is <= 0 or > 4096) return false;
            // tpageCount 0: an untextured mesh (the island map's 3g_pW, #189).
            if (vertexCount is <= 0 or > 4096 || texinfoCount is <= 0 or > 4096
                || tpageCount is < 0 or > 8)
                return false;
            totalPolygons += polyCount;
            slot.PolyCount = polyCount;
            slot.VertexCount = vertexCount;
            slot.TexinfoCount = texinfoCount;
            slot.TpageCount = tpageCount;
            slot.Header = header;
            slot.Polygons = polygons;
            slot.Vertices = vertices;
            slot.Texinfos = texinfos;
            slot.Tpages = world + 0x20u;
            slot.X = (int)FastU32(m, world + 4u);
            slot.Y = (int)FastU32(m, world + 8u);
            slot.Z = (int)FastU32(m, world + 0x0Cu);
            uint fog = FastU32(m, 0x1F800100u + (uint)wi * 0x40u);
            slot.FogFar = (ushort)fog;
            slot.FogShift = (int)(fog >> 16) & 31;
            slot.CameraVertices = null;
        }
        int drawWorldCount = AddNativeWideNeighborWorlds(m, zone, worldCount, ref totalPolygons);
        bool gemTempleHidden = !whole && NativeWideGemTempleHidden(m, zoneEntry);
        if (gemTempleHidden)
            for (int wi = 0; wi < drawWorldCount; wi++)
            {
                var world = worlds[wi];
                if (!NativeWideGemTemple(m, world)) continue;
                totalPolygons -= world.PolyCount;
                world.PolyCount = 0;
                world.VertexCount = 0;
            }

        var matrix = _nativeWideMatrix;
        for (int i = 0; i < matrix.Length; i++)
            matrix[i] = (short)m.ReadU16(NativeWideMatrixAddr + (uint)i * 2u);
        int projection = (int)m.ReadU32(NativeWideProjectionAddr);
        if (projection is <= 0 or > 4096) return false;
        _nativeWideOtFar = 0x800 - projection / 2;
        int screenX = (int)Gte.ReadControl(24) >> 16;
        int screenY = (int)Gte.ReadControl(25) >> 16;

        int displayWidth = 512;
        int displayHeight = 216;
        long newest = long.MinValue;
        for (int i = 0; i < GpuHle.RectCount; i++)
        {
            var rect = GpuHle.GetRect(i);
            if (!rect.Valid || rect.Stamp <= newest) continue;
            newest = rect.Stamp;
            displayWidth = rect.W;
            displayHeight = rect.H;
        }
        if (displayWidth is < 256 or > 1024) displayWidth = 512;
        if (displayHeight is < 160 or > 512) displayHeight = 216;
        float coreHalf = displayWidth * 0.5f;
        float wideHalf = coreHalf + GpuHle.WideMargin(displayWidth);
        // Free camera: no 4:3 core, this pass draws the whole frame.
        if (whole) coreHalf = 0f;
        float halfHeight = displayHeight * 0.5f + 16f;
        float viewCenterX = gpu.DrawOffsetX + screenX;
        float viewCenterY = gpu.DrawOffsetY + screenY;
        float near = projection * 0.5f + 1f;

        if (++_nativeWideShadeStamp <= 0)
        {
            foreach (var stamps in _nativeWideVertexShaded)
                if (stamps != null) Array.Clear(stamps);
            _nativeWideShadeStamp = 1;
        }
        int screenOriginX = gpu.DrawOffsetX + screenX;
        int screenOriginY = gpu.DrawOffsetY + screenY;
        for (int wi = 0; wi < drawWorldCount; wi++)
        {
            var world = worlds[wi];
            var vertices = _nativeWideCameraVertices[wi];
            if (vertices == null || vertices.Length < world.VertexCount)
                _nativeWideCameraVertices[wi] = vertices = new NativeWideClipVertex[world.VertexCount];
            var shaded = _nativeWideVertexShaded[wi];
            if (shaded == null || shaded.Length < world.VertexCount)
                _nativeWideVertexShaded[wi] = shaded = new int[world.VertexCount];
            var sxs = _nativeWideScreenX[wi];
            var sys = _nativeWideScreenY[wi];
            if (sxs == null || sxs.Length < world.VertexCount)
            {
                _nativeWideScreenX[wi] = sxs = new float[world.VertexCount];
                _nativeWideScreenY[wi] = sys = new float[world.VertexCount];
            }
            for (int vi = 0; vi < world.VertexCount; vi++)
            {
                TryReadNativeWideCameraVertex(m, world, vi, matrix, 0, 0, shade: false, out vertices[vi]);
                ref readonly var v = ref vertices[vi];
                sxs[vi] = NativeWideProjectAxis(v.X, v.Z, projection, screenOriginX);
                sys![vi] = NativeWideProjectAxis(v.Y, v.Z, projection, screenOriginY);
            }
            world.CameraVertices = vertices;
            world.VertexShaded = shaded;
            world.ScreenX = sxs;
            world.ScreenY = sys;
            world.ScreenCount = _nativeWideFastPaths ? world.VertexCount : 0;
            world.ScreenProjection = projection;
            world.ScreenOriginX = screenOriginX;
            world.ScreenOriginY = screenOriginY;
        }

        uint drawCount = m.ReadU32(DrawCountAddr);
        _nativeWideOpaque.Clear();
        _nativeWideTransparent.Clear();
        _nativeWideExtensions.Clear();
        _nativeWideUnderBackdrop.Clear();
        _nativeWideHaze.Clear();
        _nativeWideCoreOpaque.Clear();
        _nativeWideCoreTransparent.Clear();
        bool beachSky = NativeWideBeachSky(m, worlds, drawWorldCount);
        bool underBackdrop = NativeWideFillsUnderBackdrop(m) || beachSky;
        // Island map (#221): the core shows only the zone's draw list (SLST),
        // built for the 4:3 view, while the bands draw the whole mesh. Near the
        // core edge the list could lack polygons the bands continue (a strip of
        // sea through a far island). The zone's own opaque polygons fill the
        // core too, under the game's image, which paints over them wherever it
        // draws. Semi-transparent ones are left out: the game draws them again.
        bool mapCore = !whole && IslandMapShowing(m);
        _nativeWideCoreDropped.Clear();
        NativeWideUserEditsRefresh(m.ReadU32(Catalog.LevelIdAddr));
        NativeWideEditorCameraSync(m);
        Span<NativeWideClipVertex> repairVertices = stackalloc NativeWideClipVertex[3];
        int clippedPolygons = 0;
        int candidates = 0;
        for (int wi = 0; wi < drawWorldCount; wi++)
        {
            var world = worlds[wi];
            if (m.ReadU32(Catalog.LevelIdAddr) == 15) NativeWideUpstreamTrunkEnd(m, world);
            bool behind = NativeWideRepairsBehind(m, world);
            // Equal-rank fills of two meshes: the same mesh wins in every zone.
            int tie = 0;
            if (behind)
                for (int oi = 0; oi < drawWorldCount; oi++)
                    if (worlds[oi].Only == null && NativeWideMeshOrder(m, worlds[oi]) < NativeWideMeshOrder(m, world)) tie++;
            // Repairs were tuned with each mesh's own zone; neighbours draw only authored polygons,
            // except in levels whose repairs suit every camera drawing the mesh.
            // They close holes only the game's own camera path can see: none for the free camera.
            var repairs = world.Only != null || whole ? Array.Empty<NativeWideRepair>()
                : NativeWideWithUserEdits(m, world, world.Neighbor && !NativeWideNeighborRepairs(m)
                ? Array.Empty<NativeWideRepair>() : NativeWideSceneRepairs(m, world));
            // After the repairs: they are worked out from the authored polygons.
            NativeWideApplyRemoved(m, world);
            if (_nativeWideUserAnyCore && world.Only == null && !whole)
                NativeWideAddUserCore(m, world, repairs, tie, matrix, drawCount, projection, screenX, screenY,
                    gpu.DrawOffsetX, gpu.DrawOffsetY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);
            foreach (var chunk in NativeWideRepairChunksOf(repairs))
            {
                if (!NativeWideBoxTouchesSides(chunk.Min, chunk.Max, world, matrix, near, projection, screenX, screenY,
                        gpu.DrawOffsetX, gpu.DrawOffsetY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight))
                    continue;
                for (int ri = chunk.Start; ri < chunk.End; ri++)
                {
                    var repair = repairs[ri];
                    if (!NativeWideRepairTouchesSides(repair, world, matrix, near, projection, screenX, screenY,
                            gpu.DrawOffsetX, gpu.DrawOffsetY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight))
                        continue;
                    PrimFlags repairFlags;
                    if (repair.Polygon < 0)
                        repairFlags = new PrimFlags { Gouraud = true, WideMode = WidePrimitiveMode.BackdropSides };
                    else
                    {
                        if (!TryNativeWideMaterial(m, world, repair.Polygon, drawCount, out repairFlags,
                            out _, out _, out _, out _, out _, out _, out _)) continue;
                        if (repairFlags.WideMode != WidePrimitiveMode.BackdropSides)
                            repairFlags.WideMode = repair.User && !repair.Behind
                                ? WidePrimitiveMode.WorldUserSides : WidePrimitiveMode.WorldExtensionSides;
                    }
                    repairVertices[0] = NativeWideRepairToCamera(m, repair.A, world, matrix);
                    repairVertices[1] = NativeWideRepairToCamera(m, repair.B, world, matrix);
                    repairVertices[2] = NativeWideRepairToCamera(m, repair.C, world, matrix);
                    int opaqueStart = _nativeWideOpaque.Count, transparentStart = _nativeWideTransparent.Count;
                    AddNativeWideClippedTriangle(repairVertices, projection, screenX, screenY,
                        gpu.DrawOffsetX, gpu.DrawOffsetY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight,
                        repairFlags, !repair.Culled, _nativeWideOpaque, _nativeWideTransparent);
                    if (beachSky && NativeWideBeachHaze(m, world, repair))
                    {
                        NativeWideMoveRange(_nativeWideOpaque, opaqueStart, _nativeWideHaze);
                        NativeWideMoveRange(_nativeWideTransparent, transparentStart, _nativeWideHaze);
                    }
                    if ((behind || repair.Behind) && !repair.Boundary)
                    {
                        float back = NativeWideRankBack(repair, tie);
                        NativeWideBehindScenery(_nativeWideOpaque, opaqueStart, back);
                        NativeWideBehindScenery(_nativeWideTransparent, transparentStart, back);
                        if (underBackdrop)
                        {
                            NativeWideMoveRange(_nativeWideOpaque, opaqueStart, _nativeWideUnderBackdrop);
                            NativeWideMoveRange(_nativeWideTransparent, transparentStart, _nativeWideUnderBackdrop);
                        }
                    }
                }
            }
            if (world.PolyCount == 0) continue;
            // Neighbour meshes also fill the 4:3 core (#105); the zone's own
            // meshes are drawn there by the game itself, except a few
            // polygons whose depth objects are tested against (#178).
            bool ownMapCore = mapCore && !world.Neighbor;
            bool fillCore = (world.Neighbor || ownMapCore) && world.Only == null && !whole;
            int[]? coreOccluders = fillCore || world.Only != null || whole ? null : NativeWideCoreOccluders(m, world);
            bool worldSides = NativeWideWorldTouchesSides(world, near, projection, gpu.DrawOffsetX + screenX,
                viewCenterX, coreHalf);
            if (!worldSides && !fillCore && coreOccluders == null)
                continue;
            int gemColumn = gemTempleHidden && NativeWideGemColumnMesh(m, world) ? NativeWideGemColumnFirst : -1;
            int[]? hiddenSides = whole ? null : NativeWideWithUserHidden(m, world, NativeWideHiddenSides(m, world));
            var only = world.Only;
            for (int oi = 0, polyCount = only?.Length ?? world.PolyCount; oi < polyCount; oi++)
            {
                int pi = only != null ? only[oi] : oi;
                if (gemColumn >= 0 && (uint)(pi - gemColumn) < NativeWideGemColumnCount) continue;
                candidates++;
                uint poly = world.Polygons + (uint)pi * 8u;
                uint p0 = FastU32(m, poly);
                uint p1 = FastU32(m, poly + 4u);
                NativeWidePolygonVertices(p0, p1, out int indexA, out int indexB, out int indexC);
                bool sides = worldSides && (hiddenSides == null || Array.IndexOf(hiddenSides, pi) < 0)
                    && NativeWideTouchesSides(world, indexA, indexB, indexC, near,
                        projection, screenX, screenY, gpu.DrawOffsetX, gpu.DrawOffsetY,
                        viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);
                bool core = (fillCore || coreOccluders != null && Array.BinarySearch(coreOccluders, pi) >= 0)
                    && NativeWideTouchesCore(world, indexA, indexB, indexC, near,
                        projection, screenX, screenY, gpu.DrawOffsetX, gpu.DrawOffsetY,
                        viewCenterX, viewCenterY, coreHalf, halfHeight);
                if (!sides && !core)
                    continue;
                if (!TryNativeWideMaterial(m, world, pi, drawCount, out PrimFlags flags, out bool noCull,
                        out short u0, out short v0, out short u1, out short v1, out short u2, out short v2))
                    continue;
                if (sides)
                    clippedPolygons += AddNativeWideClippedPolygon(
                        m, world, indexA, indexB, indexC, u0, v0, u1, v1, u2, v2,
                        projection, screenX, screenY,
                        gpu.DrawOffsetX, gpu.DrawOffsetY,
                        viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight,
                        flags, noCull, _nativeWideOpaque, _nativeWideTransparent);
                if (core)
                    clippedPolygons += AddNativeWideClippedPolygon(
                        m, world, indexA, indexB, indexC, u0, v0, u1, v1, u2, v2,
                        projection, screenX, screenY,
                        gpu.DrawOffsetX, gpu.DrawOffsetY,
                        viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight,
                        flags with { WideMode = WidePrimitiveMode.WorldCore }, noCull,
                        _nativeWideCoreOpaque, ownMapCore ? _nativeWideCoreDropped : _nativeWideCoreTransparent);
            }
        }

        if (_nativeWideUserCore.Count > 0)
            AddNativeWideUserCoreDepth(m, drawWorldCount, drawCount, near, projection, screenX, screenY,
                gpu.DrawOffsetX, gpu.DrawOffsetY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);
        // Far first within a slot, as the farther triangle would be filed first.
        _nativeWideUserCore.Sort(static (p, q) => p.Slot != q.Slot ? p.Slot.CompareTo(q.Slot)
            : q.Triangle.Depth.CompareTo(p.Triangle.Depth));
        _nativeWideUserCoreNext = 0;
        if (!whole && NativeWideCanopyOf(m.ReadU32(Catalog.LevelIdAddr)) is { } canopy)
            AddNativeWideCanopy(m, canopy, worldCount, matrix, projection, screenX, screenY,
                gpu.DrawOffsetX, gpu.DrawOffsetY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);
        NativeWideSortFarFirst(_nativeWideTransparent);
        _nativeWideDrawX = gpu.DrawOffsetX;
        _nativeWideDrawY = gpu.DrawOffsetY;
        // Fills behind all scenery go first, so the backdrop (no depth) paints
        // over them where it shows, e.g. through The Lab's windows.
        NativeWideSortFarFirst(_nativeWideUnderBackdrop);
        _nativeWidePending.AddRange(_nativeWideHaze);
        _nativeWidePending.AddRange(_nativeWideUnderBackdrop);
        // Spans, not the list indexer: each indexer read copied a whole
        // triangle (~90 bytes), a few percent of the game thread on phones.
        var opaque = CollectionsMarshal.AsSpan(_nativeWideOpaque);
        var transparent = CollectionsMarshal.AsSpan(_nativeWideTransparent);
        foreach (ref readonly var t in opaque)
        {
            if (t.Flags.WideMode == WidePrimitiveMode.BackdropSides) _nativeWidePending.Add(t);
            else if (t.Flags.WideMode == WidePrimitiveMode.WorldExtensionSides) _nativeWideExtensions.Add(t);
        }
        foreach (ref readonly var t in transparent)
        {
            if (t.Flags.WideMode == WidePrimitiveMode.BackdropSides) _nativeWidePending.Add(t);
            else if (t.Flags.WideMode == WidePrimitiveMode.WorldExtensionSides) _nativeWideExtensions.Add(t);
        }
        NativeWideSortFarFirst(_nativeWideExtensions);
        _nativeWidePending.AddRange(_nativeWideExtensions);
        foreach (ref readonly var t in opaque)
            if (t.Flags.WideMode == WidePrimitiveMode.WorldSides)
                _nativeWidePending.Add(t);
        foreach (ref readonly var t in transparent)
            if (t.Flags.WideMode == WidePrimitiveMode.WorldSides && !NativeWideAdditiveGlow(t.Flags))
                _nativeWidePending.Add(t);
        // Wide Editor triangles last, over the scenery they were drawn on.
        foreach (ref readonly var t in opaque)
            if (t.Flags.WideMode == WidePrimitiveMode.WorldUserSides)
                _nativeWidePending.Add(t);
        foreach (ref readonly var t in transparent)
            if (t.Flags.WideMode == WidePrimitiveMode.WorldUserSides)
                _nativeWidePending.Add(t);
        // Additive glows (steam puffs, light): depth-tested but no depth written, after
        // everything they can lie in front of. Written depth made the whole triangle,
        // faint texels included, hide objects behind it in the bands: the Heavy Machinery
        // crate beside the pipe steam lost its left face (#172 follow-up).
        foreach (ref readonly var t in transparent)
            if (t.Flags.WideMode == WidePrimitiveMode.WorldSides && NativeWideAdditiveGlow(t.Flags))
                _nativeWidePending.Add(t with { Flags = t.Flags with { WideMode = WidePrimitiveMode.DepthTest } });
        NativeWideSortFarFirst(_nativeWideCoreTransparent);
        _nativeWideCorePending.AddRange(_nativeWideCoreOpaque);
        _nativeWideCorePending.AddRange(_nativeWideCoreTransparent);
        _nativeWideView = new NativeWideView(projection, screenX, screenY, gpu.DrawOffsetX, gpu.DrawOffsetY,
            viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);

        LastNativeWideCpuMs = (Stopwatch.GetTimestamp() - cpuStart) * 1000.0 / Stopwatch.Frequency;
        if (_nativeWideLogCount < 8)
        {
            _nativeWideLogCount++;
            PaceLog($"native-wide renderer source={totalPolygons} candidates={candidates} "
                + $"clipped={clippedPolygons} "
                + $"side={_nativeWideOpaque.Count}+{_nativeWideTransparent.Count} "
                + $"core={_nativeWideCorePending.Count} "
                + $"cpu={LastNativeWideCpuMs:0.0}ms winding={GpuHle.WideWorldFrontSign} "
                + $"samples={GpuHle.WideWorldPositiveSamples}/{GpuHle.WideWorldNegativeSamples}");
        }
        return true;
        }
        finally
        {
            _nativeWideRam = null;
            _nativeWideRamMask = 0;
            LastNativeWideCpuMs = (Stopwatch.GetTimestamp() - cpuStart) * 1000.0 / Stopwatch.Frequency;
            if (LastNativeWideCpuMs > LastNativeWideCpuPeakMs)
                LastNativeWideCpuPeakMs = LastNativeWideCpuMs;
        }
    }

    /// <summary>
    /// The game draws only the WGEO meshes listed by the current zone. Near a
    /// zone boundary the next zone's meshes are outside the 4:3 frustum but
    /// already inside the 16:9 side bands, so they popped in only once the
    /// camera crossed into that zone (#51). Append the meshes listed by the
    /// neighbouring zones when they and their texture pages are already
    /// resident; nothing is paged in from disc here. Backdrops stay with the
    /// current zone. Sunset Vista's temple repairs are drawn behind all real
    /// scenery, so its temple zones and meshes add only the far forest strip
    /// of their neighbours: at a zone's end the band showed sky where the
    /// next mesh's strip continues the forest behind the ruins.
    /// </summary>
    static int AddNativeWideNeighborWorlds(IMemory m, uint zone, int worldCount, ref int totalPolygons)
    {
        var worlds = _nativeWideWorldPool;
        int fogFar = 0xFFFF, fogShift = 0;
        bool fogFound = false, sunsetTemple = false;
        for (int wi = 0; wi < worldCount; wi++)
        {
            var world = worlds[wi];
            if (world.PolyCount == 0) continue;
            if (!FreeCam.Drawing && NativeWideSunsetTemple(m, world)) sunsetTemple = true;
            if (!fogFound && FastU32(m, world.Header + 0x1Cu) == 0)
            {
                fogFar = world.FogFar;
                fogShift = world.FogShift;
                fogFound = true;
            }
        }
        int neighborCount = (int)m.ReadU32(zone + 0x210u);
        if (neighborCount is <= 0 or > 8) return worldCount;
        uint shader = m.ReadU32(zone + 0x2FCu) & NativeWideShaderMask;
        // Same origin as GfxLoadWorlds: (header trans - cam_trans >> 8) by ms_cam_rot2.
        int camX = (int)m.ReadU32(NativeWideCamTransAddr) >> 8;
        int camY = (int)m.ReadU32(NativeWideCamTransAddr + 4u) >> 8;
        int camZ = (int)m.ReadU32(NativeWideCamTransAddr + 8u) >> 8;
        Span<int> rotation = stackalloc int[9];
        for (int i = 0; i < rotation.Length; i++)
            rotation[i] = (short)m.ReadU16(NativeWideWorldMatrixAddr + (uint)i * 2u);

        int count = worldCount;
        for (int ni = 0; ni < neighborCount && count < NativeWideMaxWorlds; ni++)
        {
            uint neighbor = NativeWideResidentEntry(m, m.ReadU32(zone + 0x214u + (uint)ni * 4u), NativeWideZdatType);
            if (neighbor == 0) continue;
            uint header = EntryItem(m, neighbor, 0);
            if (header == zone || !NativeWideGuestPointer(header)) continue;
            // Every mesh is shaded with the current zone's mode.
            if ((m.ReadU32(header + 0x2FCu) & NativeWideShaderMask) != shader) continue;
            int neighborWorlds = (int)m.ReadU32(header);
            if (neighborWorlds is <= 0 or > 8) continue;
            for (int wj = 0; wj < neighborWorlds && count < NativeWideMaxWorlds; wj++)
            {
                uint wgeo = NativeWideResidentEntry(m, m.ReadU32(header + 4u + (uint)wj * 0x40u), NativeWideWgeoType);
                if (wgeo == 0) continue;
                uint wgeoHeader = EntryItem(m, wgeo, 0);
                uint polygons = EntryItem(m, wgeo, 1);
                uint vertices = EntryItem(m, wgeo, 2);
                if (!NativeWideGuestPointer(wgeoHeader) || !NativeWideGuestPointer(polygons)
                    || !NativeWideGuestPointer(vertices))
                    continue;
                if (FastU32(m, wgeoHeader + 0x1Cu) != 0) continue;
                bool listed = false;
                for (int k = 0; k < count && !listed; k++)
                    listed = worlds[k].PolyCount > 0 && worlds[k].Header == wgeoHeader;
                if (listed) continue;
                int polyCount = (int)FastU32(m, wgeoHeader + 0x0Cu);
                int vertexCount = (int)FastU32(m, wgeoHeader + 0x10u);
                int texinfoCount = (int)FastU32(m, wgeoHeader + 0x14u);
                int tpageCount = (int)FastU32(m, wgeoHeader + 0x18u);
                if (polyCount is <= 0 or > 4096 || vertexCount is <= 0 or > 4096
                    || texinfoCount is <= 0 or > 4096 || tpageCount is < 0 or > 8)
                    continue;
                var slot = worlds[count];
                bool textures = true;
                for (int ti = 0; ti < tpageCount && textures; ti++)
                {
                    slot.NeighborTpages[ti] = NativeWideTpageWord(m, FastU32(m, wgeoHeader + 0x20u + (uint)ti * 4u));
                    textures = slot.NeighborTpages[ti] != 0;
                }
                if (!textures) continue;
                slot.Neighbor = true;
                slot.PolyCount = polyCount;
                slot.VertexCount = vertexCount;
                slot.TexinfoCount = texinfoCount;
                slot.TpageCount = tpageCount;
                slot.Header = wgeoHeader;
                slot.Polygons = polygons;
                slot.Vertices = vertices;
                slot.Texinfos = wgeoHeader + 0x40u;
                slot.Tpages = 0;
                int dx = (int)FastU32(m, wgeoHeader) - camX;
                int dy = (int)FastU32(m, wgeoHeader + 4u) - camY;
                int dz = (int)FastU32(m, wgeoHeader + 8u) - camZ;
                slot.X = (rotation[0] * dx + rotation[1] * dy + rotation[2] * dz) >> 12;
                slot.Y = (rotation[3] * dx + rotation[4] * dy + rotation[5] * dz) >> 12;
                slot.Z = (rotation[6] * dx + rotation[7] * dy + rotation[8] * dz) >> 12;
                slot.FogFar = fogFar;
                slot.FogShift = fogShift;
                slot.CameraVertices = null;
                slot.Only = null;
                if (sunsetTemple || !FreeCam.Drawing && NativeWideSunsetTemple(m, slot))
                {
                    slot.Only = NativeWideSunsetForestStrip(m, slot);
                    if (slot.Only.Length == 0) continue;
                    polyCount = slot.Only.Length;
                }
                totalPolygons += polyCount;
                count++;
            }
        }
        return count;
    }

    // Road to Nowhere's gem path (zones s0_kZ-s3_kZ) branches right off the
    // main bridge. The bridge zones around the junction list its temple too,
    // but the retail camera never faces it from there; the side bands showed
    // it floating in the sky (#78). Draw it only while the camera is on the gem path.
    static bool NativeWideGemTempleHidden(IMemory m, uint zoneEntry) =>
        m.ReadU32(Catalog.LevelIdAddr) == 20
        && m.ReadU32(zoneEntry + 4u) is not (0x3807CA7Bu or 0x380FCA7Bu or 0x3817CA7Bu or 0x381FCA7Bu);

    static bool NativeWideGemTemple(IMemory m, NativeWideWorld world) =>
        world.PolyCount == 1209 && world.VertexCount == 1122
        && (int)FastU32(m, world.Header) == 17800 && (int)FastU32(m, world.Header + 8u) == -73200;

    // A lone column beside the temple (X 7512-7664) belongs to the bridge
    // mesh 4__kW instead; it is the only part of that mesh beyond X 4200.
    const int NativeWideGemColumnFirst = 1204;
    const uint NativeWideGemColumnCount = 16;

    static bool NativeWideGemColumnMesh(IMemory m, NativeWideWorld world) =>
        world.PolyCount == 2624 && world.VertexCount == 2609
        && FastU32(m, world.Header) == 0 && (int)FastU32(m, world.Header + 8u) == -68050;

    // NSLookup would page a missing entry in from disc. Read the reference
    // (EID or page table entry) instead and skip anything not resident.
    static uint NativeWideResidentEntry(IMemory m, uint reference, uint type)
    {
        uint entry = EntryFromRef(m, reference);
        if (entry == 0) entry = ProbeEidEntry(m, reference);
        return entry != 0 && m.ReadU32(entry + 8u) == type ? entry : 0;
    }

    // A texture page in VRAM leaves its GPU page word (0x80000002 | CLUT and
    // page bits) in the page table entry. An odd page id means it is not loaded.
    static uint NativeWideTpageWord(IMemory m, uint reference)
    {
        uint pte = (reference & 1u) != 0 ? ProbeEidPte(m, reference) : reference;
        if (!NativeWideGuestPointer(pte)) return 0;
        uint word = m.ReadU32(pte);
        return (word & 0xFF000003u) == 0x80000002u ? word : 0;
    }

    /// <summary>
    /// Diagnostics (WideProbe): a hash of every field of the side and core triangles
    /// waiting to be drawn, so two builds can be shown to submit the same geometry.
    /// </summary>
    public static ulong NativeWidePendingHash()
    {
        ulong h = 14695981039346656037ul;
        void Mix(ulong v) { h = (h ^ v) * 1099511628211ul; }
        void Vertex(in HleVertex v)
        {
            Mix(BitConverter.SingleToUInt32Bits(v.X)); Mix(BitConverter.SingleToUInt32Bits(v.Y));
            Mix(BitConverter.SingleToUInt32Bits(v.Z));
            Mix((ulong)v.R | (ulong)v.G << 8 | (ulong)v.B << 16 | (ulong)(ushort)v.U << 24
                | (ulong)(ushort)v.V << 40 | (v.HasGteZ ? 1ul << 56 : 0));
        }
        void Triangles(List<NativeWideTriangle> list)
        {
            Mix((ulong)list.Count);
            foreach (ref readonly var t in CollectionsMarshal.AsSpan(list))
            {
                Vertex(t.A); Vertex(t.B); Vertex(t.C);
                var f = t.Flags;
                Mix((f.Textured ? 1ul : 0) | (f.SemiTrans ? 2ul : 0) | (f.RawTexture ? 4ul : 0) | (f.Gouraud ? 8ul : 0)
                    | (ulong)f.TPage << 8 | (ulong)f.Clut << 24 | (ulong)(uint)f.OtIndex << 40);
                Mix((ulong)(int)f.WideMode);
                Mix(BitConverter.SingleToUInt32Bits(t.Depth));
            }
        }
        Triangles(_nativeWidePending);
        Triangles(_nativeWideCorePending);
        Mix((ulong)_nativeWideUserCore.Count);
        return h;
    }

    public static double ConsumeNativeWideCpuPeakMs()
    {
        double peak = LastNativeWideCpuPeakMs;
        LastNativeWideCpuPeakMs = LastNativeWideCpuMs;
        return peak;
    }

    /// <summary>
    /// JIT the native-wide helpers before the first gameplay frame. Android ships
    /// without AOT, so the first walk into a new WGEO otherwise compiles methods
    /// on the hot path (Cemu-style stutter, but on the CPU).
    /// </summary>
    public static void WarmNativeWideJit()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var method in typeof(FramePacing).GetMethods(flags))
        {
            if (method.IsGenericMethodDefinition || method.ContainsGenericParameters)
                continue;
            string name = method.Name;
            if (!name.Contains("NativeWide", StringComparison.Ordinal)
                && name is not ("ClipHlePlane" or "LerpHle" or "FastU32"
                    or "EmitNativeWideBand" or "EmitNativeWideUnclipped"))
                continue;
            try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
            catch { /* dynamic or unsupported signatures */ }
        }
    }

    // SkipLocalsInit: the stackalloc vertex buffers are written before they
    // are read; zeroing them was a memset per triangle.
    [SkipLocalsInit]
    static int AddNativeWideClippedPolygon(
        IMemory m,
        NativeWideWorld world,
        int indexA,
        int indexB,
        int indexC,
        short u0,
        short v0,
        short u1,
        short v1,
        short u2,
        short v2,
        int projection,
        int screenX,
        int screenY,
        int drawX,
        int drawY,
        float viewCenterX,
        float viewCenterY,
        float coreHalf,
        float wideHalf,
        float halfHeight,
        PrimFlags flags,
        bool noCull,
        List<NativeWideTriangle> opaque,
        List<NativeWideTriangle> transparent)
    {
        var cached = world.CameraVertices;
        if (cached == null
            || (uint)indexA >= (uint)cached.Length
            || (uint)indexB >= (uint)cached.Length
            || (uint)indexC >= (uint)cached.Length)
            return 0;
        NativeWideEnsureShaded(m, world, indexA);
        NativeWideEnsureShaded(m, world, indexB);
        NativeWideEnsureShaded(m, world, indexC);
        Span<NativeWideClipVertex> input = stackalloc NativeWideClipVertex[3];
        input[0] = cached[indexA] with { U = u0, V = v0 };
        input[1] = cached[indexB] with { U = u1, V = v1 };
        input[2] = cached[indexC] with { U = u2, V = v2 };
        return AddNativeWideClippedTriangle(input, projection, screenX, screenY, drawX, drawY,
            viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight, flags, noCull, opaque, transparent);
    }

    [SkipLocalsInit]
    static int AddNativeWideClippedTriangle(
        ReadOnlySpan<NativeWideClipVertex> input, int projection, int screenX, int screenY,
        int drawX, int drawY, float viewCenterX, float viewCenterY, float coreHalf, float wideHalf,
        float halfHeight, PrimFlags flags, bool noCull,
        List<NativeWideTriangle> opaque, List<NativeWideTriangle> transparent)
    {
        double near = projection * 0.5 + 1.0;
        Span<HleVertex> projected = stackalloc HleVertex[4];
        int clippedCount;
        // Wholly in front of the near plane (nearly every triangle): the clip below
        // would only copy the three corners in order.
        if (_nativeWideFastPaths && input[0].Z >= near && input[1].Z >= near && input[2].Z >= near)
        {
            clippedCount = 3;
            for (int i = 0; i < 3; i++)
                projected[i] = ProjectNativeWideClipVertex(input[i], projection, screenX, screenY, drawX, drawY);
        }
        else
        {
            Span<NativeWideClipVertex> clipped = stackalloc NativeWideClipVertex[4];
            clippedCount = 0;
            var previous = input[2];
            bool previousInside = previous.Z >= near;
            for (int i = 0; i < 3; i++)
            {
                var current = input[i];
                bool currentInside = current.Z >= near;
                if (currentInside != previousInside)
                {
                    float t = (float)((near - previous.Z) / (current.Z - previous.Z));
                    clipped[clippedCount++] = NativeWideLerp(previous, current, t);
                }
                if (currentInside)
                    clipped[clippedCount++] = current;
                previous = current;
                previousInside = currentInside;
            }
            if (clippedCount < 3) return 0;
            for (int i = 0; i < clippedCount; i++)
                projected[i] = ProjectNativeWideClipVertex(clipped[i], projection, screenX, screenY, drawX, drawY);
        }

        int added = 0;
        for (int i = 1; i + 1 < clippedCount; i++)
        {
            var a = projected[0];
            var b = projected[i];
            var c = projected[i + 1];
            double area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (Math.Abs(area) < 0.01) continue;
            int winding = area > 0 ? 1 : -1;
            if (!noCull && winding != GpuHle.WideWorldFrontSign) continue;
            float minX = Math.Min(a.X, Math.Min(b.X, c.X));
            float maxX = Math.Max(a.X, Math.Max(b.X, c.X));
            float minY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
            float maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
            if (maxX < viewCenterX - wideHalf || minX > viewCenterX + wideHalf
                || maxY < viewCenterY - halfHeight || minY > viewCenterY + halfHeight)
                continue;
            float y0 = viewCenterY - halfHeight, y1 = viewCenterY + halfHeight;
            if (coreHalf <= 0f)
            {
                float all0 = viewCenterX - wideHalf, all1 = viewCenterX + wideHalf;
                added += minX >= all0 && maxX <= all1 && minY >= y0 && maxY <= y1
                    ? EmitNativeWideUnclipped(a, b, c, flags, opaque, transparent)
                    : EmitNativeWideBand(a, b, c, all0, all1, y0, y1, flags, opaque, transparent);
                continue;
            }
            if (flags.WideMode == WidePrimitiveMode.WorldCore)
            {
                // Core fill: the 4:3 view only, the side bands have their own pass.
                float core0 = viewCenterX - coreHalf, core1 = viewCenterX + coreHalf;
                if (maxX <= core0 || minX >= core1) continue;
                added += minX >= core0 && maxX <= core1 && minY >= y0 && maxY <= y1
                    ? EmitNativeWideUnclipped(a, b, c, flags, opaque, transparent)
                    : EmitNativeWideBand(a, b, c, core0, core1, y0, y1, flags, opaque, transparent);
                continue;
            }
            if (minX >= viewCenterX - coreHalf && maxX <= viewCenterX + coreHalf)
                continue;
            // Clip spanning sky/ground triangles to the two 16:9 side bands so
            // they are not rasterized across the 4:3 core. Triangles already
            // wholly in one band skip the Sutherland–Hodgman pass.
            float left0 = viewCenterX - wideHalf, left1 = viewCenterX - coreHalf + 2f;
            float right0 = viewCenterX + coreHalf - 2f, right1 = viewCenterX + wideHalf;
            if (maxX <= left1)
            {
                added += minX >= left0 && minY >= y0 && maxY <= y1
                    ? EmitNativeWideUnclipped(a, b, c, flags, opaque, transparent)
                    : EmitNativeWideBand(a, b, c, left0, left1, y0, y1, flags, opaque, transparent);
            }
            else if (minX >= right0)
            {
                added += maxX <= right1 && minY >= y0 && maxY <= y1
                    ? EmitNativeWideUnclipped(a, b, c, flags, opaque, transparent)
                    : EmitNativeWideBand(a, b, c, right0, right1, y0, y1, flags, opaque, transparent);
            }
            else
            {
                added += EmitNativeWideBand(a, b, c, left0, left1, y0, y1, flags, opaque, transparent);
                added += EmitNativeWideBand(a, b, c, right0, right1, y0, y1, flags, opaque, transparent);
            }
        }
        return added;
    }

    static int EmitNativeWideUnclipped(
        in HleVertex a, in HleVertex b, in HleVertex c, in PrimFlags flags,
        List<NativeWideTriangle> opaque, List<NativeWideTriangle> transparent)
    {
        var triangle = new NativeWideTriangle(a, b, c, flags, (a.Z + b.Z + c.Z) / 3f);
        if (flags.SemiTrans) transparent.Add(triangle);
        else opaque.Add(triangle);
        return 1;
    }

    [SkipLocalsInit]
    static int EmitNativeWideBand(
        in HleVertex a, in HleVertex b, in HleVertex c,
        float x0, float x1, float y0, float y1, in PrimFlags flags,
        List<NativeWideTriangle> opaque, List<NativeWideTriangle> transparent)
    {
        Span<HleVertex> input = stackalloc HleVertex[8];
        Span<HleVertex> output = stackalloc HleVertex[8];
        input[0] = a; input[1] = b; input[2] = c;
        int count = 3;
        // A plane no corner is outside of would only copy the polygon: skip it.
        // The polygon is back in `input` after each plane.
        if (!_nativeWideFastPaths || !NativeWideAllInside(input, count, x0, vertical: true, keepPositive: true))
        {
            count = ClipHlePlane(input, count, output, x0, vertical: true, keepPositive: true);
            output[..count].CopyTo(input);
        }
        if (!_nativeWideFastPaths || !NativeWideAllInside(input, count, x1, vertical: true, keepPositive: false))
        {
            count = ClipHlePlane(input, count, output, x1, vertical: true, keepPositive: false);
            output[..count].CopyTo(input);
        }
        if (!_nativeWideFastPaths || !NativeWideAllInside(input, count, y0, vertical: false, keepPositive: true))
        {
            count = ClipHlePlane(input, count, output, y0, vertical: false, keepPositive: true);
            output[..count].CopyTo(input);
        }
        if (!_nativeWideFastPaths || !NativeWideAllInside(input, count, y1, vertical: false, keepPositive: false))
        {
            count = ClipHlePlane(input, count, output, y1, vertical: false, keepPositive: false);
            output[..count].CopyTo(input);
        }
        if (count < 3) return 0;

        int added = 0;
        for (int i = 1; i + 1 < count; i++)
        {
            var pa = input[0];
            var pb = input[i];
            var pc = input[i + 1];
            if (Math.Abs((pb.X - pa.X) * (pc.Y - pa.Y) - (pb.Y - pa.Y) * (pc.X - pa.X)) < 0.01)
                continue;
            var triangle = new NativeWideTriangle(pa, pb, pc, flags, (pa.Z + pb.Z + pc.Z) / 3f);
            if (flags.SemiTrans) transparent.Add(triangle);
            else opaque.Add(triangle);
            added++;
        }
        return added;
    }

    // ClipHlePlane's own inside test, for every corner.
    static bool NativeWideAllInside(ReadOnlySpan<HleVertex> polygon, int count, float edge, bool vertical, bool keepPositive)
    {
        for (int i = 0; i < count; i++)
        {
            float coord = vertical ? polygon[i].X : polygon[i].Y;
            float dist = keepPositive ? coord - edge : edge - coord;
            if (!(dist >= 0f)) return false;
        }
        return true;
    }

    static int ClipHlePlane(
        ReadOnlySpan<HleVertex> input, int count, Span<HleVertex> output,
        float edge, bool vertical, bool keepPositive)
    {
        if (count <= 0) return 0;
        int n = 0;
        var prev = input[count - 1];
        float prevCoord = vertical ? prev.X : prev.Y;
        float prevDist = keepPositive ? prevCoord - edge : edge - prevCoord;
        bool prevInside = prevDist >= 0f;
        for (int i = 0; i < count; i++)
        {
            var current = input[i];
            float curCoord = vertical ? current.X : current.Y;
            float curDist = keepPositive ? curCoord - edge : edge - curCoord;
            bool curInside = curDist >= 0f;
            if (curInside != prevInside && n < output.Length)
            {
                float denom = prevDist - curDist;
                float t = Math.Abs(denom) < 1e-8f ? 0f : prevDist / denom;
                output[n++] = LerpHle(prev, current, t);
            }
            if (curInside && n < output.Length)
                output[n++] = current;
            prev = current;
            prevDist = curDist;
            prevInside = curInside;
        }
        return n;
    }

    // A corner made by clipping in screen space. Colours and UVs stay affine,
    // as the unclipped triangle draws them, but depth follows the perspective:
    // only 1/Z is linear across the screen. A linear Z put band-edge corners
    // too far away, so walls 40 units behind Lights Out's window panes showed
    // through them in triangular patches (#144).
    static HleVertex LerpHle(in HleVertex a, in HleVertex b, float t) => new()
    {
        X = a.X + (b.X - a.X) * t,
        Y = a.Y + (b.Y - a.Y) * t,
        Z = a.HasGteZ && b.HasGteZ && a.Z > 0f && b.Z > 0f
            ? 1f / (1f / a.Z + (1f / b.Z - 1f / a.Z) * t)
            : a.Z + (b.Z - a.Z) * t,
        R = (byte)Math.Clamp((int)(a.R + (b.R - a.R) * t + 0.5f), 0, 255),
        G = (byte)Math.Clamp((int)(a.G + (b.G - a.G) * t + 0.5f), 0, 255),
        B = (byte)Math.Clamp((int)(a.B + (b.B - a.B) * t + 0.5f), 0, 255),
        U = (short)NativeWideRound(a.U + (b.U - a.U) * t),
        V = (short)NativeWideRound(a.V + (b.V - a.V) * t),
        HasGteZ = a.HasGteZ && b.HasGteZ,
    };

    static bool TryReadNativeWideCameraVertex(
        IMemory m,
        NativeWideWorld world,
        int vertexIndex,
        short[] matrix,
        short u,
        short v,
        bool shade,
        out NativeWideClipVertex result)
    {
        if ((uint)vertexIndex >= (uint)world.VertexCount)
        {
            result = default;
            return false;
        }
        if (world.CameraVertices is { } cached)
        {
            if (shade) NativeWideEnsureShaded(m, world, vertexIndex);
            result = cached[vertexIndex] with { U = u, V = v };
            return true;
        }
        uint vertex = world.Vertices + (uint)vertexIndex * 8u;
        uint v0 = FastU32(m, vertex);
        uint v1 = FastU32(m, vertex + 4u);
        int x = NativeWideSign13((int)((v1 >> 3) & 0x1FFFu)) * 8;
        int y = NativeWideSign13((int)((v1 >> 19) & 0x1FFFu)) * 8;
        int z = NativeWideSign13((int)(v0 >> 24)
            + (int)(((v1 >> 1) & 3u) << 8)
            + (int)(((v1 >> 16) & 7u) << 10)) * 8;
        if (_nativeWideShader == NativeWideShader.Ripple && (v1 & 1u) != 0)
        {
            int wave = (int)(((v1 >> 19) + ((v1 & 0xFFF8u) >> 3)) & 15u);
            y = (short)(y + _nativeWideRipple[wave]);
            x = (short)v1;
        }
        float rx = (((long)matrix[0] * x + (long)matrix[1] * y + (long)matrix[2] * z) >> 12) + world.X;
        float ry = (((long)matrix[3] * x + (long)matrix[4] * y + (long)matrix[5] * z) >> 12) + world.Y;
        float rz = (((long)matrix[6] * x + (long)matrix[7] * y + (long)matrix[8] * z) >> 12) + world.Z;
        int r = (byte)v0, g = (byte)(v0 >> 8), b = (byte)(v0 >> 16);
        if (shade)
            NativeWideShadeVertex(m, world, x, y, z, rz, (v1 & 1u) != 0, ref r, ref g, ref b);
        result = new NativeWideClipVertex(rx, ry, rz, r, g, b, u, v);
        return true;
    }

    static void NativeWideEnsureShaded(IMemory m, NativeWideWorld world, int vertexIndex)
    {
        var shaded = world.VertexShaded;
        var verts = world.CameraVertices;
        if (shaded == null || verts == null || (uint)vertexIndex >= (uint)shaded.Length
            || shaded[vertexIndex] == _nativeWideShadeStamp)
            return;
        if (_nativeWideShader is NativeWideShader.Normal or NativeWideShader.Ripple)
        {
            shaded[vertexIndex] = _nativeWideShadeStamp;
            return;
        }

        var v = verts[vertexIndex];
        int r = (int)(v.R + 0.5f), g = (int)(v.G + 0.5f), b = (int)(v.B + 0.5f);
        int lx = 0, ly = 0, lz = 0;
        bool lightBank = false;
        if (_nativeWideShader is NativeWideShader.Lamp or NativeWideShader.Tint or NativeWideShader.FogTint)
        {
            uint vertex = world.Vertices + (uint)vertexIndex * 8u;
            uint v0 = FastU32(m, vertex);
            uint v1 = FastU32(m, vertex + 4u);
            lx = NativeWideSign13((int)((v1 >> 3) & 0x1FFFu)) * 8;
            ly = NativeWideSign13((int)((v1 >> 19) & 0x1FFFu)) * 8;
            lz = NativeWideSign13((int)(v0 >> 24)
                + (int)(((v1 >> 1) & 3u) << 8)
                + (int)(((v1 >> 16) & 7u) << 10)) * 8;
            lightBank = (v1 & 1u) != 0;
        }
        NativeWideShadeVertex(m, world, lx, ly, lz, v.Z, lightBank, ref r, ref g, ref b);
        verts[vertexIndex] = v with { R = r, G = g, B = b };
        shaded[vertexIndex] = _nativeWideShadeStamp;
    }

    static void NativeWideShadeVertex(IMemory m, NativeWideWorld world, int x, int y, int z,
        float rz, bool lightBank, ref int r, ref int g, ref int b)
    {
        int sz = Math.Clamp((int)rz, 0, 0xFFFF);
        if (_nativeWideShader is NativeWideShader.Tint or NativeWideShader.FogTint)
        {
            // Lightning banks: fx vertices take far colour 2 / IR0 2 (the
            // flash), the rest far colour 1 / IR0 1 (#123).
            int bank = lightBank ? 4 : 0;
            int amount = (short)_nativeWideLighting[bank + 3];
            r = NativeWideDepthCue(r, _nativeWideLighting[bank], amount);
            g = NativeWideDepthCue(g, _nativeWideLighting[bank + 1], amount);
            b = NativeWideDepthCue(b, _nativeWideLighting[bank + 2], amount);
        }
        if (_nativeWideShader == NativeWideShader.Lamp && !OversightSkyUnlit(m, world.Header))
        {
            int distance = Math.Abs((int)FastU32(m, world.Header) + x - _nativeWideLighting[0])
                + Math.Abs((int)FastU32(m, world.Header + 4) + y - _nativeWideLighting[1])
                + Math.Abs((int)FastU32(m, world.Header + 8) + z - _nativeWideLighting[2]);
            int amount = Math.Clamp(distance + (int)((uint)distance >> (_nativeWideLighting[3] & 31))
                - (int)((uint)distance >> (_nativeWideLighting[4] & 31))
                + _nativeWideLighting[lightBank ? 6 : 5], 0, 4095);
            r = NativeWideDepthCue(r, _nativeWideFarColor[0], amount);
            g = NativeWideDepthCue(g, _nativeWideFarColor[1], amount);
            b = NativeWideDepthCue(b, _nativeWideFarColor[2], amount);
        }
        int far = _nativeWideShader == NativeWideShader.FogTint ? _nativeWideFogFar : world.FogFar;
        int shift = _nativeWideShader == NativeWideShader.FogTint ? _nativeWideFogShift : world.FogShift;
        if (_nativeWideShader is NativeWideShader.Fog or NativeWideShader.FogTint && sz > far)
        {
            // The game loads this into the 16-bit IR0, so past (far + 0x8000 >> shift)
            // the value wraps negative and the colour turns bright again. Retail
            // never draws that far (Jaws of Darkness: deepest listed poly ~9600), but
            // the 16:9 pass does: far neighbour meshes showed as lit fragments that
            // went dark as the camera came closer (#138). Saturate instead.
            int amount = (int)Math.Min((long)(sz - far) << shift, 0x7FFF);
            r = NativeWideDepthCue(r, _nativeWideFarColor[0], amount);
            g = NativeWideDepthCue(g, _nativeWideFarColor[1], amount);
            b = NativeWideDepthCue(b, _nativeWideFarColor[2], amount);
        }
    }

    // DPCS, sf=12: preserve the GTE's signed IR0 and intermediate saturation.
    // This does not change the live GTE registers or its vertex/depth cache.
    static int NativeWideDepthCue(int color, int farColor, int amount)
    {
        int delta = Math.Clamp(farColor - (color << 4), -0x8000, 0x7FFF);
        return Math.Clamp((int)(((long)delta * amount + ((long)color << 16)) >> 16), 0, 255);
    }

    static NativeWideClipVertex NativeWideLerp(NativeWideClipVertex a, NativeWideClipVertex b, float t) => new(
        a.X + (b.X - a.X) * t,
        a.Y + (b.Y - a.Y) * t,
        a.Z + (b.Z - a.Z) * t,
        a.R + (b.R - a.R) * t,
        a.G + (b.G - a.G) * t,
        a.B + (b.B - a.B) * t,
        a.U + (b.U - a.U) * t,
        a.V + (b.V - a.V) * t);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float NativeWideProjectAxis(float axis, float depth, int projection, int origin)
    {
        float sz = Math.Min(Math.Max(depth, 1f), 65535f);
        float ir = Math.Clamp(axis, -32768f, 32767f);
        return origin + projection * ir / sz;
    }

    // NativeWideProjectAxis of a camera vertex, from the per-frame cache when it was
    // projected with the same projection and origin (always, for the zone pass).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float NativeWideScreenX(NativeWideWorld world, int index, in NativeWideClipVertex v, int projection, int originX) =>
        (uint)index < (uint)world.ScreenCount && originX == world.ScreenOriginX && projection == world.ScreenProjection
            ? world.ScreenX![index] : NativeWideProjectAxis(v.X, v.Z, projection, originX);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float NativeWideScreenY(NativeWideWorld world, int index, in NativeWideClipVertex v, int projection, int originY) =>
        (uint)index < (uint)world.ScreenCount && originY == world.ScreenOriginY && projection == world.ScreenProjection
            ? world.ScreenY![index] : NativeWideProjectAxis(v.Y, v.Z, projection, originY);

    static bool NativeWideTouchesSides(
        NativeWideWorld world, int ia, int ib, int ic, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float wideHalf, float halfHeight)
    {
        var verts = world.CameraVertices;
        if (verts == null || (uint)ia >= (uint)verts.Length
            || (uint)ib >= (uint)verts.Length || (uint)ic >= (uint)verts.Length)
            return false;
        ref readonly var a = ref verts[ia]; ref readonly var b = ref verts[ib]; ref readonly var c = ref verts[ic];
        if (a.Z < near || b.Z < near || c.Z < near) return true;

        int ox = drawX + screenX, oy = drawY + screenY;
        float ax = NativeWideScreenX(world, ia, a, projection, ox);
        float bx = NativeWideScreenX(world, ib, b, projection, ox);
        float cx = NativeWideScreenX(world, ic, c, projection, ox);
        float minX = Math.Min(ax, Math.Min(bx, cx));
        float maxX = Math.Max(ax, Math.Max(bx, cx));
        if (maxX < viewCenterX - wideHalf || minX > viewCenterX + wideHalf) return false;
        if (minX >= viewCenterX - coreHalf && maxX <= viewCenterX + coreHalf) return false;

        float ay = NativeWideScreenY(world, ia, a, projection, oy);
        float by = NativeWideScreenY(world, ib, b, projection, oy);
        float cy = NativeWideScreenY(world, ic, c, projection, oy);
        float minY = Math.Min(ay, Math.Min(by, cy));
        float maxY = Math.Max(ay, Math.Max(by, cy));
        return maxY >= viewCenterY - halfHeight && minY <= viewCenterY + halfHeight;
    }

    // Counterpart of NativeWideTouchesSides for the core fill: does the
    // triangle reach the 4:3 view?
    static bool NativeWideTouchesCore(
        NativeWideWorld world, int ia, int ib, int ic, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float halfHeight)
    {
        var verts = world.CameraVertices;
        if (verts == null || (uint)ia >= (uint)verts.Length
            || (uint)ib >= (uint)verts.Length || (uint)ic >= (uint)verts.Length)
            return false;
        ref readonly var a = ref verts[ia]; ref readonly var b = ref verts[ib]; ref readonly var c = ref verts[ic];
        if (a.Z < near && b.Z < near && c.Z < near) return false;
        if (a.Z < near || b.Z < near || c.Z < near) return true;

        int ox = drawX + screenX, oy = drawY + screenY;
        float ax = NativeWideScreenX(world, ia, a, projection, ox);
        float bx = NativeWideScreenX(world, ib, b, projection, ox);
        float cx = NativeWideScreenX(world, ic, c, projection, ox);
        if (Math.Max(ax, Math.Max(bx, cx)) <= viewCenterX - coreHalf
            || Math.Min(ax, Math.Min(bx, cx)) >= viewCenterX + coreHalf) return false;

        float ay = NativeWideScreenY(world, ia, a, projection, oy);
        float by = NativeWideScreenY(world, ib, b, projection, oy);
        float cy = NativeWideScreenY(world, ic, c, projection, oy);
        return Math.Max(ay, Math.Max(by, cy)) >= viewCenterY - halfHeight
            && Math.Min(ay, Math.Min(by, cy)) <= viewCenterY + halfHeight;
    }

    // The same test for repairs, from their positions alone: levels with
    // thousands of repairs skip material lookup and shading for the ones
    // outside the side bands. Repairs come in spatially coherent runs (the
    // cells of a row, the strips of an edge), so whole runs are tested first.
    readonly record struct NativeWideRepairChunk(int Start, int End, Vector3 Min, Vector3 Max);
    const int NativeWideRepairChunkSize = 32;
    static readonly ConditionalWeakTable<IReadOnlyList<NativeWideRepair>, NativeWideRepairChunk[]> _nativeWideRepairChunks = new();

    static NativeWideRepairChunk[] NativeWideRepairChunksOf(IReadOnlyList<NativeWideRepair> repairs)
    {
        if (repairs.Count == 0) return [];
        if (_nativeWideRepairChunks.TryGetValue(repairs, out var cached)) return cached;
        var chunks = new NativeWideRepairChunk[(repairs.Count + NativeWideRepairChunkSize - 1) / NativeWideRepairChunkSize];
        for (int ci = 0; ci < chunks.Length; ci++)
        {
            int start = ci * NativeWideRepairChunkSize, end = Math.Min(start + NativeWideRepairChunkSize, repairs.Count);
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            for (int i = start; i < end; i++)
            {
                var r = repairs[i];
                min = Vector3.Min(min, Vector3.Min(Position(r.A), Vector3.Min(Position(r.B), Position(r.C))));
                max = Vector3.Max(max, Vector3.Max(Position(r.A), Vector3.Max(Position(r.B), Position(r.C))));
            }
            chunks[ci] = new(start, end, min, max);
        }
        _nativeWideRepairChunks.AddOrUpdate(repairs, chunks);
        return chunks;
    }

    static bool NativeWideBoxTouchesSides(
        Vector3 min, Vector3 max, NativeWideWorld world, short[] matrix, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float wideHalf, float halfHeight)
    {
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = new((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z);
        return NativeWidePointsTouchSides(corners, world, matrix, near, projection, screenX, screenY, drawX, drawY,
            viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);
    }

    /// <summary>
    /// The 4:3 core part of the Wide Editor triangles marked for it. True-depth ones of
    /// a mesh the game itself draws in the core go to the ordering-table walk, at the
    /// slot RGteTransformWorlds would give them (0x800 - proj/2 - (sz0+sz1+sz2)/32).
    /// "Behind the scene" ones, and those of neighbour meshes (which the core shows only
    /// through the neighbour fill), join the core fill instead: under the whole retail
    /// image, they show only where it leaves a void. Sky triangles stay in the bands.
    /// The core part is clipped at the same 4:3 edge as the side part, from the same
    /// projection, so the two halves meet without a seam.
    /// </summary>
    static void NativeWideAddUserCore(IMemory m, NativeWideWorld world, IReadOnlyList<NativeWideRepair> repairs,
        int tie, short[] matrix, uint drawCount, int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float wideHalf, float halfHeight)
    {
        float near = projection * 0.5f + 1f;
        Span<NativeWideClipVertex> corners = stackalloc NativeWideClipVertex[3];
        var scratch = _nativeWideUserCoreScratch;
        for (int ri = 0; ri < repairs.Count; ri++)
        {
            var repair = repairs[ri];
            if (!repair.User || !repair.Core) continue;
            if (!NativeWideRepairTouchesCore(repair, world, matrix, near, projection, screenX, screenY,
                    drawX, drawY, viewCenterX, viewCenterY, coreHalf, halfHeight))
                continue;
            if (!TryNativeWideMaterial(m, world, repair.Polygon, drawCount, out PrimFlags flags,
                    out _, out _, out _, out _, out _, out _, out _))
                continue;
            if (flags.WideMode == WidePrimitiveMode.BackdropSides) continue;
            corners[0] = NativeWideRepairToCamera(m, repair.A, world, matrix);
            corners[1] = NativeWideRepairToCamera(m, repair.B, world, matrix);
            corners[2] = NativeWideRepairToCamera(m, repair.C, world, matrix);
            flags.WideMode = WidePrimitiveMode.WorldCore;
            if (repair.Behind || world.Neighbor)
            {
                int opaqueStart = _nativeWideCoreOpaque.Count, transparentStart = _nativeWideCoreTransparent.Count;
                AddNativeWideClippedTriangle(corners, projection, screenX, screenY, drawX, drawY,
                    viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight, flags, !repair.Culled,
                    _nativeWideCoreOpaque, _nativeWideCoreTransparent);
                if (repair.Behind)
                {
                    float back = NativeWideRankBack(repair, tie);
                    NativeWideBehindScenery(_nativeWideCoreOpaque, opaqueStart, back);
                    NativeWideBehindScenery(_nativeWideCoreTransparent, transparentStart, back);
                }
                continue;
            }
            scratch.Clear();
            AddNativeWideClippedTriangle(corners, projection, screenX, screenY, drawX, drawY,
                viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight, flags, !repair.Culled, scratch, scratch);
            if (scratch.Count == 0) continue;
            int sum = (int)Math.Max(corners[0].Z, near) + (int)Math.Max(corners[1].Z, near)
                + (int)Math.Max(corners[2].Z, near);
            int slot = Math.Clamp(_nativeWideOtFar - (sum >> 5), 0, Math.Max(_nativeWideOtFar, 0));
            foreach (var t in scratch)
                _nativeWideUserCore.Add(new(slot, t with { Flags = t.Flags with { WideMode = WidePrimitiveMode.CoreUser } }));
        }
        scratch.Clear();
    }

    /// <summary>
    /// The ordering table sorts by average depth, so a user triangle just behind a
    /// platform can land in a nearer slot and be painted over it (#172 spikes on the
    /// Heavy Machinery platforms). The core has no depth of its own: give it the depth
    /// (no colour) of the zone's own opaque scenery around this frame's user triangles,
    /// which then draw depth-tested against it. Neighbour meshes already write depth
    /// through the core fill. Semi-transparent faces are left out, as before.
    /// </summary>
    static void AddNativeWideUserCoreDepth(IMemory m, int drawWorldCount, uint drawCount, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float wideHalf, float halfHeight)
    {
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        foreach (ref readonly var p in CollectionsMarshal.AsSpan(_nativeWideUserCore))
        {
            var t = p.Triangle;
            x0 = Math.Min(x0, Math.Min(t.A.X, Math.Min(t.B.X, t.C.X)));
            x1 = Math.Max(x1, Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)));
            y0 = Math.Min(y0, Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)));
            y1 = Math.Max(y1, Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y)));
        }
        var worlds = _nativeWideWorldPool;
        var depth = _nativeWideUserCoreDepth;
        for (int wi = 0; wi < drawWorldCount; wi++)
        {
            var world = worlds[wi];
            if (world.Neighbor || world.Only != null || world.PolyCount == 0 || world.CameraVertices == null) continue;
            for (int pi = 0; pi < world.PolyCount; pi++)
            {
                uint poly = world.Polygons + (uint)pi * 8u;
                NativeWidePolygonVertices(FastU32(m, poly), FastU32(m, poly + 4u),
                    out int indexA, out int indexB, out int indexC);
                if (!NativeWideTouchesRect(world, indexA, indexB, indexC, near, projection,
                        drawX + screenX, drawY + screenY, x0, y0, x1, y1))
                    continue;
                if (!TryNativeWideMaterial(m, world, pi, drawCount, out PrimFlags flags, out bool noCull,
                        out short u0, out short v0, out short u1, out short v1, out short u2, out short v2))
                    continue;
                if (flags.SemiTrans || flags.WideMode == WidePrimitiveMode.BackdropSides) continue;
                int start = depth.Count;
                AddNativeWideClippedPolygon(m, world, indexA, indexB, indexC, u0, v0, u1, v1, u2, v2,
                    projection, screenX, screenY, drawX, drawY, viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight,
                    flags with { WideMode = WidePrimitiveMode.WorldCore }, noCull, depth, depth);
                for (int i = start; i < depth.Count; i++)
                    depth[i] = depth[i] with { Flags = depth[i].Flags with { WideMode = WidePrimitiveMode.CoreDepthOnly } };
            }
        }
    }

    // Does the triangle reach the screen rectangle (x0..x1, y0..y1)? Crossing the near plane counts.
    static bool NativeWideTouchesRect(NativeWideWorld world, int ia, int ib, int ic, float near,
        int projection, int originX, int originY, float x0, float y0, float x1, float y1)
    {
        var verts = world.CameraVertices!;
        if ((uint)ia >= (uint)verts.Length || (uint)ib >= (uint)verts.Length || (uint)ic >= (uint)verts.Length)
            return false;
        ref readonly var a = ref verts[ia]; ref readonly var b = ref verts[ib]; ref readonly var c = ref verts[ic];
        if (a.Z < near && b.Z < near && c.Z < near) return false;
        if (a.Z < near || b.Z < near || c.Z < near) return true;
        float ax = NativeWideScreenX(world, ia, a, projection, originX);
        float bx = NativeWideScreenX(world, ib, b, projection, originX);
        float cx = NativeWideScreenX(world, ic, c, projection, originX);
        if (Math.Max(ax, Math.Max(bx, cx)) < x0 || Math.Min(ax, Math.Min(bx, cx)) > x1) return false;
        float ay = NativeWideScreenY(world, ia, a, projection, originY);
        float by = NativeWideScreenY(world, ib, b, projection, originY);
        float cy = NativeWideScreenY(world, ic, c, projection, originY);
        return Math.Max(ay, Math.Max(by, cy)) >= y0 && Math.Min(ay, Math.Min(by, cy)) <= y1;
    }

    // NativeWideRepairTouchesSides for the 4:3 core.
    static bool NativeWideRepairTouchesCore(
        in NativeWideRepair repair, NativeWideWorld world, short[] matrix, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float halfHeight)
    {
        Span<Vector3> points = [Position(repair.A), Position(repair.B), Position(repair.C)];
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        int behind = 0;
        foreach (var p in points)
        {
            float z = MathF.Floor((matrix[6] * p.X + matrix[7] * p.Y + matrix[8] * p.Z) / 4096f) + world.Z;
            if (z < near)
            {
                behind++;
                continue;
            }
            float x = MathF.Floor((matrix[0] * p.X + matrix[1] * p.Y + matrix[2] * p.Z) / 4096f) + world.X;
            float y = MathF.Floor((matrix[3] * p.X + matrix[4] * p.Y + matrix[5] * p.Z) / 4096f) + world.Y;
            float sx = NativeWideProjectAxis(x, z, projection, drawX + screenX);
            float sy = NativeWideProjectAxis(y, z, projection, drawY + screenY);
            minX = Math.Min(minX, sx); maxX = Math.Max(maxX, sx);
            minY = Math.Min(minY, sy); maxY = Math.Max(maxY, sy);
        }
        if (behind > 0) return behind < points.Length;
        return maxX > viewCenterX - coreHalf && minX < viewCenterX + coreHalf
            && maxY >= viewCenterY - halfHeight && minY <= viewCenterY + halfHeight;
    }

    static bool NativeWideRepairTouchesSides(
        in NativeWideRepair repair, NativeWideWorld world, short[] matrix, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float wideHalf, float halfHeight)
    {
        Span<Vector3> corners = [Position(repair.A), Position(repair.B), Position(repair.C)];
        return NativeWidePointsTouchSides(corners, world, matrix, near, projection, screenX, screenY, drawX, drawY,
            viewCenterX, viewCenterY, coreHalf, wideHalf, halfHeight);
    }

    // Local points of a convex shape: false when it is wholly inside the 4:3
    // core, wholly outside the 16:9 view or wholly behind the near plane.
    static bool NativeWidePointsTouchSides(
        ReadOnlySpan<Vector3> points, NativeWideWorld world, short[] matrix, float near,
        int projection, int screenX, int screenY, int drawX, int drawY,
        float viewCenterX, float viewCenterY, float coreHalf, float wideHalf, float halfHeight)
    {
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        int behind = 0;
        // The same products as matrix[i] * p (short to float is exact), loaded once.
        float m0 = matrix[0], m1 = matrix[1], m2 = matrix[2], m3 = matrix[3], m4 = matrix[4],
            m5 = matrix[5], m6 = matrix[6], m7 = matrix[7], m8 = matrix[8];
        int ox = drawX + screenX, oy = drawY + screenY;
        foreach (ref readonly var p in points)
        {
            float z = MathF.Floor((m6 * p.X + m7 * p.Y + m8 * p.Z) / 4096f) + world.Z;
            if (z < near)
            {
                behind++;
                continue;
            }
            float x = MathF.Floor((m0 * p.X + m1 * p.Y + m2 * p.Z) / 4096f) + world.X;
            float y = MathF.Floor((m3 * p.X + m4 * p.Y + m5 * p.Z) / 4096f) + world.Y;
            float sx = NativeWideProjectAxis(x, z, projection, ox);
            float sy = NativeWideProjectAxis(y, z, projection, oy);
            minX = Math.Min(minX, sx); maxX = Math.Max(maxX, sx);
            minY = Math.Min(minY, sy); maxY = Math.Max(maxY, sy);
        }
        if (behind > 0) return behind < points.Length;
        if (maxX < viewCenterX - wideHalf || minX > viewCenterX + wideHalf) return false;
        if (minX >= viewCenterX - coreHalf && maxX <= viewCenterX + coreHalf) return false;
        return maxY >= viewCenterY - halfHeight && minY <= viewCenterY + halfHeight;
    }

    static bool NativeWideWorldTouchesSides(
        NativeWideWorld world, float near, int projection, int originX,
        float viewCenterX, float coreHalf)
    {
        var verts = world.CameraVertices;
        if (verts == null || world.VertexCount <= 0) return false;
        float left = viewCenterX - coreHalf;
        float right = viewCenterX + coreHalf;
        int n = world.VertexCount;
        if (n > verts.Length) n = verts.Length;
        for (int i = 0; i < n; i++)
        {
            ref readonly var v = ref verts[i];
            if (v.Z < near) return true;
            float x = NativeWideScreenX(world, i, v, projection, originX);
            if (x < left || x > right) return true;
        }
        return false;
    }

    static HleVertex ProjectNativeWideClipVertex(
        NativeWideClipVertex vertex,
        int projection,
        int screenX,
        int screenY,
        int drawX,
        int drawY)
    {
        float sz = Math.Min(vertex.Z, 65535f);
        return new HleVertex
        {
            X = NativeWideProjectAxis(vertex.X, vertex.Z, projection, drawX + screenX),
            Y = NativeWideProjectAxis(vertex.Y, vertex.Z, projection, drawY + screenY),
            Z = sz,
            HasGteZ = true,
            R = (byte)Math.Clamp(NativeWideRound(vertex.R), 0, 255),
            G = (byte)Math.Clamp(NativeWideRound(vertex.G), 0, 255),
            B = (byte)Math.Clamp(NativeWideRound(vertex.B), 0, 255),
            U = (short)NativeWideRound(vertex.U),
            V = (short)NativeWideRound(vertex.V),
        };
    }

    /// <summary>
    /// <c>(int)MathF.Round(v)</c> (halves to even), without Mono's slow MathF.Round:
    /// five calls per side-band vertex were ~3% of the phone's game thread.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int NativeWideRound(float v)
    {
        // Beyond 2^23 every float is already whole (also NaN / infinity).
        if (!(MathF.Abs(v) < 8388608f)) return (int)v;
        int t = (int)v;
        float d = v - t;
        if (d > 0.5f || d == 0.5f && (t & 1) != 0) return t + 1;
        if (d < -0.5f || d == -0.5f && (t & 1) != 0) return t - 1;
        return t;
    }

    static bool TryNativeWideMaterial(
        IMemory m,
        NativeWideWorld world,
        int polyIndex,
        uint drawCount,
        out PrimFlags flags,
        out bool noCull,
        out short u0,
        out short v0,
        out short u1,
        out short v1,
        out short u2,
        out short v2)
    {
        flags = default;
        noCull = false;
        u0 = v0 = u1 = v1 = u2 = v2 = 0;
        uint poly = world.Polygons + (uint)polyIndex * 8u;
        uint p0 = FastU32(m, poly);
        uint p1 = FastU32(m, poly + 4u);
        int tinf = (int)((p0 >> 8) & 0x0FFFu);
        int tpagIndex = (int)((p0 >> 5) & 7u);
        if ((uint)tinf >= (uint)world.TexinfoCount)
            return false;
        uint texinfo = world.Texinfos + (uint)tinf * 4u;
        uint colinfo = FastU32(m, texinfo);
        byte material = (byte)(colinfo >> 24);
        bool textured = (material & 0x80) != 0;
        bool semi = (material & 0x60) != 0x60;
        noCull = (material & 0x10) != 0;
        flags = new PrimFlags
        {
            Textured = textured,
            SemiTrans = semi,
            RawTexture = false,
            Gouraud = true,
            WideMode = FastU32(m, world.Header + 0x1Cu) != 0
                ? WidePrimitiveMode.BackdropSides : WidePrimitiveMode.WorldSides,
        };
        if (!textured) return true;
        // Untextured meshes may have no pages at all (the map's island 3 shading, 3g_pW).
        if ((uint)tpagIndex >= (uint)world.TpageCount) return false;

        int period = (int)((p1 >> 5) & 7u);
        int mask = (int)((p1 >> 1) & 0x0Fu);
        int phase = (int)(p0 & 0x1Fu);
        int anim = mask == 0 ? 0 : (phase + (int)(drawCount >> period)) & ((mask << 1) | 1);
        uint rgn = FastU32(m, texinfo + 4u + (uint)anim * 4u);
        // The zone stores a resolved GPU page word, not a guest pointer.
        uint tpageInfo = world.Neighbor ? world.NeighborTpages[tpagIndex]
            : FastU32(m, world.Tpages + (uint)tpagIndex * 4u);
        int colorMode = (int)((rgn >> 20) & 3u);
        int segment = (int)((rgn >> 18) & 3u);
        int baseU = (int)((rgn >> 10) & 0xF8u) >> colorMode;
        int baseV = (int)((rgn & 0x1Fu) << 2) | (int)(tpageInfo & 0x80u);
        int regionIndex = (int)(rgn >> 22);
        uint uv = NativeWideUvMapAddr + (uint)regionIndex * 8u;
        uint uv01 = FastU32(m, uv);
        ushort uv2 = (ushort)FastU32(m, uv + 4u);
        u0 = (byte)(baseU + (byte)uv01);
        v0 = (byte)(baseV + (byte)(uv01 >> 8));
        u1 = (byte)(baseU + (byte)(uv01 >> 16));
        v1 = (byte)(baseV + (byte)(uv01 >> 24));
        u2 = (byte)(baseU + (byte)uv2);
        v2 = (byte)(baseV + (byte)(uv2 >> 8));
        flags.Clut = (ushort)(((uint)material & 0x0Fu) | (rgn & 0x1FC0u) | ((tpageInfo >> 4) & 0xFFF0u));
        flags.TPage = (ushort)((colorMode << 7) | ((int)tpageInfo & 0x1C) | segment | (material & 0x60));
        return true;
    }

    // WGEO bitfields are declared in logical order but stored in reverse field
    // order on PS1. These masks mirror RGteTransformWorlds in Crash's renderer:
    // word 0 = phase/tpage/texinfo/C, word 1 = anim/period/B/A.
    static void NativeWidePolygonVertices(uint p0, uint p1, out int a, out int b, out int c)
    {
        a = (int)((p1 >> 20) & 0x0FFFu);
        b = (int)((p1 >> 8) & 0x0FFFu);
        c = (int)((p0 >> 20) & 0x0FFFu);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint FastU32(IMemory m, uint address)
    {
        var ram = _nativeWideRam;
        if (ram != null)
        {
            uint phys = address & MemoryMap.PhysicalMask;
            if (phys < MemoryMap.RamWindow)
            {
                uint off = phys & (uint)_nativeWideRamMask;
                if (off + 3u < (uint)ram.Length)
                    return Unsafe.ReadUnaligned<uint>(ref ram[(int)off]);
            }
        }
        return m.ReadU32(address);
    }

    static int NativeWideSign13(int value) => (value & 0x1000) != 0 ? value - 0x2000 : value;
    static bool NativeWideGuestPointer(uint value) => (value & 0xFFE00000u) == 0x80000000u;

    // Heavy Machinery's back wall fill also overlaps neighbouring meshes'
    // coplanar walls, which round their depth differently: it too must stay
    // behind all real scenery and only cover what nothing else does. So do
    // The Lab's wall continuations (its towers are boundary repairs and keep
    // their true depth), and Cortex Power's wall ends (its raised wall tops
    // are boundary repairs), and the Jungle Rollers, Upstream, Boulder Dash,
    // Whole Hog and Koala Kong skirts, and Toxic Waste's end room walls and
    // doorway chamfers.
    static bool NativeWideRepairsBehind(IMemory m, NativeWideWorld world) =>
        world.PolyCount > 0 && (NativeWideSunsetTemple(m, world) || NativeWideToxicEndRoom(m, world)
            || NativeWideToxicDoors(m, world) != null
            || m.ReadU32(Catalog.LevelIdAddr) is 3 or 6 or 9 or 12 or 15 or 19 or 30 or 33 or 41);

    // Toxic Waste's last mesh: the end room with the warp-out pillar (#151).
    static bool NativeWideToxicEndRoom(IMemory m, NativeWideWorld world) =>
        world.PolyCount == 2418 && world.VertexCount == 2151 && m.ReadU32(Catalog.LevelIdAddr) == 7
            && m.ReadU32(world.Header) == 8200 && (int)m.ReadU32(world.Header + 8) == -15400;

    // Cortex Power's corridors run side by side, each path's walls hiding the
    // other: drawn only from their own zone, they came and went as the camera
    // crossed into the next zone (#135). Its neighbours' repairs are drawn too.
    static bool NativeWideNeighborRepairs(IMemory m) => m.ReadU32(Catalog.LevelIdAddr) is 3;

    // Fills behind all scenery must not hide the sky: in The Lab, back wall
    // continuations run past the side walls' windows; in Cortex Power, the
    // building front of the opening camera continues past the sky band.
    static bool NativeWideFillsUnderBackdrop(IMemory m) => m.ReadU32(Catalog.LevelIdAddr) is 3 or 41;

    // N. Sanity Beach's sky ends at the horizon; below it, its bottom texel
    // row stretched downward is only haze where the island should go on
    // (#137). Where the sky is drawn (the beach), the skirts go under the sky
    // but over that haze: they replace it, never the sky above the horizon.
    static bool NativeWideBeachSky(IMemory m, NativeWideWorld[] worlds, int worldCount)
    {
        if (m.ReadU32(Catalog.LevelIdAddr) != 9) return false;
        for (int wi = 0; wi < worldCount; wi++)
            if (worlds[wi].PolyCount > 0 && FastU32(m, worlds[wi].Header + 0x1Cu) != 0) return true;
        return false;
    }

    static bool NativeWideBeachHaze(IMemory m, NativeWideWorld world, NativeWideRepair repair) =>
        FastU32(m, world.Header + 0x1Cu) != 0 && (repair.A.Y == NativeWideBeachHazeY
            || repair.B.Y == NativeWideBeachHazeY || repair.C.Y == NativeWideBeachHazeY);

    // GpuUpdate clears the 4:3 frame with two fills when display flag 0x2000
    // is set (and 0x80000 is not): its top rows, the zone's fill height, in
    // the current fill colour, the rest in the zone's lower colour. The side
    // bands are cleared to black; the upper fill is added here, and the lower
    // one too when <paramref name="lower"/> is set (Tawna rounds' sky strip).
    const uint NativeWideFillColorAddr = 0x80057968u;

    static (uint Color, int Rows, uint? Lower)? NativeWideSkyFillOf(IMemory m, uint zone, bool lower)
    {
        uint flags = m.ReadU32(DisplayFlagsAddr);
        if ((flags & 0x80000u) != 0 || (flags & 0x2000u) == 0) return null;
        int rows = (int)m.ReadU32(zone + 0x2E0u);
        if (rows is <= 0 or > 512) return null;
        // The game's fill reaches the GPU as 15-bit colour (5 bits per channel,
        // FillRect): the bands must use the same, or the island map's sea showed
        // 55,80,117 beside the core's 49,82,115 (#221).
        static uint Ch(uint v) => (uint)Math.Round((v >> 3) * 255 / 31.0);
        static uint Rgb(IMemory m, uint at) => Ch(m.ReadU8(at)) | Ch(m.ReadU8(at + 1)) << 8 | Ch(m.ReadU8(at + 2)) << 16;
        return (Rgb(m, NativeWideFillColorAddr), rows, lower ? Rgb(m, zone + 0x310u) : (uint?)null);
    }

    static void NativeWideMoveRange(List<NativeWideTriangle> from, int start, List<NativeWideTriangle> to)
    {
        to.AddRange(CollectionsMarshal.AsSpan(from)[start..]);
        from.RemoveRange(start, from.Count - start);
    }

    static float[] _nativeWideSortKeys = new float[256];
    static int[] _nativeWideSortOrder = new int[256];
    static NativeWideTriangle[] _nativeWideSortScratch = new NativeWideTriangle[256];
    static readonly Comparer<float> NativeWideFarFirst = Comparer<float>.Create(static (a, b) => b.CompareTo(a));

    /// <summary>
    /// Same order as <c>list.Sort((a, b) => b.Depth.CompareTo(a.Depth))</c>, ties
    /// included (the keyed overload runs the same introsort), but the sort moves
    /// depths and indices instead of whole triangles; each triangle moves once.
    /// </summary>
    static void NativeWideSortFarFirst(List<NativeWideTriangle> list)
    {
        int n = list.Count;
        if (n < 2) return;
        if (_nativeWideSortKeys.Length < n)
        {
            int size = Math.Max(n, _nativeWideSortKeys.Length * 2);
            _nativeWideSortKeys = new float[size];
            _nativeWideSortOrder = new int[size];
            _nativeWideSortScratch = new NativeWideTriangle[size];
        }
        var span = CollectionsMarshal.AsSpan(list);
        var keys = _nativeWideSortKeys;
        var order = _nativeWideSortOrder;
        for (int i = 0; i < n; i++)
        {
            keys[i] = span[i].Depth;
            order[i] = i;
        }
        Array.Sort(keys, order, 0, n, NativeWideFarFirst);
        var scratch = _nativeWideSortScratch.AsSpan(0, n);
        span.CopyTo(scratch);
        for (int i = 0; i < n; i++)
            span[i] = scratch[order[i]];
    }

    static bool NativeWideLevelSupported(uint level) => level is not (25 or 45);
}
