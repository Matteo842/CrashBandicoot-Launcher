using RecompOne.Runtime.Hle;

namespace RecompOne.Runtime;

public sealed partial class Gpu
{
    static bool HleOn => GpuHle.Active && GpuHle.Backend is { Ready: true };

    public int DrawOffsetX => _drawOffsetX;
    public int DrawOffsetY => _drawOffsetY;
    public HleDrawEnv CurrentHleDrawEnv => CurEnv();

    int CurTPage() => ((_texPageX / 64) & 0xf) | (((_texPageY / 256) & 1) << 4)
                    | ((_blendMode & 3) << 5) | ((_texDepth & 3) << 7);

    HleDrawEnv CurEnv() => new()
    {
        ClipX0 = _drawAreaLeft, ClipY0 = _drawAreaTop, ClipX1 = _drawAreaRight, ClipY1 = _drawAreaBottom,
        TwMaskX = _texWinMaskX, TwMaskY = _texWinMaskY, TwOffX = _texWinOffX, TwOffY = _texWinOffY,
        SetMask = _setMask, CheckMask = _checkMask, Dither = _dither,
    };

    static HleVertex HV(in Vert v, bool useSubpixel, bool useZ) => new()
    {
        X = useSubpixel ? v.Fx : v.X,
        Y = useSubpixel ? v.Fy : v.Y,
        Z = useZ ? v.GteZ : 0f,
        HasGteZ = useZ,
        R = (byte)v.R, G = (byte)v.G, B = (byte)v.B, U = (short)v.U, V = (short)v.V,
    };

    PrimFlags PrimOf(bool tex, bool semi, bool raw, int clut, bool gouraud = false) => new()
    {
        Textured = tex, SemiTrans = semi, RawTexture = raw, Gouraud = gouraud,
        TPage = (ushort)CurTPage(), Clut = (ushort)clut,
        WideMode = GpuHle.NativeWideRendererActive && GpuHle.CurrentPrimitiveKind == GpuHle.PrimitiveKind.World
            ? WidePrimitiveMode.CoreOnly
            : WidePrimitiveMode.Default,
    };

    void HleTri(in Vert a, in Vert b, in Vert c, bool tex, bool gouraud, bool semi, bool raw, int clut)
    {
        int spanX = Math.Max(a.X, Math.Max(b.X, c.X)) - Math.Min(a.X, Math.Min(b.X, c.X));
        int spanY = Math.Max(a.Y, Math.Max(b.Y, c.Y)) - Math.Min(a.Y, Math.Min(b.Y, c.Y));
        if (spanX > 1023 || spanY > 511) return;

        // All-or-nothing: mixed int/float verts warp UVs every frame (texture flicker).
        bool sub = a.Subpixel && b.Subpixel && c.Subpixel;
        if (!sub && GpuHle.DejitterDebug && GpuHle.DejitterActive)
        {
            // Dev view: magenta marks triangles left on the integer grid (still jittering).
            Vert ta = a, tb = b, tc = c;
            ta.R = tb.R = tc.R = 255;
            ta.G = tb.G = tc.G = 0;
            ta.B = tb.B = tc.B = 255;
            HleTriCore(ta, tb, tc, tex, gouraud, semi, false, clut, sub);
            return;
        }
        HleTriCore(a, b, c, tex, gouraud, semi, raw, clut, sub);
    }

