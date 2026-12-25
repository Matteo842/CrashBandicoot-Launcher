using RecompOne.Runtime.Catalogs;

namespace RecompOne.Runtime.Hle;

public static class GpuHle
{
    public enum PrimitiveKind : byte { Default, World, Hud }

    public static bool Active { get; set; }
    public static IGpuBackend? Backend { get; set; }
    public static PrimitiveKind CurrentPrimitiveKind { get; set; }

    /// <summary>
    /// HUD object owning the primitive currently being decoded (see
    /// <see cref="Host.FramePacing.NativeWideHudRangeOf"/>), or -1.
    /// </summary>
    public static int CurrentHudRange { get; set; } = -1;

    /// <summary>
    /// Ordering-table slot of the primitive DrawOTag is decoding (slot 0 is
    /// drawn first, farthest), or -1 outside the game's ordering table.
    /// </summary>
    public static int CurrentOtSlot { get; set; } = -1;

    /// <summary>
    /// The primitive DrawOTag is decoding belongs to an object whose 4:3 core
    /// part is depth-tested (see <see cref="Host.FramePacing.IsNativeWideCoreDepthPrimitive"/>).
    /// </summary>
    public static bool CurrentCoreDepth { get; set; }

    static int _wideWorldPositive;
    static int _wideWorldNegative;

    /// <summary>
    /// Screen-space winding emitted by Crash's own world renderer. The native-wide
    /// side pass uses this instead of assuming an orientation for WGE0 polygons.
    /// </summary>
    public static int WideWorldFrontSign { get; private set; } = 1;
    public static int WideWorldPositiveSamples { get; private set; }
    public static int WideWorldNegativeSamples { get; private set; }

    public static void ObserveWideWorldTriangle(long signedArea)
    {
        if (!WideFovActive || CurrentPrimitiveKind != PrimitiveKind.World || signedArea == 0) return;
        if (signedArea > 0) _wideWorldPositive++;
        else _wideWorldNegative++;
    }

    public static void FinishWideWorldWinding()
    {
        int positive = _wideWorldPositive;
        int negative = _wideWorldNegative;
        _wideWorldPositive = 0;
        _wideWorldNegative = 0;
        if (positive + negative < 8) return;

        WideWorldPositiveSamples = positive;
        WideWorldNegativeSamples = negative;
        if (positive != negative)
            WideWorldFrontSign = positive > negative ? 1 : -1;
    }

    /// <summary>PAL: always 0 (4:3). The widescreen repairs are keyed to NTSC-U data.</summary>
    public static float WideAspect
    {
        get => Host.GameRegion.IsPal ? 0f : _wideAspect;
        set => _wideAspect = value;
    }
    static float _wideAspect;
    public static float OutputAspect { get; set; } = 4f / 3f;
    public static bool NativeResolution { get; set; }
    public static float TargetAspect { get; set; } = 4f / 3f;
    public const float BaseAspect = 4f / 3f;

    /// <summary>Configured texture filter mode (0 = off). See <see cref="Config.ViewConfig"/>.</summary>
    public static int TextureFilter { get; set; }

    /// <summary>0..1 blend strength for the active texture filter.</summary>
    public static float TextureFilterStrength { get; set; } = 0.5f;

    public static bool Dedither { get; set; }
    public static bool Dejitter { get; set; }

    /// <summary>Dither cell = one PS1 pixel (true) or one internal pixel (false).</summary>
    public static bool ScaledDither { get; set; } = true;

    /// <summary>Dev view: tint triangles dejitter could not place at subpixel precision.</summary>
    public static bool DejitterDebug { get; set; }

    /// <summary>Force nearest filtering on the present texture (crisp pixels when upscaled).</summary>
    public static bool PresentNearest { get; set; }

    /// <summary>MattiasCRT output filter (<see cref="GlCrt"/>), applied after presentation.</summary>
    public static bool CrtFilter { get; set; }

    /// <summary>Curved screen for the CRT filter; off draws it flat.</summary>
    public static bool CrtCurvature { get; set; } = true;

    /// <summary>Prefer whole-scanline scaling without introducing extra letterboxing.</summary>
    public static bool IntegerScale { get; set; }

    /// <summary>
    /// When widescreen is on, expand GTE FOV into side margins during gameplay only.
    /// Off on title/menu/map/cinema — those expose unfinished sides / stale RT junk.
    /// </summary>
    public static bool WideFovActive { get; private set; }

