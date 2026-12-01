using System.Buffers.Binary;
using System.Numerics;
using RecompOne.Runtime.Catalogs;

namespace RecompOne.Runtime.Hle;

/// <summary>
/// GPU side of HD texture replacement: atlas pages that hold decoded replacement
/// images. Implemented by the OpenGL and Vulkan HLE backends.
/// </summary>
public interface IHdTextureAtlas
{
    /// <summary>Edge of one square atlas page in texels; 0 = HD textures unsupported.</summary>
    int HdAtlasSize { get; }

    /// <summary>Most pages the backend may allocate (64 MB each at 4096).</summary>
    int HdAtlasMaxPages { get; }

    /// <summary>Upload RGBA8 texels (R in the low byte). Creates the page on first use.</summary>
    void HdAtlasUpload(int page, int x, int y, int w, int h, ReadOnlySpan<uint> rgba);

    /// <summary>The page is about to be reused: draw anything pending that samples it.</summary>
    void HdAtlasWillReset(int page);
}

/// <summary>Where a replaced primitive samples: atlas texel = Off + uv * Scale (PS1 texel units).</summary>
public readonly struct HdHit
{
    public readonly int Page;
    public readonly float OffU, OffV, ScaleU, ScaleV;

    public HdHit(int page, float offU, float offV, float scaleU, float scaleV)
    {
        Page = page; OffU = offU; OffV = offV; ScaleU = scaleU; ScaleV = scaleV;
    }

    public float U(float u) => OffU + u * ScaleU;
    public float V(float v) => OffV + v * ScaleV;
}

/// <summary>
/// Draw-time texture identity, dump and HD replacement (docs/MODDING.md, "HD textures").
/// <para>
/// A texture is what one textured primitive samples: its texture page, colour depth,
/// CLUT and the UV rectangle the primitive covers. Its name hashes the decoded texel
/// indices and, separately, the palette, so it does not depend on where the game put
/// the page or the CLUT in VRAM. Name: <c>&lt;tex16&gt;-&lt;pal8&gt;</c> (4/8-bit) or
/// <c>&lt;tex16&gt;</c> (15-bit). A replacement named <c>&lt;tex16&gt;.png</c> matches every palette.
/// </para>
/// <para>
/// Off (no pack, no dump) costs one static bool test per primitive. All state below is
/// touched only by the GPU thread, except the pack registry (swapped under a lock)
/// and the background decode / dump workers.
/// </para>
/// </summary>
public static class HdTextures
{
    /// <summary>True while a pack or the dump needs draw-time identity. Read per primitive.</summary>
    public static bool Active { get; private set; }

    static bool _dumpEnabled;
    static bool _replaceEnabled = true;

    /// <summary>Write each newly seen texture to <c>dumps/textures/&lt;game&gt;/</c>.</summary>
    public static bool DumpEnabled
    {
        get => _dumpEnabled;
        set { _dumpEnabled = value; Refresh(); }
    }

    /// <summary>Master switch for HD packs (Dev Menu); packs still need an active mod.</summary>
    public static bool ReplaceEnabled
    {
        get => _replaceEnabled;
        set { _replaceEnabled = value; Refresh(); }
    }

    public static int PackCount => _registry.Count;
    public static int DumpedCount => _dumpedCount;
    public static int ReplacedThisSession => _replacedNames;

    public static string DumpDir => Path.Combine(AppPaths.Root, "dumps", "textures",
        Host.GameRegion.IsPal ? "SCES-00344" : "SCUS-94900");

    /// <summary>Read the settings (settings.json DumpTextures / HdTextures).</summary>
    public static void ApplyConfig()
    {
        var g = Config.ConfigManager.Game;
        _dumpEnabled = g.DumpTextures;
        _replaceEnabled = g.HdTextures;
        Refresh();
    }

    static void Refresh()
    {
        bool on = _dumpEnabled || (_replaceEnabled && _registry.Count > 0);
        if (on && !Active) _shadowValid = false; // re-read VRAM before the next lookup
        Active = on;
    }

    // ---------------------------------------------------------------- VRAM shadow

    const int VW = VramShadow.Width, VH = VramShadow.Height;
    const int BlockShift = 4; // 16x16 halfword blocks
    const int BlocksX = VW >> BlockShift, BlocksY = VH >> BlockShift;