    void HleTriCore(in Vert a, in Vert b, in Vert c, bool tex, bool gouraud, bool semi, bool raw, int clut, bool sub)
    {
        bool depth = GpuHle.NativeWideRendererActive && a.HasGteZ && b.HasGteZ && c.HasGteZ;
        var flags = PrimOf(tex, semi, raw, clut, gouraud);
        var be = GpuHle.Backend!;
        be.SetDrawEnv(CurEnv());
        if (GpuHle.NativeWideWholeFrame && GpuHle.CurrentPrimitiveKind == GpuHle.PrimitiveKind.Default)
        {
            // Free camera: the ordering table knows nothing of the scenery in front, so every
            // object is depth-tested; sprites without GTE depth at the depth of their slot.
            HleVertex va = HV(a, sub, depth), vb = HV(b, sub, depth), vc = HV(c, sub, depth);
            float slotDepth = depth ? 0f : Host.FramePacing.NativeWideOtDepth(GpuHle.CurrentOtSlot);
            if (slotDepth > 0f)
            {
                va.Z = vb.Z = vc.Z = slotDepth;
                va.HasGteZ = vb.HasGteZ = vc.HasGteZ = true;
            }
            if (depth || slotDepth > 0f) flags.WideMode = WidePrimitiveMode.DepthTest;
            be.DrawTri(va, vb, vc, flags);
            return;
        }
        if (flags.WideMode == WidePrimitiveMode.Default && depth)
        {
            // The original centre relies on the PS1 ordering table, including
            // authored exceptions to geometric depth. Preserve that ordering,
            // except for objects it sorts over nearer scenery (#178).
            bool coreDepth = GpuHle.CurrentCoreDepth;
            flags.WideMode = coreDepth ? WidePrimitiveMode.CoreDepthTest : WidePrimitiveMode.CoreOnly;
            be.DrawTri(HV(a, sub, coreDepth), HV(b, sub, coreDepth), HV(c, sub, coreDepth), flags);
            float ax = sub ? a.Fx : a.X, bx = sub ? b.Fx : b.X, cx = sub ? c.Fx : c.X;
            float minX = Math.Min(ax, Math.Min(bx, cx));
            float maxX = Math.Max(ax, Math.Max(bx, cx));
            if (minX < _drawAreaLeft || maxX > _drawAreaRight)
            {
                flags.WideMode = WidePrimitiveMode.DepthTest;
                be.DrawTri(HV(a, sub, true), HV(b, sub, true), HV(c, sub, true), flags);
            }
        }
        else
            be.DrawTri(HV(a, sub, false), HV(b, sub, false), HV(c, sub, false), flags);
    }

    void HleRect(int x, int y, int w, int h, int u, int v, int clut, int r, int g, int b, bool tex, bool semi, bool raw)
    {
        var be = GpuHle.Backend!;
        be.SetDrawEnv(CurEnv());
        be.DrawRect(new HleRect { X = x, Y = y, W = w, H = h, U = (short)u, V = (short)v, R = (byte)r, G = (byte)g, B = (byte)b },
            PrimOf(tex, semi, raw, clut));
    }

    /// <summary>
    /// DispC HUD primitives follow the 16:9 edges instead of staying pinned to
    /// the 4:3 frame. Elements the game parks just off the 4:3 edge (the
    /// token strip before it slides in) move outward by the same margin, so
    /// they stay hidden. HUD never borrows scene depth or the side clip.
    /// </summary>
    bool TryNativeWideHudShift(float minX, float maxX, out int shift)
    {
        shift = 0;
        if (!HleOn || !GpuHle.NativeWideRendererActive
            || GpuHle.CurrentPrimitiveKind != GpuHle.PrimitiveKind.Hud) return false;
        int width = _drawAreaRight - _drawAreaLeft + 1;
        int margin = GpuHle.WideMargin(width);
        if (margin <= 0) return false;
        shift = Host.FramePacing.NativeWideHudShift(GpuHle.CurrentHudRange,
            (minX + maxX) * 0.5f, _drawAreaLeft, width, margin);
        return true;
    }