    /// <summary>
    /// True only while the level-specific native-wide world renderer is active.
    /// The generic widescreen target must not make unrelated levels use its
    /// core-only world clipping or experimental depth buffer.
    /// </summary>
    public static bool NativeWideRendererActive { get; set; }
    public static bool DrawEnvClearsBackground { get; set; }

    /// <summary>
    /// Texture filters are off on title/menu/map and cinema — CLUT UI / FMV-adjacent
    /// scenes break into a tile grid under bilinear.
    /// </summary>
    public static bool TextureFiltersActive { get; private set; }

    /// <summary>Dedither follows the user setting on all levels.</summary>
    public static bool DeditherActive { get; private set; }

    /// <summary>Dejitter follows the user setting (no-op where geometry is not GTE-projected).</summary>
    public static bool DejitterActive { get; private set; }

    /// <summary>#189: the intro (lid 56) and the ending (lid 57) cutscenes are shown in 16:9.</summary>
    static bool IsWideCinema(uint lid) => lid is 56u or 57u;

    /// <summary>
    /// Free camera (<see cref="Host.FreeCam"/>): the native-wide passes cover the whole frame,
    /// not only the bands beside the 4:3 core, and the retail world primitives are dropped.
    /// Changes only between two frames' draws (DrawNativeWideWorld).
    /// </summary>
    public static bool NativeWideWholeFrame;

    /// <summary>Call once per frame (e.g. PutDrawEnv) before GTE draws.</summary>
    public static void RefreshWideFov()
    {
        bool uiOrCinema = false, wideAnyway = false;
        var m = Runtime.Mem;
        if (m != null)
        {
            uint lid = m.ReadU32(Catalog.LevelIdAddr);
            uiOrCinema = Catalog.Levels.IsUiOrCinema(lid);
            wideAnyway = uiOrCinema && WideAspect > 0f
                && (IsWideCinema(lid) || Host.FramePacing.IslandMapShowing(m) || Host.MainMenuWide.Showing(m)
                    || Host.FramePacing.TitleMenuWorldShowing(m));
        }

        // Gameplay, the island map, the menus and the intro/ending (#189); logos and title cards keep 4:3 with black pillars.
        WideFovActive = WideAspect > 0f && (!uiOrCinema || wideAnyway);
        if (!WideFovActive)
            NativeWideRendererActive = false;

        // Filters stay off on UI/cinema (tile-grid artifacts). Dedither/dejitter stay on.
        TextureFiltersActive = TextureFilter > 0 && !uiOrCinema;
        DeditherActive = Dedither;
        DejitterActive = Dejitter;
    }

    /// <summary>Effective filter mode for the GPU (0 when gated off).</summary>
    public static int EffectiveTextureFilter => TextureFiltersActive ? TextureFilter : 0;

    public struct DispRect { public int X, Y, W, H; public long Stamp; public bool Valid; }

    static readonly DispRect[] _rects = new DispRect[2];
    static long _stamp;

    public static void NotifyDisplay(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        int slot = -1;
        for (int i = 0; i < _rects.Length; i++)
            if (_rects[i].Valid && _rects[i].X == x && _rects[i].Y == y) { slot = i; break; }
        if (slot < 0)
        {
            slot = 0;
            for (int i = 1; i < _rects.Length; i++)
                if (!_rects[i].Valid || _rects[i].Stamp < _rects[slot].Stamp) slot = i;
        }
        _rects[slot] = new DispRect { X = x, Y = y, W = w, H = h, Stamp = ++_stamp, Valid = true };
    }

    public static int RectCount => _rects.Length;

    public static DispRect GetRect(int i) => _rects[i];

    public static int WideMargin(int w)
    {
        // No side pads unless FOV expand is actually drawing into them (avoids stale gutter junk).
        if (WideAspect <= 0f || !WideFovActive) return 0;
        int wide = (int)MathF.Ceiling(w * WideAspect / BaseAspect);
        return Math.Max(0, (wide - w + 1) / 2);
    }

    /// <summary>
    /// Present the 16:9 RT when the side margins were filled this frame.
    /// Native-wide world geometry counts, and so does a DRAWENV background
    /// clear — spin death is Crash on black, so the gutters match the core.
    /// </summary>
    public static bool ShouldPresentWide(bool hasMargin, bool hasWideContent)
        => hasMargin && WideFovActive && (hasWideContent || DrawEnvClearsBackground);
}