    static readonly ushort[] _shadow = new ushort[VW * VH];
    static bool _shadowValid;
    static readonly uint[] _blockStamp = new uint[BlocksX * BlocksY];
    static readonly bool[] _blockGpu = new bool[BlocksX * BlocksY];
    static uint _gen = 1;

    static bool Clip(ref int x, ref int y, ref int w, ref int h)
    {
        if (x < 0) { w += x; x = 0; }
        if (y < 0) { h += y; y = 0; }
        w = Math.Min(w, VW - x); h = Math.Min(h, VH - y);
        return w > 0 && h > 0;
    }

    static void Stamp(int x, int y, int w, int h, bool gpu)
    {
        _gen++;
        StampPages(x, y, w, h);
        int bx0 = x >> BlockShift, by0 = y >> BlockShift;
        int bx1 = (x + w - 1) >> BlockShift, by1 = (y + h - 1) >> BlockShift;
        for (int by = by0; by <= by1; by++)
        for (int bx = bx0; bx <= bx1; bx++)
        {
            int b = by * BlocksX + bx;
            _blockStamp[b] = _gen;
            if (gpu) { _blockGpu[b] = true; continue; }
            // A CPU write makes the block known again only where it covers it whole.
            bool whole = x <= bx << BlockShift && x + w >= (bx + 1) << BlockShift
                && y <= by << BlockShift && y + h >= (by + 1) << BlockShift;
            if (whole) _blockGpu[b] = false;
        }
    }

    /// <summary>LoadImage / save-state tile reached VRAM.</summary>
    public static void NoteWrite(int x, int y, int w, int h, ReadOnlySpan<ushort> px)
    {
        if (!_shadowValid) return;
        int srcW = w, ox = x, oy = y;
        if (!Clip(ref x, ref y, ref w, ref h) || px.Length < srcW * (h + (y - oy))) return;
        for (int row = 0; row < h; row++)
            px.Slice((row + y - oy) * srcW + (x - ox), w).CopyTo(_shadow.AsSpan((y + row) * VW + x, w));
        Stamp(x, y, w, h, false);
    }

    public static void NoteFill(int x, int y, int w, int h, ushort color)
    {
        if (!_shadowValid || !Clip(ref x, ref y, ref w, ref h)) return;
        for (int row = 0; row < h; row++)
            _shadow.AsSpan((y + row) * VW + x, w).Fill(color);
        Stamp(x, y, w, h, false);
    }

    public static void NoteCopy(int sx, int sy, int dx, int dy, int w, int h)
    {
        if (!_shadowValid) return;
        int ox = dx, oy = dy;
        if (!Clip(ref dx, ref dy, ref w, ref h)) return;
        sx += dx - ox; sy += dy - oy;
        if (sx < 0 || sy < 0 || sx + w > VW || sy + h > VH) { NoteGpuWrite(dx, dy, w, h); return; }
        bool srcGpu = AnyGpu(sx, sy, w, h);
        var tmp = new ushort[w];
        if (dy > sy)
            for (int row = h - 1; row >= 0; row--) CopyRow(row);
        else
            for (int row = 0; row < h; row++) CopyRow(row);
        Stamp(dx, dy, w, h, srcGpu);

        void CopyRow(int row)
        {
            _shadow.AsSpan((sy + row) * VW + sx, w).CopyTo(tmp);
            tmp.CopyTo(_shadow.AsSpan((dy + row) * VW + dx, w));
        }
    }

    /// <summary>The GPU drew into VRAM (or wrote a display target back): the shadow is stale there.</summary>
    public static void NoteGpuWrite(int x, int y, int w, int h)
    {
        if (!_shadowValid || !Clip(ref x, ref y, ref w, ref h)) return;
        Stamp(x, y, w, h, true);
    }

    static bool AnyGpu(int x, int y, int w, int h)
    {
        int bx0 = x >> BlockShift, by0 = y >> BlockShift;
        int bx1 = (x + w - 1) >> BlockShift, by1 = (y + h - 1) >> BlockShift;
        for (int by = by0; by <= by1; by++)
        for (int bx = bx0; bx <= bx1; bx++)
            if (_blockGpu[by * BlocksX + bx]) return true;
        return false;
    }