    bool HleWideScreenQuad(ReadOnlySpan<Vert> vertices, bool semi)
    {
        // #189: the main menu's fade covers its 16:9 bands too.
        if (!(GpuHle.NativeWideRendererActive || Host.MainMenuWide.Drawing(this))
            || GpuHle.CurrentPrimitiveKind != GpuHle.PrimitiveKind.Default)
            return false;
        var a = vertices[0]; var b = vertices[1]; var c = vertices[2]; var d = vertices[3];
        // Full-screen flat overlays include the subtractive death fade. Keep
        // them at their original OT position, without borrowing scene depth.
        if (a.X != c.X || b.X != d.X || a.Y != b.Y || c.Y != d.Y
            || a.X > _drawAreaLeft || b.X < _drawAreaRight + 1
            || a.Y > _drawAreaTop || c.Y < _drawAreaBottom + 1) return false;
        var backend = GpuHle.Backend!;
        backend.SetDrawEnv(CurEnv());
        var flags = PrimOf(false, semi, false, 0);
        flags.WideMode = WidePrimitiveMode.CoreOnly;
        bool subA = a.Subpixel && b.Subpixel && c.Subpixel;
        bool subB = b.Subpixel && c.Subpixel && d.Subpixel;
        backend.DrawTri(HV(a, subA, false), HV(b, subA, false), HV(c, subA, false), flags);
        backend.DrawTri(HV(b, subB, false), HV(c, subB, false), HV(d, subB, false), flags);

        int margin = GpuHle.WideMargin(_drawAreaRight - _drawAreaLeft + 1);
        var ha = HV(a, false, false); var hb = HV(b, false, false);
        var hc = HV(c, false, false); var hd = HV(d, false, false);
        ha.X = hc.X = _drawAreaLeft - margin;
        hb.X = hd.X = _drawAreaRight + 1 + margin;
        flags.WideMode = WidePrimitiveMode.OverlaySides;
        backend.DrawTri(ha, hb, hc, flags);
        backend.DrawTri(hb, hc, hd, flags);
        return true;
    }

    bool HleWideFogQuad(ReadOnlySpan<Vert> vertices, int clut)
    {
        if (!GpuHle.NativeWideRendererActive || GpuHle.CurrentPrimitiveKind != GpuHle.PrimitiveKind.Default
            || _blendMode != WideFogBlendMode(Runtime.Mem?.ReadU32(Catalogs.Catalog.LevelIdAddr) ?? 0))
            return false;
        var a = vertices[0]; var b = vertices[1]; var c = vertices[2]; var d = vertices[3];
        int width = _drawAreaRight - _drawAreaLeft + 1;
        // The same screen-fog object (GOOL type 29) draws grey, screen-wide FT4
        // billboards: additive mist on the bridges, subtractive dark smoke in
        // Generator Room (#56). Identify their geometry as well as the
        // scene/material; ordinary particles, HUD icons and the world must keep their size.
        if (a.R != a.G || a.R != a.B || a.R > 128
            || b.X - a.X < width - 16 || d.X - c.X < width - 16
            || Math.Abs(b.Y - a.Y) > 32 || Math.Abs(d.Y - c.Y) > 32
            || Math.Min(c.Y - a.Y, d.Y - b.Y) < 32) return false;

        var backend = GpuHle.Backend!;
        backend.SetDrawEnv(CurEnv());
        var flags = PrimOf(true, true, false, clut);
        // The side bands' world is drawn before the ordering table, so a fog
        // strip without depth also covered side scenery that the centre draws
        // over it; its edges showed as a box on near walls (#78). Test it at
        // the depth of its ordering-table slot instead. It must not inherit an
        // unrelated mesh depth from the XY GTE cache.
        float depth = Host.FramePacing.NativeWideOtDepth(GpuHle.CurrentOtSlot);
        var sides = depth > 0f ? WidePrimitiveMode.DepthTest : WidePrimitiveMode.OverlaySides;
        HleVertex Side(HleVertex v) => depth > 0f ? v with { Z = depth, HasGteZ = true } : v;
        void Draw(in Vert p, in Vert q, in Vert r, WidePrimitiveMode mode)
        {
            bool sub = p.Subpixel && q.Subpixel && r.Subpixel;
            flags.WideMode = mode;
            if (mode == WidePrimitiveMode.CoreOnly)
                backend.DrawTri(HV(p, sub, false), HV(q, sub, false), HV(r, sub, false), flags);
            else
                backend.DrawTri(Side(HV(p, sub, false)), Side(HV(q, sub, false)), Side(HV(r, sub, false)), flags);
        }
        // Free camera: no 4:3 core, the depth-tested strip covers the whole frame.
        if (!GpuHle.NativeWideWholeFrame || depth <= 0f)
        {
            Draw(a, b, c, WidePrimitiveMode.CoreOnly);
            Draw(b, c, d, WidePrimitiveMode.CoreOnly);
        }
        Draw(a, b, c, sides);
        Draw(b, c, d, sides);

        bool allSub = a.Subpixel && b.Subpixel && c.Subpixel && d.Subpixel;
        var ha = Side(HV(a, allSub, false)); var hb = Side(HV(b, allSub, false));
        var hc = Side(HV(c, allSub, false)); var hd = Side(HV(d, allSub, false));
        static HleVertex Continue(HleVertex edge, HleVertex opposite) => opposite with
        {
            X = edge.X * 2 - opposite.X,
            Y = edge.Y * 2 - opposite.Y,
        };
        // Add another tile on each side, mirrored at the shared edge. The
        // existing fog and its texture density remain unchanged in the centre.
        var leftTop = Continue(ha, hb); var leftBottom = Continue(hc, hd);
        backend.DrawTri(leftTop, ha, leftBottom, flags);
        backend.DrawTri(ha, leftBottom, hc, flags);
        var rightTop = Continue(hb, ha); var rightBottom = Continue(hd, hc);
        backend.DrawTri(hb, rightTop, hd, flags);
        backend.DrawTri(rightTop, hd, rightBottom, flags);
        return true;
    }