    static uint MaxStamp(int x, int y, int w, int h)
    {
        uint m = 0;
        int bx0 = x >> BlockShift, by0 = y >> BlockShift;
        int bx1 = (x + w - 1) >> BlockShift, by1 = (y + h - 1) >> BlockShift;
        for (int by = by0; by <= by1; by++)
        for (int bx = bx0; bx <= bx1; bx++)
            m = Math.Max(m, _blockStamp[by * BlocksX + bx]);
        return m;
    }

    static void EnsureShadow()
    {
        if (_shadowValid) return;
        var be = GpuHle.Backend;
        if (be == null) return;
        // One read of the whole VRAM when a pack or the dump turns on mid-game.
        be.ReadVram(0, 0, VW, VH, _shadow);
        Array.Clear(_blockGpu);
        _gen++;
        Array.Fill(_blockStamp, _gen);
        Array.Fill(_pageStamp, _gen);
        _cache.Clear();
        _cells.Clear();
        _shadowValid = true;
    }

    // ---------------------------------------------------------------- lookup
    //
    // Unit of replacement: an aligned square cell of the texture page, 16, 32, 64,
    // 128 or 256 texels wide (a quadtree over the page). Crash maps one texture
    // region with many primitives whose UV boxes are any part of it (the intro's
    // sea is hundreds of thin slivers of one 64x64 region), so the UV box of a
    // single primitive is not a stable identity. A draw is named by the smallest
    // cell that contains its UV box; replacement lookup walks up from that cell to
    // the whole page, so one HD image of a 64x64 cell serves every sliver inside it.

    const int MinCellLog2 = 4, MaxCellLog2 = 8;

    sealed class Entry
    {
        public uint Gen;
        public bool Skip;          // volatile (GPU-drawn) or unusable
        public HdSource? Source;
        public int CellU, CellV, CellSize;
    }

    sealed class Cell
    {
        public uint Gen;
        public bool Skip;
        public string Name = "", TexName = "";
        public bool Offered;
    }

    // Write stamp per texture page footprint: [page 0..31, texels per halfword class 0..2].
    static readonly uint[] _pageStamp = new uint[32 * 3];

    static void StampPages(int x, int y, int w, int h)
    {
        for (int p = 0; p < 32; p++)
        {
            int px = (p & 0xF) * 64, py = (p >> 4) * 256;
            if (y >= py + 256 || y + h <= py) continue;
            for (int c = 0; c < 3; c++)
            {
                int pw = 256 >> (2 - c); // 64, 128, 256 halfwords
                if (x < px + pw && x + w > px) _pageStamp[p * 3 + c] = _gen;
            }
        }
    }

    static readonly Dictionary<ulong, Entry> _cache = new();
    static readonly Dictionary<ulong, Cell> _cells = new();
    static int _registryVersionSeen = -1;
    static byte[] _scratch = new byte[256 * 256 * 2];

    /// <summary>Resolve a textured triangle. False = draw it from VRAM as usual.</summary>
    public static bool TryResolveTri(IHdTextureAtlas atlas, in HleVertex a, in HleVertex b, in HleVertex c,
        in PrimFlags f, bool texWindow, out HdHit hit)
    {
        hit = default;
        if (texWindow) return false;
        int u0 = Math.Min(a.U, Math.Min(b.U, c.U)), u1 = Math.Max(a.U, Math.Max(b.U, c.U));
        int v0 = Math.Min(a.V, Math.Min(b.V, c.V)), v1 = Math.Max(a.V, Math.Max(b.V, c.V));
        return TryResolve(atlas, f.TPage, f.Clut, u0, v0, u1, v1, out hit);
    }

    /// <summary>Resolve a textured sprite (UV rectangle U..U+W-1).</summary>
    public static bool TryResolveRect(IHdTextureAtlas atlas, in HleRect r, in PrimFlags f, bool texWindow, out HdHit hit)
    {
        hit = default;
        if (texWindow || r.W <= 0 || r.H <= 0) return false;
        return TryResolve(atlas, f.TPage, f.Clut, r.U, r.V, r.U + r.W - 1, r.V + r.H - 1, out hit);
    }

    static bool TryResolve(IHdTextureAtlas atlas, ushort tpage, ushort clut, int u0, int v0, int u1, int v1, out HdHit hit)
    {
        hit = default;
        if ((u0 | v0) < 0 || u1 > 255 || v1 > 255 || atlas.HdAtlasSize <= 0) return false;
        EnsureShadow();
        if (!_shadowValid) return false;
        if (_registryVersionSeen != _registryVersion)
        {
            // Pack changed (hot reload): forget names, placements and the atlas.
            _registryVersionSeen = _registryVersion;
            _cache.Clear();
            _cells.Clear();
            ResetAtlas(atlas);
        }

        int mode = (tpage >> 7) & 3;
        if (mode == 3) mode = 2;
        int shift = 2 - mode; // log2 texels per halfword: 4, 2, 1
        int pageX = (tpage & 0xF) * 64, pageY = ((tpage >> 4) & 1) * 256;
        if (pageX + (256 >> shift) > VW) return false;
        int clutN = mode == 0 ? 16 : mode == 1 ? 256 : 0;
        int cx = (clut & 0x3F) * 16, cy = (clut >> 6) & 0x1FF;
        if (clutN > 0 && cx + clutN > VW) return false;

        uint stamp = _pageStamp[(tpage & 0x1F) * 3 + mode];
        if (clutN > 0) stamp = Math.Max(stamp, MaxStamp(cx, cy, clutN, 1));

        ulong key = (ulong)(uint)(tpage & 0x1FF) | ((ulong)(uint)(clutN > 0 ? clut & 0x7FFF : 0) << 9)
            | ((ulong)(uint)u0 << 24) | ((ulong)(uint)v0 << 32) | ((ulong)(uint)u1 << 40) | ((ulong)(uint)v1 << 48);
        if (!_cache.TryGetValue(key, out var e) || e.Gen < stamp)
        {
            if (_cache.Count > 65536) _cache.Clear();
            e = Build(mode, shift, pageX, pageY, u0, v0, u1, v1, cx, cy, clutN, tpage, clut, stamp);
            e.Gen = _gen;
            _cache[key] = e;
        }
        if (e.Skip || e.Source == null || !_replaceEnabled) return false;
        return Place(atlas, e.Source, e.CellU, e.CellV, e.CellSize, out hit);
    }

    static Entry Build(int mode, int shift, int pageX, int pageY, int u0, int v0, int u1, int v1,
        int cx, int cy, int clutN, ushort tpage, ushort clut, uint stamp)
    {
        var e = new Entry();
        var palette = clutN > 0 ? _shadow.AsSpan(cy * VW + cx, clutN) : ReadOnlySpan<ushort>.Empty;
        if (clutN > 0 && AnyGpu(cx, cy, clutN, 1)) { e.Skip = true; return e; }

        var reg = _registry;
        bool lookup = _replaceEnabled && reg.Count > 0;
        Cell? first = null;
        for (int lg = MinCellLog2; lg <= MaxCellLog2; lg++)
        {
            int s = 1 << lg;
            int cu = u0 & ~(s - 1), cv = v0 & ~(s - 1);
            if (cu + s <= u1 || cv + s <= v1) continue; // the UV box crosses this cell size's grid
            var cell = GetCell(mode, shift, pageX, pageY, cu, cv, lg, cx, cy, clutN, tpage, clut, palette, stamp);
            if (cell.Skip) { e.Skip = true; return e; }
            first ??= cell;
            if (!lookup) break;
            if (reg.TryGetValue(cell.Name, out var src) || (clutN > 0 && reg.TryGetValue(cell.TexName, out src)))
            {
                e.Source = src;
                e.CellU = cu; e.CellV = cv; e.CellSize = s;
                if (src.NoteFirstUse()) Interlocked.Increment(ref _replacedNames);
                return e;
            }
        }

        if (_dumpEnabled && first != null && !first.Offered)
        {
            first.Offered = true;
            OfferDump(first, mode, pageX, pageY, u0, v0, u1, v1, palette, tpage, clut);
        }
        return e;
    }