    bool HleWideRainTile(ReadOnlySpan<Vert> vertices, int clut)
    {
        if (!GpuHle.NativeWideRendererActive || GpuHle.CurrentPrimitiveKind != GpuHle.PrimitiveKind.Default
            || Runtime.Mem?.ReadU32(Catalogs.Catalog.LevelIdAddr) is not (46 or 34) || _blendMode != 1)
            return false;
        var a = vertices[0]; var b = vertices[1]; var c = vertices[2]; var d = vertices[3];
        // Slippery Climb's rain (and its cut twin Stormy Ascent's) is the screen-fog
        // object drawing a fixed grid of grey, additive, axis-aligned FT4 tiles that
        // all repeat one scrolling texture (#56). The grid stops at the 4:3 edges.
        int tileW = b.X - a.X, tileH = c.Y - a.Y;
        if (a.R != a.G || a.R != a.B || a.R > 128
            || a.Y != b.Y || c.Y != d.Y || a.X != c.X || b.X != d.X
            || tileW is < 96 or > 192 || tileH < 64) return false;

        var backend = GpuHle.Backend!;
        backend.SetDrawEnv(CurEnv());
        var flags = PrimOf(true, true, false, clut);
        bool sub = a.Subpixel && b.Subpixel && c.Subpixel && d.Subpixel;
        var ha = HV(a, sub, false); var hb = HV(b, sub, false);
        var hc = HV(c, sub, false); var hd = HV(d, sub, false);
        void Draw(float shift, WidePrimitiveMode mode)
        {
            flags.WideMode = mode;
            var p = ha; var q = hb; var r = hc; var s = hd;
            p.X += shift; q.X += shift; r.X += shift; s.X += shift;
            backend.DrawTri(p, q, r, flags);
            backend.DrawTri(q, r, s, flags);
        }
        Draw(0, WidePrimitiveMode.CoreOnly);
        // Rain is composited at its original position in the ordering table,
        // without scene depth. The grid's outer tiles already reach past the
        // 4:3 edges; one more tile beside each of them fills the 16:9 bands.
        Draw(0, WidePrimitiveMode.OverlaySides);
        if (a.X <= _drawAreaLeft) Draw(-tileW, WidePrimitiveMode.OverlaySides);
        if (b.X > _drawAreaRight) Draw(tileW, WidePrimitiveMode.OverlaySides);
        return true;
    }

    /// <summary>Semi-transparency mode of the screen fog in this level, or -1 when it has none.</summary>
    static int WideFogBlendMode(uint level) => level switch
    {
        20 or 22 => 1,
        5 => 2,
        _ => -1,
    };

    void HleLine(int x0, int y0, int r0, int g0, int b0, int x1, int y1, int r1, int g1, int b1, bool semi, bool gouraud)
    {
        if (Math.Abs(x1 - x0) > 1023 || Math.Abs(y1 - y0) > 511) return;

        var be = GpuHle.Backend!;
        be.SetDrawEnv(CurEnv());
        be.DrawLine(
            new HleVertex { X = x0, Y = y0, R = (byte)r0, G = (byte)g0, B = (byte)b0 },
            new HleVertex { X = x1, Y = y1, R = (byte)r1, G = (byte)g1, B = (byte)b1 },
            PrimOf(false, semi, false, 0, gouraud));
    }