    static Cell GetCell(int mode, int shift, int pageX, int pageY, int cu, int cv, int lg,
        int cx, int cy, int clutN, ushort tpage, ushort clut, ReadOnlySpan<ushort> palette, uint stamp)
    {
        ulong key = (ulong)(uint)(tpage & 0x1FF) | ((ulong)(uint)(clutN > 0 ? clut & 0x7FFF : 0) << 9)
            | ((ulong)(uint)cu << 24) | ((ulong)(uint)cv << 32) | ((ulong)(uint)lg << 40);
        if (_cells.TryGetValue(key, out var cell) && cell.Gen >= stamp) return cell;
        if (_cells.Count > 65536) _cells.Clear();

        int s = 1 << lg;
        cell = new Cell { Gen = _gen };
        _cells[key] = cell;
        int hx0 = pageX + (cu >> shift), hx1 = pageX + ((cu + s - 1) >> shift);
        int hy0 = pageY + cv, hy1 = pageY + cv + s - 1;
        if (AnyGpu(hx0, hy0, hx1 - hx0 + 1, s) || OverlapsDisplay(hx0, hy0, hx1, hy1))
        {
            cell.Skip = true; // drawn by the GPU (framebuffer effects), not art
            return cell;
        }

        var texels = DecodeTexels(mode, pageX, pageY, cu, cv, s, s);
        ulong texHash = HdTextureHash.Texels(texels, mode, s, s);
        cell.TexName = texHash.ToString("x16");
        cell.Name = clutN > 0 ? $"{cell.TexName}-{HdTextureHash.Palette(palette, texels):x8}" : cell.TexName;
        return cell;
    }

    /// <summary>Texel indices (4/8-bit) or raw 15-bit words of a page rectangle, from the VRAM copy.</summary>
    static Span<byte> DecodeTexels(int mode, int pageX, int pageY, int u0, int v0, int w, int h)
    {
        int need = w * h * (mode == 2 ? 2 : 1);
        if (_scratch.Length < need) _scratch = new byte[need];
        var texels = _scratch.AsSpan(0, need);
        for (int y = 0; y < h; y++)
        {
            int row = (pageY + v0 + y) * VW + pageX;
            for (int x = 0; x < w; x++)
            {
                int u = u0 + x;
                if (mode == 0)
                    texels[y * w + x] = (byte)((_shadow[row + (u >> 2)] >> ((u & 3) << 2)) & 0xF);
                else if (mode == 1)
                    texels[y * w + x] = (byte)((_shadow[row + (u >> 1)] >> ((u & 1) << 3)) & 0xFF);
                else
                    BinaryPrimitives.WriteUInt16LittleEndian(texels[((y * w + x) * 2)..], _shadow[row + u]);
            }
        }
        return texels;
    }

    static void OfferDump(Cell cell, int mode, int pageX, int pageY, int u0, int v0, int u1, int v1,
        ReadOnlySpan<ushort> palette, ushort tpage, ushort clut)
    {
        int s = 0, cu = 0, cv = 0;
        for (int lg = MinCellLog2; lg <= MaxCellLog2; lg++)
        {
            s = 1 << lg; cu = u0 & ~(s - 1); cv = v0 & ~(s - 1);
            if (cu + s > u1 && cv + s > v1) break;
        }
        var texels = DecodeTexels(mode, pageX, pageY, cu, cv, s, s);
        HdTextureDump.Offer(cell.Name, texels, palette, mode, s, s, tpage, clut, cu, cv);
    }

    static bool OverlapsDisplay(int x0, int y0, int x1, int y1)
    {
        for (int i = 0; i < GpuHle.RectCount; i++)
        {
            var r = GpuHle.GetRect(i);
            if (!r.Valid) continue;
            if (x0 < r.X + r.W && r.X <= x1 && y0 < r.Y + r.H && r.Y <= y1) return true;
        }
        return false;
    }


    // ---------------------------------------------------------------- atlas

    const int Gutter = 2;

    sealed class AtlasPage
    {
        public int Gen = 1, ShelfY, ShelfH, CursorX;
        public long LastUse;
        public void Reset() { Gen++; ShelfY = ShelfH = CursorX = 0; }
    }

    static AtlasPage[] _pages = [];
    static long _useTick;
    static bool _warnedFull;

    /// <summary>The backend went away (renderer switch, restart): forget its atlas and the VRAM copy.</summary>
    public static void ResetGpu()
    {
        _pages = [];
        _cache.Clear();
        _cells.Clear();
        _shadowValid = false;
    }

    static void ResetAtlas(IHdTextureAtlas atlas)
    {
        for (int i = 0; i < _pages.Length; i++)
        {
            atlas.HdAtlasWillReset(i);
            _pages[i].Reset();
        }
    }

    static bool Place(IHdTextureAtlas atlas, HdSource src, int u0, int v0, int cellSize, out HdHit hit)
    {
        hit = default;
        if (!src.TryGetImage(out var rgba, out int iw, out int ih)) return false;

        int size = atlas.HdAtlasSize;
        if (src.Page < 0 || src.Page >= _pages.Length || src.PageGen != _pages[src.Page].Gen)
        {
            if (!Allocate(atlas, src, iw, ih, size)) return false;
            UploadPadded(atlas, src, rgba, iw, ih);
        }

        var page = _pages[src.Page];
        page.LastUse = ++_useTick;
        float su = (float)iw / cellSize, sv = (float)ih / cellSize;
        hit = new HdHit(src.Page, src.X + Gutter - u0 * su, src.Y + Gutter - v0 * sv, su, sv);
        return true;
    }

    static bool Allocate(IHdTextureAtlas atlas, HdSource src, int iw, int ih, int size)
    {
        int w = iw + 2 * Gutter, h = ih + 2 * Gutter;
        if (w > size || h > size)
        {
            src.MarkFailed($"{iw}x{ih} is larger than the {size - 2 * Gutter} px atlas page");
            return false;
        }
        for (int i = 0; i < _pages.Length; i++)
            if (TryShelf(_pages[i], i, src, w, h, size)) return true;

        if (_pages.Length < Math.Max(1, atlas.HdAtlasMaxPages))
        {
            Array.Resize(ref _pages, _pages.Length + 1);
            _pages[^1] = new AtlasPage();
            return TryShelf(_pages[^1], _pages.Length - 1, src, w, h, size);
        }

        // Every page full: reuse the least recently sampled one.
        int lru = 0;
        for (int i = 1; i < _pages.Length; i++)
            if (_pages[i].LastUse < _pages[lru].LastUse) lru = i;
        if (!_warnedFull)
        {
            _warnedFull = true;
            Console.WriteLine($"[HdTextures] atlas full ({_pages.Length} page(s) of {size}px): recycling pages");
        }
        atlas.HdAtlasWillReset(lru);
        _pages[lru].Reset();
        return TryShelf(_pages[lru], lru, src, w, h, size);
    }

    static bool TryShelf(AtlasPage p, int index, HdSource src, int w, int h, int size)
    {
        if (p.CursorX + w > size)
        {
            p.ShelfY += p.ShelfH;
            p.ShelfH = 0;
            p.CursorX = 0;
        }
        if (p.ShelfY + h > size) return false;
        src.Page = index;
        src.PageGen = p.Gen;
        src.X = p.CursorX;
        src.Y = p.ShelfY;
        p.CursorX += w;
        p.ShelfH = Math.Max(p.ShelfH, h);
        return true;
    }

    static uint[] _upload = [];

    static void UploadPadded(IHdTextureAtlas atlas, HdSource src, uint[] rgba, int iw, int ih)
    {
        int w = iw + 2 * Gutter, h = ih + 2 * Gutter;
        if (_upload.Length < w * h) _upload = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp(y - Gutter, 0, ih - 1);
            for (int x = 0; x < w; x++)
                _upload[y * w + x] = rgba[sy * iw + Math.Clamp(x - Gutter, 0, iw - 1)];
        }
        atlas.HdAtlasUpload(src.Page, src.X, src.Y, w, h, _upload.AsSpan(0, w * h));
    }

    // ---------------------------------------------------------------- pack registry

    static volatile Dictionary<string, HdSource> _registry = new(StringComparer.OrdinalIgnoreCase);
    static volatile int _registryVersion;
    static int _replacedNames;
    static int _dumpedCount;
    static readonly object RegistryGate = new();

    internal static void NoteDumped() => Interlocked.Increment(ref _dumpedCount);

    /// <summary>Replace the whole pack registry (mod load / hot reload). First mod wins per name.</summary>
    public static void SetPacks(Dictionary<string, HdSource> sources)
    {
        lock (RegistryGate)
        {
            _registry = sources;
            _registryVersion++;
            _replacedNames = 0;
            Refresh();
        }
    }

    public static void ClearPacks() => SetPacks(new Dictionary<string, HdSource>(StringComparer.OrdinalIgnoreCase));
}

/// <summary>One replacement PNG of an HD pack, decoded lazily on a background thread.</summary>
public sealed class HdSource
{
    public string Name { get; }
    public string ModId { get; }
    public string Display { get; }
    readonly Func<byte[]?> _read;

    // 0 = not requested, 1 = decoding, 2 = ready, 3 = failed
    volatile int _state;
    uint[]? _rgba;
    int _w, _h;
    int _used;