    void HleFill(int x, int y, int w, int h, ushort color)
    {
        // Free camera: the whole-frame pass cleared to these colours before it drew the world.
        if (GpuHle.NativeWideWholeFrame && GpuHle.CurrentOtSlot >= 0) return;
        GpuHle.Backend!.FillRect(x, y, w, h, color);
    }
    void HleCopy(int sx, int sy, int dx, int dy, int w, int h) => GpuHle.Backend!.CopyVram(sx, sy, dx, dy, w, h);

    ushort[] _readBuf = Array.Empty<ushort>();

    void HleReadback(int x, int y, int w, int h)
    {
        int n = w * h;
        if (_readBuf.Length < n) _readBuf = new ushort[n];
        GpuHle.Backend!.ReadVram(x, y, w, h, _readBuf);
    }

    void CopySoftRectToReadBuf(int x, int y, int w, int h)
    {
        int n = w * h;
        if (_readBuf.Length < n) _readBuf = new ushort[n];
        for (int i = 0; i < n; i++)
        {
            int px = (x + (i % w)) & (VramWidth - 1);
            int py = (y + (i / w)) & (VramHeight - 1);
            _readBuf[i] = Vram[py * VramWidth + px];
        }
    }

    // img load buffer (HLE upload and/or VramTransferEvent hook)
    ushort[] _hleLoad = Array.Empty<ushort>();
    bool _hleLoadActive;
    int _hleLoadPos;

    void HleLoadBegin()
    {
        // Buffer when HLE/GL is on, or when VRAM Load intercept is needed
        // (mod listeners, catalog discovery, or PNG texture replacements).
        _hleLoadActive = HleOn || Events.VramTransfers.NeedsLoadIntercept;
        if (!_hleLoadActive) return;
        int n = _loadW * _loadH;
        if (_hleLoad.Length < n) _hleLoad = new ushort[n];
        _hleLoadPos = 0;
    }

    void HleLoadPut(ushort value)
    {
        if (_hleLoadActive && _hleLoadPos < _hleLoad.Length) _hleLoad[_hleLoadPos++] = value;
    }

    void HleLoadFlush()
    {
        if (!_hleLoadActive) return;
        int n = _loadW * _loadH;
        var pixels = _hleLoad;
        Host.IntroVersionSign.Patch(_loadW, _loadH, pixels, n);
        Host.MainMenuWide.Patch(_loadX, _loadY, _loadW, _loadH, pixels, n);
        Events.VramTransfers.NotifyLoad(_loadX, _loadY, _loadW, _loadH, pixels, n);

        var span = pixels.AsSpan(0, n);
        if (HleOn)
            GpuHle.Backend!.WriteVram(_loadX, _loadY, _loadW, _loadH, span);
        else
            WriteSoftLoadRect(span);

        _hleLoadActive = false;
        Host.MainMenuWide.WriteBands(this);
    }

    /// <summary>Host writes into VRAM outside a game upload (#189 main-menu band tiles).</summary>
    internal void WriteVramRect(int x, int y, int w, int h, ReadOnlySpan<ushort> px)
    {
        if (HleOn) { GpuHle.Backend!.WriteVram(x, y, w, h, px); return; }
        for (int i = 0; i < w * h; i++)
            Vram[((y + i / w) & (VramHeight - 1)) * VramWidth + ((x + i % w) & (VramWidth - 1))] = px[i];
    }

    internal void ReadVramRect(int x, int y, int w, int h, Span<ushort> px)
    {
        if (HleOn) { GpuHle.Backend!.ReadVram(x, y, w, h, px); return; }
        for (int i = 0; i < w * h; i++)
            px[i] = Vram[((y + i / w) & (VramHeight - 1)) * VramWidth + ((x + i % w) & (VramWidth - 1))];
    }

    void WriteSoftLoadRect(ReadOnlySpan<ushort> px)
    {
        for (int i = 0; i < px.Length; i++)
        {
            int x = (_loadX + (i % _loadW)) & (VramWidth - 1);
            int y = (_loadY + (i / _loadW)) & (VramHeight - 1);
            int idx = y * VramWidth + x;
            if (_checkMask && (Vram[idx] & 0x8000) != 0) continue;
            Vram[idx] = px[i];
        }
    }
}