    // Atlas placement (GPU thread only).
    internal int Page = -1, PageGen, X, Y;

    public HdSource(string name, string modId, string display, Func<byte[]?> read)
    {
        Name = name; ModId = modId; Display = display; _read = read;
    }

    internal bool NoteFirstUse() => Interlocked.Exchange(ref _used, 1) == 0;

    internal void MarkFailed(string why)
    {
        if (_state == 3) return;
        _state = 3;
        _rgba = null;
        Console.Error.WriteLine($"[HdTextures] {Display}: {why}, not used");
    }

    /// <summary>Decoded image, or false while it decodes (the original draws meanwhile).</summary>
    internal bool TryGetImage(out uint[] rgba, out int w, out int h)
    {
        rgba = null!; w = h = 0;
        int s = _state;
        if (s == 2)
        {
            rgba = _rgba!; w = _w; h = _h;
            return true;
        }
        if (s == 0 && Interlocked.CompareExchange(ref _state, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static self => self.Decode(), this, preferLocal: false);
        return false;
    }

    void Decode()
    {
        try
        {
            var bytes = _read();
            if (bytes == null) { MarkFailed("unreadable"); return; }
            var img = StbImageSharp.ImageResult.FromMemory(bytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            if (img.Width <= 0 || img.Height <= 0) { MarkFailed("empty image"); return; }
            var rgba = new uint[img.Width * img.Height];
            Buffer.BlockCopy(img.Data, 0, rgba, 0, rgba.Length * 4);
            if (!BitConverter.IsLittleEndian)
                for (int i = 0; i < rgba.Length; i++) rgba[i] = BinaryPrimitives.ReverseEndianness(rgba[i]);
            _rgba = rgba; _w = img.Width; _h = img.Height;
            _state = 2;
        }
        catch (Exception ex)
        {
            MarkFailed($"decode failed ({ex.Message})");
        }
    }
}

/// <summary>Stable 64-bit content hash for texture names (XXH64-style single lane; never change it).</summary>
public static class HdTextureHash
{
    const ulong P1 = 0x9E3779B185EBCA87UL, P2 = 0xC2B2AE3D27D4EB4FUL, P3 = 0x165667B19E3779F9UL;

    public static ulong Texels(ReadOnlySpan<byte> texels, int mode, int w, int h)
        => Hash(texels, ((ulong)mode << 32) ^ ((ulong)w << 16) ^ (ulong)h);

    /// <summary>
    /// Hash of the CLUT entries the texels use (index and colour). Entries no texel
    /// uses are left out: an 8-bit CLUT often runs into VRAM the game never wrote.
    /// </summary>
    public static uint Palette(ReadOnlySpan<ushort> clut, ReadOnlySpan<byte> indices)
    {
        Span<bool> used = stackalloc bool[256];
        foreach (var i in indices) used[i] = true;
        Span<byte> b = stackalloc byte[256 * 3];
        int n = 0;
        for (int i = 0; i < clut.Length; i++)
        {
            if (!used[i]) continue;
            b[n++] = (byte)i;
            BinaryPrimitives.WriteUInt16LittleEndian(b[n..], clut[i]);
            n += 2;
        }
        ulong x = Hash(b[..n], 0x50414C);
        return (uint)(x ^ (x >> 32));
    }

    public static ulong Hash(ReadOnlySpan<byte> data, ulong seed)
    {
        ulong h = seed + P3 + (ulong)data.Length * P1;
        int i = 0;
        for (; i + 8 <= data.Length; i += 8)
        {
            ulong k = BinaryPrimitives.ReadUInt64LittleEndian(data[i..]);
            k *= P2; k = BitOperations.RotateLeft(k, 31); k *= P1;
            h ^= k;
            h = BitOperations.RotateLeft(h, 27) * P1 + 0x85EBCA77C2B2AE63UL;
        }
        if (i < data.Length)
        {
            ulong k = 0;
            for (int j = data.Length - 1; j >= i; j--) k = (k << 8) | data[j];
            k *= P2; k = BitOperations.RotateLeft(k, 31); k *= P1;
            h ^= k;
            h = BitOperations.RotateLeft(h, 27) * P1 + 0x85EBCA77C2B2AE63UL;
        }
        h ^= h >> 33; h *= P2;
        h ^= h >> 29; h *= P3;
        h ^= h >> 32;
        return h;
    }
}
