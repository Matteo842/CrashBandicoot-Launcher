using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace RecompOne.Runtime.Hle;

public sealed class GlBackend : IGpuBackend, IHdTextureAtlas
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void TextureBarrierProc();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void ShadingRateProc(uint rate);

    [StructLayout(LayoutKind.Sequential)]
    struct GlVertex { public float X, Y; public uint Color; public int Clut, Texpage; public float U, V, InvZ; }

    const int MaxVerts = 0x40000;

    readonly GL _gl;
    readonly GlVram _vram;
    readonly GlDisplayRt?[] _rts = new GlDisplayRt?[2];
    long _rtStamp;
    long _frame;
    int _frameFlushes;
    int _frameWritebacks;
    int _frameVertices;

    uint _vao, _vbo, _presentVao, _presentVbo, _progPrim, _progPrimFast, _progPresent, _progPresent24;
    uint _presentFbo, _presentTex;
    int _presentW, _presentH, _presentNativeH;
    float _presentAspect = GpuHle.BaseAspect;
    bool _presentNearest;
    GlCrt? _crt;
    bool _crtFailed;
    bool _gles;
    GlesFramebufferFetchPath _glesFramebufferFetchPath;
    TextureBarrierProc? _glesTextureBarrier;
    ShadingRateProc? _glesShadingRate;
    byte[] _readback = [];

    readonly GlVertex[] _verts = new GlVertex[MaxVerts];
    int _count;

    HleDrawEnv _env;

    GlDisplayRt? _kTarget;
    bool _kTransparent;
    bool _kSubtractBatch;
    int _kBlend, _kSetMask, _kCheckMask;
    WidePrimitiveMode _kWideMode;
    int _kTwAndX, _kTwAndY, _kTwOrX, _kTwOrY;
    int _kClipX0, _kClipY0, _kClipX1, _kClipY1;
    int _uTexWindow, _uBlend, _uBlendOpaque, _uSetMask, _uCheckMask, _uPosBias, _uFbInv, _uFilterMode, _uFilterStrength, _uDedither, _uScaledDither, _uWideMode, _uWideCore;
    int _ufTexWindow, _ufBlendOpaque, _ufSetMask, _ufCheckMask, _ufPosBias, _ufFbInv, _ufFilterMode, _ufFilterStrength, _ufDedither, _ufScaledDither, _ufWideMode, _ufWideCore;
    int _uPresentOrigin, _uPresentSize, _uPresentTexSize, _uPresent24Origin, _uPresent24Size;

    public bool Ready { get; private set; }
    public string LastDiagnostic { get; private set; } = "ok";
    public int LastFrameFlushes { get; private set; }
    public int LastFrameWritebacks { get; private set; }
    public int LastFrameVertices { get; private set; }
    /// <summary>Blocking GPU→CPU VRAM reads last frame (each one stalls the game thread).</summary>
    public int LastFrameCpuReads { get; private set; }
    int _frameCpuReads;
    /// <summary>Presents that carried new geometry (vs. repeats of the last image).</summary>
    public long DrawnFrames { get; private set; }
    public GlesFramebufferFetchPath FramebufferFetchPath => _glesFramebufferFetchPath;

    public GlBackend(GL gl) { _gl = gl; _vram = new GlVram(gl); }

    /// <summary>False below OpenGL 4.3 / ES 3.2: VRAM copies use framebuffer blits (#167, #80).</summary>
    public bool CopyImageSupported
    {
        get => _vram.CopyImageSupported;
        set => _vram.CopyImageSupported = value;
    }

    /// <summary>
    /// Desktop OpenGL: glTextureBarrier exists (GL 4.5 or ARB_texture_barrier).
    /// When false, a barrier from <see cref="ConfigureTextureBarrier"/> or a flush is used.
    /// </summary>
    public bool CoreTextureBarrier { get; set; } = true;

    public bool ConfigureGlesTextureBarrier(nint address) => ConfigureTextureBarrier(address);

    /// <summary>glTextureBarrierNV/EXT entry point, for drivers without the core one.</summary>
    public bool ConfigureTextureBarrier(nint address)
    {
        if (address == 0) return false;
        _glesTextureBarrier = Marshal.GetDelegateForFunctionPointer<TextureBarrierProc>(address);
        return true;
    }

    public bool ConfigureGlesShadingRate(nint address)
    {
        if (address == 0) return false;
        _glesShadingRate = Marshal.GetDelegateForFunctionPointer<ShadingRateProc>(address);
        return true;
    }

    public unsafe void InitGl(bool gles = false,
        GlesFramebufferFetchPath framebufferFetch = GlesFramebufferFetchPath.None,
        int glslEsVersion = 320)
    {
        _gles = gles;
        if (gles) GlShaders.EsVersion = glslEsVersion;
        _glesFramebufferFetchPath = gles ? framebufferFetch : GlesFramebufferFetchPath.None;
        _vram.Init(gles);
        CheckError("vram.init");
        RecompOne.Runtime.Host.FramePacing.WarmNativeWideJit();

        _progPrim = GlShaders.Build(_gl, GlShaders.PrimVs, GlShaders.PrimFs, "prim", gles, _glesFramebufferFetchPath);
        if (_glesFramebufferFetchPath != GlesFramebufferFetchPath.None)
            _progPrimFast = GlShaders.Build(_gl, GlShaders.PrimVs, GlShaders.PrimFs, "prim-fast", gles,
                opaqueOnly: true);
        _progPresent = GlShaders.Build(_gl, GlShaders.FullscreenVs, GlShaders.PresentFs, "present", gles);
        _progPresent24 = GlShaders.Build(_gl, GlShaders.FullscreenVs, GlShaders.Present24Fs, "present24", gles);
        CheckError("shaders");
        if (_progPrim == 0 || (_glesFramebufferFetchPath != GlesFramebufferFetchPath.None && _progPrimFast == 0) ||
            _progPresent == 0 || _progPresent24 == 0) return;

        _uTexWindow = _gl.GetUniformLocation(_progPrim, "uTexWindow");
        _uBlend = _gl.GetUniformLocation(_progPrim, "uBlend");
        _uBlendOpaque = _gl.GetUniformLocation(_progPrim, "uBlendOpaque");
        _uSetMask = _gl.GetUniformLocation(_progPrim, "uSetMask");
        _uCheckMask = _gl.GetUniformLocation(_progPrim, "uCheckMask");
        _uPosBias = _gl.GetUniformLocation(_progPrim, "uPosBias");
        _uFbInv = _gl.GetUniformLocation(_progPrim, "uFbInv");
        _uFilterMode = _gl.GetUniformLocation(_progPrim, "uFilterMode");
        _uFilterStrength = _gl.GetUniformLocation(_progPrim, "uFilterStrength");
        _uDedither = _gl.GetUniformLocation(_progPrim, "uDedither");
        _uScaledDither = _gl.GetUniformLocation(_progPrim, "uScaledDither");
        _uWideMode = _gl.GetUniformLocation(_progPrim, "uWideMode");
        _uWideCore = _gl.GetUniformLocation(_progPrim, "uWideCore");

        _gl.UseProgram(_progPrim);
        _gl.Uniform1(_gl.GetUniformLocation(_progPrim, "uVram"), 0);
        _gl.Uniform1(_gl.GetUniformLocation(_progPrim, "uDest"), 1);
        _gl.Uniform1(_gl.GetUniformLocation(_progPrim, "uHd"), 2);
        _gl.Uniform1(_gl.GetUniformLocation(_progPrim, "uScale"), GlVram.Scale);
        // At 8x the final linear downsample already combines several internal
        // texels per screen pixel. Running four extra PS1 VRAM decodes here is
        // redundant and dominates mobile fragment cost, so keep the true 8x
        // raster while sampling each internal fragment once.
        _gl.Uniform1(_uFilterMode, _gles && GlVram.Scale >= 8 ? 0 : GpuHle.EffectiveTextureFilter);
        _gl.Uniform1(_uFilterStrength, GpuHle.TextureFilterStrength);
        _gl.Uniform1(_uDedither, GpuHle.DeditherActive ? 1 : 0);
        _gl.Uniform1(_uScaledDither, GpuHle.ScaledDither ? 1 : 0);

        if (_progPrimFast != 0)
        {
            _ufTexWindow = _gl.GetUniformLocation(_progPrimFast, "uTexWindow");
            _ufBlendOpaque = _gl.GetUniformLocation(_progPrimFast, "uBlendOpaque");
            _ufSetMask = _gl.GetUniformLocation(_progPrimFast, "uSetMask");
            _ufCheckMask = _gl.GetUniformLocation(_progPrimFast, "uCheckMask");
            _ufPosBias = _gl.GetUniformLocation(_progPrimFast, "uPosBias");
            _ufFbInv = _gl.GetUniformLocation(_progPrimFast, "uFbInv");
            _ufFilterMode = _gl.GetUniformLocation(_progPrimFast, "uFilterMode");
            _ufFilterStrength = _gl.GetUniformLocation(_progPrimFast, "uFilterStrength");
            _ufDedither = _gl.GetUniformLocation(_progPrimFast, "uDedither");
            _ufScaledDither = _gl.GetUniformLocation(_progPrimFast, "uScaledDither");
            _ufWideMode = _gl.GetUniformLocation(_progPrimFast, "uWideMode");
            _ufWideCore = _gl.GetUniformLocation(_progPrimFast, "uWideCore");

            _gl.UseProgram(_progPrimFast);
            _gl.Uniform1(_gl.GetUniformLocation(_progPrimFast, "uVram"), 0);
            _gl.Uniform1(_gl.GetUniformLocation(_progPrimFast, "uDest"), 1);
            _gl.Uniform1(_gl.GetUniformLocation(_progPrimFast, "uHd"), 2);
            _gl.Uniform1(_gl.GetUniformLocation(_progPrimFast, "uScale"), GlVram.Scale);
            _gl.Uniform1(_ufFilterMode, _gles && GlVram.Scale >= 8 ? 0 : GpuHle.EffectiveTextureFilter);
            _gl.Uniform1(_ufFilterStrength, GpuHle.TextureFilterStrength);
            _gl.Uniform1(_ufDedither, GpuHle.DeditherActive ? 1 : 0);
            _gl.Uniform1(_ufScaledDither, GpuHle.ScaledDither ? 1 : 0);
        }

        _uPresentOrigin = _gl.GetUniformLocation(_progPresent, "uOrigin");
        _uPresentSize = _gl.GetUniformLocation(_progPresent, "uSize");
        _uPresentTexSize = _gl.GetUniformLocation(_progPresent, "uTexSize");
        _gl.UseProgram(_progPresent);
        _gl.Uniform1(_gl.GetUniformLocation(_progPresent, "uVram"), 0);

        _uPresent24Origin = _gl.GetUniformLocation(_progPresent24, "uOrigin");
        _uPresent24Size = _gl.GetUniformLocation(_progPresent24, "uSize");
        _gl.UseProgram(_progPresent24);
        _gl.Uniform1(_gl.GetUniformLocation(_progPresent24, "uVram"), 0);
        _gl.Uniform1(_gl.GetUniformLocation(_progPresent24, "uScale"), GlVram.Scale);

        _vao = _gl.GenVertexArray();
        _vbo = _gl.GenBuffer();
        _gl.BindVertexArray(_vao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(MaxVerts * sizeof(GlVertex)), null, BufferUsageARB.DynamicDraw);
        uint stride = (uint)sizeof(GlVertex);
        _gl.EnableVertexAttribArray(0); _gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, stride, (void*)0);
        _gl.EnableVertexAttribArray(1); _gl.VertexAttribIPointer(1, 1, VertexAttribIType.UnsignedInt, stride, (void*)8);
        _gl.EnableVertexAttribArray(2); _gl.VertexAttribIPointer(2, 1, VertexAttribIType.Int, stride, (void*)12);
        _gl.EnableVertexAttribArray(3); _gl.VertexAttribIPointer(3, 1, VertexAttribIType.Int, stride, (void*)16);
        _gl.EnableVertexAttribArray(4); _gl.VertexAttribPointer(4, 2, VertexAttribPointerType.Float, false, stride, (void*)20);
        _gl.EnableVertexAttribArray(5); _gl.VertexAttribPointer(5, 1, VertexAttribPointerType.Float, false, stride, (void*)28);

        // fullscreen quad for present, real vbo since gl_VertexID without arrays does not draw on mesa for some reason?? or i did it wrong?
        _presentVao = _gl.GenVertexArray();
        _presentVbo = _gl.GenBuffer();
        _gl.BindVertexArray(_presentVao);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _presentVbo);
        float[] quad = { -1f, -1f, 1f, -1f, -1f, 1f, 1f, 1f };
        fixed (float* qp = quad)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(quad.Length * sizeof(float)), qp, BufferUsageARB.StaticDraw);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), (void*)0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);

        _presentTex = _gl.GenTexture();
        _gl.BindTexture(TextureTarget.Texture2D, _presentTex);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        _presentFbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _presentFbo);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _presentTex, 0);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        CheckError("geometry/fbo");

        _kClipX1 = 1023; _kClipY1 = 511;
        Ready = true;
    }

    readonly HashSet<long> _warmedRtKeys = [];
    bool _classifyValid;
    GlDisplayRt? _classifiedRt;

    /// <summary>
    /// Adreno (and other GLES drivers) compile the real draw pipeline on the
    /// first glDraw with a given program, FBO format, blend and depth state —
    /// the same hitch as Cemu's shader cache. Force those combinations now so
    /// walking into new geometry does not stall mid-level.
    /// </summary>
    public void WarmGpuPipelines() => WarmTypicalPipelines();

    void WarmTypicalPipelines()
    {
        if (!Ready) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var method in typeof(GlBackend).GetMethods(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (method.IsGenericMethodDefinition || method.ContainsGenericParameters) continue;
            try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
            catch { /* ignore */ }
        }
        // Dummy FBOs do not compile Adreno pipelines for the real display RT.
        // Warm each live RT the first time it is created (see GetOrCreateRt).
        WarmPresentPipeline();
        _gl.Finish();
        _frameFlushes = 0;
        _frameWritebacks = 0;
        _frameVertices = 0;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0
            / System.Diagnostics.Stopwatch.Frequency;
        Console.WriteLine($"[GlBackend] pipeline warmup {ms:0}ms");
        CheckError("pipeline.warmup");
    }

    void WarmDisplayRt(GlDisplayRt rt)
    {
        // Adreno-only: dummy draws into the live RT plus RestoreRtAfterWarmup
        // have TDR'd desktop AMD on 16:9 level entry (issue #45).
        if (!_gles || rt.Fbo == 0 || !_warmedRtKeys.Add(rt.Fbo)) return;

        // Close the live batch first. Dummy verts used to overwrite _verts and
        // then restore only _count, so leftover gameplay triangles were flushed
        // as warmup geometry. The dummy draws also stayed in the colour/depth
        // attachments and showed up as 16:9 specks and stretched side-band tris.
        Flush();

        var savedTarget = _kTarget;
        var savedMode = _kWideMode;
        var savedPending = _pendingWideMode;
        int savedCheck = _kCheckMask;
        int savedSetMask = _kSetMask;
        bool savedTrans = _kTransparent;
        bool savedSubtract = _kSubtractBatch;
        int savedBlend = _kBlend;
        int savedTwAndX = _kTwAndX, savedTwAndY = _kTwAndY;
        int savedTwOrX = _kTwOrX, savedTwOrY = _kTwOrY;
        int savedClipX0 = _kClipX0, savedClipY0 = _kClipY0;
        int savedClipX1 = _kClipX1, savedClipY1 = _kClipY1;
        int savedFlushes = _frameFlushes, savedWritebacks = _frameWritebacks, savedVertices = _frameVertices;

        _kTarget = rt;
        _kClipX0 = rt.X;
        _kClipY0 = rt.Y;
        _kClipX1 = rt.X + rt.W - 1;
        _kClipY1 = rt.Y + rt.H - 1;
        _kSetMask = 0;
        _kCheckMask = 0;
        _kBlend = 0;
        _kSubtractBatch = false;
        _kTwAndX = 0xFF;
        _kTwAndY = 0xFF;
        _kTwOrX = 0;
        _kTwOrY = 0;

        foreach (WidePrimitiveMode mode in Enum.GetValues<WidePrimitiveMode>())
        {
            FillWarmVertices(rt);
            _kWideMode = mode;
            _pendingWideMode = mode;
            _kTransparent = mode is WidePrimitiveMode.OverlaySides or WidePrimitiveMode.WorldExtensionSides
                or WidePrimitiveMode.WorldUserSides;
            Flush();
        }

        FillWarmVertices(rt);
        _kWideMode = WidePrimitiveMode.WorldSides;
        _pendingWideMode = WidePrimitiveMode.WorldSides;
        _kCheckMask = 1;
        _kTransparent = false;
        Flush();

        RestoreRtAfterWarmup(rt);

        _kTarget = savedTarget;
        _kWideMode = savedMode;
        _pendingWideMode = savedPending;
        _kCheckMask = savedCheck;
        _kSetMask = savedSetMask;
        _kTransparent = savedTrans;
        _kSubtractBatch = savedSubtract;
        _kBlend = savedBlend;
        _kTwAndX = savedTwAndX; _kTwAndY = savedTwAndY;
        _kTwOrX = savedTwOrX; _kTwOrY = savedTwOrY;
        _kClipX0 = savedClipX0; _kClipY0 = savedClipY0;
        _kClipX1 = savedClipX1; _kClipY1 = savedClipY1;
        _frameFlushes = savedFlushes;
        _frameWritebacks = savedWritebacks;
        _frameVertices = savedVertices;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    unsafe void RestoreRtAfterWarmup(GlDisplayRt rt)
    {
        SyncRtFromVram(rt, rt.X, rt.Y, rt.W, rt.H);
        int s = GlVram.Scale;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        _gl.Enable(EnableCap.ScissorTest);
        _gl.ClearColor(0f, 0f, 0f, 0f);
        if (rt.Margin > 0)
        {
            _gl.Scissor(0, 0, (uint)(rt.Margin * s), (uint)rt.TexH);
            _gl.Clear(ClearBufferMask.ColorBufferBit);
            _gl.Scissor((rt.Margin + rt.W) * s, 0, (uint)(rt.Margin * s), (uint)rt.TexH);
            _gl.Clear(ClearBufferMask.ColorBufferBit);
        }
        _gl.Disable(EnableCap.ScissorTest);
        _gl.DepthMask(true);
        float depth = 1f;
        _gl.ClearBuffer(GLEnum.Depth, 0, &depth);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        rt.Dirty = false;
    }

    void FillWarmVertices(GlDisplayRt rt)
    {
        float left = rt.X - Math.Max(4, rt.Margin) * 0.5f;
        float core = rt.X + rt.W * 0.5f;
        float right = rt.X + rt.W + Math.Max(4, rt.Margin) * 0.5f;
        float y = rt.Y + 8f;
        int n = 0;
        n = PushWarmTri(n, left, y, 0);
        n = PushWarmTri(n, right, y, 0);
        n = PushWarmTri(n, core, y, 0x8000);
        n = PushWarmTri(n, left, y + 8f, 0x1000);
        n = PushWarmTri(n, right, y + 8f, 0x1000);
        _count = n;
    }

    int PushWarmTri(int n, float x, float y, int tpage)
    {
        _verts[n++] = WarmVert(x, y, tpage);
        _verts[n++] = WarmVert(x + 4f, y, tpage);
        _verts[n++] = WarmVert(x, y + 4f, tpage);
        return n;
    }

    static GlVertex WarmVert(float x, float y, int tpage) => new()
    {
        X = x,
        Y = y,
        Color = 0x808080u,
        Texpage = tpage,
        InvZ = 0.01f,
    };

    void WarmPresentPipeline()
    {
        int w = Math.Max(64, 512 * Math.Max(1, GlVram.Scale));
        int h = Math.Max(64, 240 * Math.Max(1, GlVram.Scale));
        foreach (bool nearest in new[] { false, true })
        {
            EnsurePresentSize(w, h, nearest);
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _presentFbo);
            _gl.Viewport(0, 0, (uint)w, (uint)h);
            _gl.Disable(EnableCap.DepthTest);
            _gl.Disable(EnableCap.Blend);
            _gl.Disable(EnableCap.ScissorTest);
            _gl.UseProgram(_progPresent);
            _gl.BindVertexArray(_presentVao);
            _gl.ActiveTexture(TextureUnit.Texture0);
            _gl.BindTexture(TextureTarget.Texture2D, _vram.Texture);
            _gl.Uniform2(_uPresentOrigin, 0f, 0f);
            _gl.Uniform2(_uPresentSize, 512f, 240f);
            _gl.Uniform2(_uPresentTexSize, (float)VramShadow.Width, VramShadow.Height);
            _gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
        }
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    public void SetDrawEnv(in HleDrawEnv env)
    {
        if (env.ClipX0 == _env.ClipX0 && env.ClipY0 == _env.ClipY0
            && env.ClipX1 == _env.ClipX1 && env.ClipY1 == _env.ClipY1
            && env.TwMaskX == _env.TwMaskX && env.TwMaskY == _env.TwMaskY
            && env.TwOffX == _env.TwOffX && env.TwOffY == _env.TwOffY
            && env.SetMask == _env.SetMask && env.CheckMask == _env.CheckMask
            && env.Dither == _env.Dither)
            return;
        _env = env;
        _classifyValid = false;
    }

    GlDisplayRt? ClassifyCached()
    {
        if (_classifyValid) return _classifiedRt;
        _classifiedRt = Classify();
        _classifyValid = true;
        return _classifiedRt;
    }

    public unsafe void BeginWideDepth(uint? clearColor)
    {
        Flush();
        _classifyValid = false;
        var rt = Classify();
        if (rt == null || rt.Margin <= 0) return;
        rt.HasWideWorld = GpuHle.NativeWideRendererActive
            || GpuHle.DrawEnvClearsBackground
            || clearColor.HasValue;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);

        // PutDrawEnv already extends the game's background clear across both
        // margins. Preserve that colour (especially the white distance fog).
        // Without a background clear, remove last frame's side geometry here.
        if (clearColor is uint color)
        {
            int s = GlVram.Scale;
            _gl.ClearColor((color & 255) / 255f, ((color >> 8) & 255) / 255f, ((color >> 16) & 255) / 255f, 0f);
            _gl.Enable(EnableCap.ScissorTest);
            _gl.Scissor(0, 0, (uint)((GpuHle.NativeWideWholeFrame ? rt.Wide1x : rt.Margin) * s), (uint)rt.TexH);
            _gl.Clear(ClearBufferMask.ColorBufferBit);
            _gl.Scissor((rt.Margin + rt.W) * s, 0, (uint)(rt.Margin * s), (uint)rt.TexH);
            _gl.Clear(ClearBufferMask.ColorBufferBit);
        }

        _gl.Disable(EnableCap.ScissorTest);
        _gl.DepthMask(true);
        float depth = 1f;
        _gl.ClearBuffer(GLEnum.Depth, 0, &depth);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    // The game's own background fills cover the 4:3 frame only. Rows are VRAM
    // rows of the current draw area's target.
    public void FillWideBands(int y, int h, uint color)
    {
        Flush();
        var rt = Classify();
        if (rt == null || rt.Margin <= 0) return;
        int top = Math.Clamp(y - rt.Y, 0, rt.H), bottom = Math.Clamp(y + h - rt.Y, 0, rt.H);
        if (bottom <= top) return;
        int s = GlVram.Scale;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        _gl.ClearColor((color & 255) / 255f, ((color >> 8) & 255) / 255f, ((color >> 16) & 255) / 255f, 0f);
        _gl.Enable(EnableCap.ScissorTest);
        _gl.Scissor(0, top * s, (uint)((GpuHle.NativeWideWholeFrame ? rt.Wide1x : rt.Margin) * s), (uint)((bottom - top) * s));
        _gl.Clear(ClearBufferMask.ColorBufferBit);
        _gl.Scissor((rt.Margin + rt.W) * s, top * s, (uint)(rt.Margin * s), (uint)((bottom - top) * s));
        _gl.Clear(ClearBufferMask.ColorBufferBit);
        _gl.Disable(EnableCap.ScissorTest);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    const int FbSlackW = 64;
    const int FbSlackH = 32;

    GlDisplayRt? Classify()
    {
        int clipX = _env.ClipX0, clipY = _env.ClipY0;
        int clipW = _env.ClipX1 - _env.ClipX0 + 1, clipH = _env.ClipY1 - _env.ClipY0 + 1;
        if (clipW <= 0 || clipH <= 0) return null;

        long bestStamp = -1;
        int fbX = 0, fbY = 0, fbW = 0, fbH = 0;
        for (int i = 0; i < GpuHle.RectCount; i++)
        {
            var r = GpuHle.GetRect(i);
            if (!r.Valid || r.W <= 0 || r.H <= 0 || r.Stamp <= bestStamp) continue;

            bool clipInside = clipX >= r.X && clipX + clipW <= r.X + r.W &&
                              clipY >= r.Y && clipY + clipH <= r.Y + r.H;
            bool clipIsFb = clipX <= r.X && clipX + clipW >= r.X + r.W &&
                            clipY <= r.Y && clipY + clipH >= r.Y + r.H &&
                            clipW - r.W <= FbSlackW && clipH - r.H <= FbSlackH;
            if (clipInside) { bestStamp = r.Stamp; fbX = r.X; fbY = r.Y; fbW = r.W; fbH = r.H; }
            else if (clipIsFb) { bestStamp = r.Stamp; fbX = clipX; fbY = clipY; fbW = clipW; fbH = clipH; }
        }
        return bestStamp < 0 ? null : GetOrCreateRt(fbX, fbY, fbW, fbH);
    }

    GlDisplayRt GetOrCreateRt(int fbX, int fbY, int fbW, int fbH)
    {
        int slot = -1;
        for (int i = 0; i < _rts.Length; i++)
            if (_rts[i] is { } rt && rt.X == fbX && rt.Y == fbY)
            {
                bool sameW = rt.W == fbW;
                bool fitsH = rt.H >= fbH && rt.H - fbH <= FbSlackH;
                if (sameW && fitsH && rt.Margin == GpuHle.WideMargin(rt.W))
                {
                    rt.Stamp = ++_rtStamp;
                    return rt;
                }
                slot = i;
                break;
            }

        if (slot < 0)
        {
            slot = 0;
            for (int i = 1; i < _rts.Length; i++)
            {
                if (_rts[i] == null) { slot = i; break; }
                if (_rts[slot] != null && _rts[i]!.Stamp < _rts[slot]!.Stamp) slot = i;
            }
        }

        if (_rts[slot] is { } old)
        {
            if (_count > 0 && ReferenceEquals(_kTarget, old))
                Flush();
            if (old.Dirty) Writeback(old);
            if (old.Fbo != 0) _warmedRtKeys.Remove(old.Fbo);
            old.Destroy(_gl);
        }

        var fresh = new GlDisplayRt { X = fbX, Y = fbY, W = fbW, H = fbH, Margin = GpuHle.WideMargin(fbW), Stamp = ++_rtStamp, LastDrawFrame = _frame };
        fresh.Create(_gl);
        _rts[slot] = fresh;
        SyncRtFromVram(fresh, fbX, fbY, fbW, fbH);
        WarmDisplayRt(fresh);
        return fresh;
    }

    void Writeback(GlDisplayRt rt)
    {
        _frameWritebacks++;
        int s = GlVram.Scale;
        _gl.Disable(EnableCap.ScissorTest);
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, rt.Fbo);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _vram.Fbo);
        _gl.BlitFramebuffer(rt.Margin * s, 0, (rt.Margin + rt.W) * s, rt.H * s,
            rt.X * s, rt.Y * s, (rt.X + rt.W) * s, (rt.Y + rt.H) * s,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        rt.Dirty = false;
        if (HdTextures.Active) HdTextures.NoteGpuWrite(rt.X, rt.Y, rt.W, rt.H);
    }

    void SyncRtFromVram(GlDisplayRt rt, int rx, int ry, int rw, int rh)
    {
        int x0 = Math.Max(rx, rt.X), y0 = Math.Max(ry, rt.Y);
        int x1 = Math.Min(rx + rw, rt.X + rt.W), y1 = Math.Min(ry + rh, rt.Y + rt.H);
        if (x0 >= x1 || y0 >= y1) return;
        int s = GlVram.Scale;
        _gl.Disable(EnableCap.ScissorTest);
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _vram.Fbo);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, rt.Fbo);
        _gl.BlitFramebuffer(x0 * s, y0 * s, x1 * s, y1 * s,
            (x0 - rt.X + rt.Margin) * s, (y0 - rt.Y) * s, (x1 - rt.X + rt.Margin) * s, (y1 - rt.Y) * s,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    void WritebackDirtyIntersecting(int x, int y, int w, int h)
    {
        foreach (var rt in _rts)
            if (rt is { Dirty: true } && rt.Intersects(x, y, w, h)) Writeback(rt);
    }

    void SyncRtsFromVram(int x, int y, int w, int h)
    {
        foreach (var rt in _rts)
            if (rt != null && rt.Intersects(x, y, w, h)) SyncRtFromVram(rt, x, y, w, h);
    }

    void CheckTextureFeedback(in PrimFlags f)
    {
        if (!f.Textured) return;
        int px = (f.TPage & 0xF) * 64;
        int py = ((f.TPage >> 4) & 1) * 256;
        int depth = (f.TPage >> 7) & 3;
        int pw = depth == 0 ? 64 : depth == 1 ? 128 : 256;
        foreach (var rt in _rts)
            if (rt is { Dirty: true } && rt.Intersects(px, py, pw, 256))
            {
                Flush();
                Writeback(rt);
            }
    }

    bool DesiredMatches(bool transparent, int blend)
    {
        int twAndX = ~(_env.TwMaskX * 8) & 0xFF, twAndY = ~(_env.TwMaskY * 8) & 0xFF;
        int twOrX = (_env.TwOffX & _env.TwMaskX) * 8, twOrY = (_env.TwOffY & _env.TwMaskY) * 8;
        bool blendMatches = _glesFramebufferFetchPath != GlesFramebufferFetchPath.None
            ? true
            : _gles
            ? _kSubtractBatch == (transparent && blend == 2)
            : _kTransparent == transparent && _kBlend == blend;
        return blendMatches
            && _kSetMask == (_env.SetMask ? 1 : 0) && _kCheckMask == (_env.CheckMask ? 1 : 0)
            && _kTwAndX == twAndX && _kTwAndY == twAndY && _kTwOrX == twOrX && _kTwOrY == twOrY
            && _kClipX0 == _env.ClipX0 && _kClipY0 == _env.ClipY0 && _kClipX1 == _env.ClipX1 && _kClipY1 == _env.ClipY1
            && _kWideMode == _pendingWideMode;
    }

    WidePrimitiveMode _pendingWideMode;

    void Begin(in PrimFlags f, int vertsNeeded)
    {
        bool transparent = f.SemiTrans;
        int blend = f.BlendMode;
        bool subtractBatch = transparent && blend == 2;
        var target = ClassifyCached();
        _pendingWideMode = f.WideMode;
        if (_count > 0 && (target != _kTarget || !DesiredMatches(transparent, blend))) Flush();
        if (_count + vertsNeeded > MaxVerts) Flush();
        if (!IsNativeWidePass(f.WideMode))
            CheckTextureFeedback(f);

        _kTarget = target;
        _kSubtractBatch = subtractBatch;
        _kTransparent = transparent; _kBlend = blend;
        _kWideMode = f.WideMode;
        _kSetMask = _env.SetMask ? 1 : 0; _kCheckMask = _env.CheckMask ? 1 : 0;
        _kTwAndX = ~(_env.TwMaskX * 8) & 0xFF; _kTwAndY = ~(_env.TwMaskY * 8) & 0xFF;
        _kTwOrX = (_env.TwOffX & _env.TwMaskX) * 8; _kTwOrY = (_env.TwOffY & _env.TwMaskY) * 8;
        _kClipX0 = _env.ClipX0; _kClipY0 = _env.ClipY0; _kClipX1 = _env.ClipX1; _kClipY1 = _env.ClipY1;
    }

    bool DitherOf(in PrimFlags f) => _env.Dither && (f.Gouraud || (f.Textured && !f.RawTexture));

    GlVertex V(in HleVertex v, in PrimFlags f, bool dither)
    {
        uint color = (f.Textured && f.RawTexture) ? 0x808080u : (uint)(v.R | (v.G << 8) | (v.B << 16));
        int tpage = f.Textured ? (f.TPage & 0x1FF) : 0x8000;
        if (dither) tpage |= 0x400;
        if (f.SemiTrans) tpage |= 0x1000;
        tpage |= (f.BlendMode & 3) << 13;
        float invZ = v.HasGteZ && v.Z > 0f ? 1f / v.Z : 0f;
        return new GlVertex
        {
            X = v.X, Y = v.Y,
            Color = color,
            Clut = f.Clut & 0x7FFF,
            Texpage = tpage,
            U = v.U, V = v.V,
            InvZ = invZ,
        };
    }

    public void DrawTri(in HleVertex a, in HleVertex b, in HleVertex c, in PrimFlags f)
    {
        Begin(f, 3);
        bool dith = DitherOf(f);
        if (HdTextures.Active && f.Textured
            && HdTextures.TryResolveTri(this, a, b, c, f, (_env.TwMaskX | _env.TwMaskY) != 0, out var hd))
        {
            HdBatch(hd.Page);
            _verts[_count++] = HdV(V(a, f, dith), hd); _verts[_count++] = HdV(V(b, f, dith), hd);
            _verts[_count++] = HdV(V(c, f, dith), hd);
            return;
        }
        _verts[_count++] = V(a, f, dith); _verts[_count++] = V(b, f, dith); _verts[_count++] = V(c, f, dith);
    }

    // ------------------------------------------------------------ HD textures

    uint[] _hdPages = [];
    int _batchHdPage = -1;
    int _hdAtlasSize = -1;

    public int HdAtlasSize
    {
        get
        {
            if (_hdAtlasSize < 0)
            {
                _gl.GetInteger(GLEnum.MaxTextureSize, out int max);
                _hdAtlasSize = Math.Min(4096, max);
            }
            return _hdAtlasSize;
        }
    }

    public int HdAtlasMaxPages => _gles ? 2 : 4;

    public unsafe void HdAtlasUpload(int page, int x, int y, int w, int h, ReadOnlySpan<uint> rgba)
    {
        if (page >= _hdPages.Length) Array.Resize(ref _hdPages, page + 1);
        _gl.ActiveTexture(TextureUnit.Texture2);
        if (_hdPages[page] == 0)
        {
            uint t = _gl.GenTexture();
            _gl.BindTexture(TextureTarget.Texture2D, t);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
            _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)HdAtlasSize, (uint)HdAtlasSize, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, null);
            _hdPages[page] = t;
        }
        else _gl.BindTexture(TextureTarget.Texture2D, _hdPages[page]);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        _gl.TexSubImage2D<uint>(TextureTarget.Texture2D, 0, x, y, (uint)w, (uint)h,
            PixelFormat.Rgba, PixelType.UnsignedByte, rgba);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    public void HdAtlasWillReset(int page)
    {
        if (_batchHdPage == page) Flush();
    }

    /// <summary>A batch samples one atlas page: switching pages starts a new batch.</summary>
    void HdBatch(int page)
    {
        if (_batchHdPage >= 0 && _batchHdPage != page && _count > 0) Flush();
        _batchHdPage = page;
    }

    static GlVertex HdV(GlVertex v, in HdHit hd)
    {
        v.U = hd.U(v.U);
        v.V = hd.V(v.V);
        v.Texpage |= 0x800;
        return v;
    }

    public void DrawRect(in HleRect r, in PrimFlags f)
    {
        Begin(f, 6);
        if (HdTextures.Active && f.Textured
            && HdTextures.TryResolveRect(this, r, f, (_env.TwMaskX | _env.TwMaskY) != 0, out var hd))
        {
            HdBatch(hd.Page);
            DrawRectVerts(r, f, hd, true);
            return;
        }
        DrawRectVerts(r, f, default, false);
    }

    void DrawRectVerts(in HleRect r, in PrimFlags f, in HdHit hd, bool useHd)
    {
        var a = new HleVertex { X = r.X, Y = r.Y, R = r.R, G = r.G, B = r.B, U = r.U, V = r.V };
        var b = new HleVertex { X = r.X + r.W, Y = r.Y, R = r.R, G = r.G, B = r.B, U = (short)(r.U + r.W), V = r.V };
        var c = new HleVertex { X = r.X, Y = r.Y + r.H, R = r.R, G = r.G, B = r.B, U = r.U, V = (short)(r.V + r.H) };
        var d = new HleVertex { X = r.X + r.W, Y = r.Y + r.H, R = r.R, G = r.G, B = r.B, U = (short)(r.U + r.W), V = (short)(r.V + r.H) };
        GlVertex va = V(a, f, false), vb = V(b, f, false), vc = V(c, f, false), vd = V(d, f, false);
        if (useHd) { va = HdV(va, hd); vb = HdV(vb, hd); vc = HdV(vc, hd); vd = HdV(vd, hd); }
        _verts[_count++] = va; _verts[_count++] = vb; _verts[_count++] = vc;
        _verts[_count++] = vb; _verts[_count++] = vd; _verts[_count++] = vc;
    }

    public void DrawLine(in HleVertex a, in HleVertex b, in PrimFlags f)
    {
        Begin(f, 6);
        bool dith = _env.Dither;
        float x1 = a.X, y1 = a.Y;
        float x2 = b.X, y2 = b.Y;
        float dx = x2 - x1, dy = y2 - y1;

        if (dx == 0 && dy == 0)
        {
            LineVert(x1, y1, a, f, dith); LineVert(x1 + 1, y1, a, f, dith); LineVert(x1 + 1, y1 + 1, a, f, dith);
            LineVert(x1 + 1, y1 + 1, a, f, dith); LineVert(x1, y1 + 1, a, f, dith); LineVert(x1, y1, a, f, dith);
            return;
        }

        float xo, yo;
        if (Math.Abs(dx) > Math.Abs(dy)) { xo = 0; yo = 1; if (dx > 0) x2++; else x1++; }
        else { xo = 1; yo = 0; if (dy > 0) y2++; else y1++; }

        LineVert(x1, y1, a, f, dith); LineVert(x2, y2, b, f, dith); LineVert(x2 + xo, y2 + yo, b, f, dith);
        LineVert(x2 + xo, y2 + yo, b, f, dith); LineVert(x1 + xo, y1 + yo, a, f, dith); LineVert(x1, y1, a, f, dith);
    }

    void LineVert(float x, float y, in HleVertex src, in PrimFlags f, bool dither)
    {
        var v = src; v.X = x; v.Y = y;
        _verts[_count++] = V(v, f, dither);
    }

    public void FillRect(int x, int y, int w, int h, ushort color15)
    {
        Flush();
        _vram.Fill(x, y, w, h, color15);
        if (HdTextures.Active) HdTextures.NoteFill(x, y, w, h, color15);
        foreach (var rt in _rts)
        {
            if (rt == null || !rt.Intersects(x, y, w, h)) continue;
            if (rt.Covers(x, y, x + w - 1, y + h - 1))
            {
                FillRtFull(rt, color15);
                rt.Dirty = false;
                rt.LastDrawFrame = _frame;
            }
            else SyncRtFromVram(rt, x, y, w, h);
        }
    }

    void FillRtFull(GlDisplayRt rt, ushort color15)
    {
        float r = (color15 & 0x1F) / 31f, g = ((color15 >> 5) & 0x1F) / 31f, b = ((color15 >> 10) & 0x1F) / 31f;
        float a = (color15 & 0x8000) != 0 ? 1f : 0f;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        _gl.Disable(EnableCap.ScissorTest);
        _gl.ClearColor(r, g, b, a);
        _gl.Clear(ClearBufferMask.ColorBufferBit);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    public void CopyVram(int sx, int sy, int dx, int dy, int w, int h)
    {
        Flush();
        WritebackDirtyIntersecting(sx, sy, w, h);
        _vram.CopyRect(sx, sy, dx, dy, w, h);
        if (HdTextures.Active) HdTextures.NoteCopy(sx, sy, dx, dy, w, h);
        SyncRtsFromVram(dx, dy, w, h);
    }

    public void WriteVram(int x, int y, int w, int h, ReadOnlySpan<ushort> px)
    {
        Flush();
        _vram.WriteRect(x, y, w, h, px);
        if (HdTextures.Active) HdTextures.NoteWrite(x, y, w, h, px);
        SyncRtsFromVram(x, y, w, h);
    }

    public void ReadVram(int x, int y, int w, int h, Span<ushort> px)
    {
        Flush();
        WritebackDirtyIntersecting(x, y, w, h);
        _frameCpuReads++;
        _vram.ReadRect(x, y, w, h, px);
    }

    void BindPrimState(bool fast, GlDisplayRt? rt, uint destTex)
    {
        uint program = fast ? _progPrimFast : _progPrim;
        int uTexWindow = fast ? _ufTexWindow : _uTexWindow;
        int uBlendOpaque = fast ? _ufBlendOpaque : _uBlendOpaque;
        int uSetMask = fast ? _ufSetMask : _uSetMask;
        int uCheckMask = fast ? _ufCheckMask : _uCheckMask;
        int uPosBias = fast ? _ufPosBias : _uPosBias;
        int uFbInv = fast ? _ufFbInv : _uFbInv;
        int uFilterMode = fast ? _ufFilterMode : _uFilterMode;
        int uFilterStrength = fast ? _ufFilterStrength : _uFilterStrength;
        int uDedither = fast ? _ufDedither : _uDedither;
        int uScaledDither = fast ? _ufScaledDither : _uScaledDither;
        int uWideMode = fast ? _ufWideMode : _uWideMode;
        int uWideCore = fast ? _ufWideCore : _uWideCore;

        _gl.UseProgram(program);
        _gl.BindVertexArray(_vao);
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2D, _vram.Texture);
        _gl.ActiveTexture(TextureUnit.Texture1);
        _gl.BindTexture(TextureTarget.Texture2D, _kCheckMask != 0 ? destTex : _vram.Texture);
        _gl.ActiveTexture(TextureUnit.Texture2);
        _gl.BindTexture(TextureTarget.Texture2D,
            _batchHdPage >= 0 && _batchHdPage < _hdPages.Length && _hdPages[_batchHdPage] != 0 ? _hdPages[_batchHdPage] : _vram.Texture);
        _gl.ActiveTexture(TextureUnit.Texture0);
        if (rt != null)
        {
            _gl.Uniform2(uPosBias, (float)(rt.Margin - rt.X), (float)(-rt.Y));
            _gl.Uniform2(uFbInv, 2f / rt.Wide1x, 2f / rt.H);
            _gl.Uniform1(uWideMode, rt.Margin > 0 && IsNativeWideSideDraw(_kWideMode)
                && !NeedsSplitScissor(_kWideMode) && !GpuHle.NativeWideWholeFrame ? 1 : 0);
            _gl.Uniform2(uWideCore, (float)rt.Margin, (float)(rt.Margin + rt.W));
        }
        else
        {
            _gl.Uniform2(uPosBias, 0f, 0f);
            _gl.Uniform2(uFbInv, 2f / VramShadow.Width, 2f / VramShadow.Height);
            _gl.Uniform1(uWideMode, 0);
            _gl.Uniform2(uWideCore, 0f, 0f);
        }
        _gl.Uniform4(uTexWindow, _kTwAndX, _kTwAndY, _kTwOrX, _kTwOrY);
        _gl.Uniform1(uSetMask, _kSetMask == 1 ? 1f : 0f);
        _gl.Uniform1(uCheckMask, _kCheckMask);
        _gl.Uniform1(uFilterMode, _gles && GlVram.Scale >= 8 ? 0 : GpuHle.EffectiveTextureFilter);
        _gl.Uniform1(uFilterStrength, GpuHle.TextureFilterStrength);
        _gl.Uniform1(uDedither, GpuHle.DeditherActive ? 1 : 0);
        _gl.Uniform1(uScaledDither, GpuHle.ScaledDither ? 1 : 0);
        _gl.Uniform4(uBlendOpaque, 1f, 1f, 1f, 0f);
    }

    readonly struct ScissorBand
    {
        public readonly int X0, Y0, X1, Y1;
        public ScissorBand(int x0, int y0, int x1, int y1)
        {
            X0 = x0; Y0 = y0; X1 = x1; Y1 = y1;
        }
        public bool Empty => X1 < X0 || Y1 < Y0;
    }

    static bool NeedsSplitScissor(WidePrimitiveMode mode) => mode == WidePrimitiveMode.OverlaySides
        || mode == WidePrimitiveMode.DepthTest && !GpuHle.NativeWideWholeFrame;

    static bool IsNativeWideSideDraw(WidePrimitiveMode mode) => mode is
        WidePrimitiveMode.WorldSides or
        WidePrimitiveMode.BackdropSides or
        WidePrimitiveMode.OverlaySides or
        WidePrimitiveMode.WorldExtensionSides or
        WidePrimitiveMode.WorldUserSides or
        WidePrimitiveMode.DepthTest;

    // Primitives of the native-wide renderer itself (side bands and the core
    // fill): they sample VRAM textures only, never the display target.
    static bool IsNativeWidePass(WidePrimitiveMode mode) =>
        IsNativeWideSideDraw(mode) || mode == WidePrimitiveMode.WorldCore;

    int BuildScissorBands(GlDisplayRt? rt, Span<ScissorBand> bands)
    {
        if (rt == null)
        {
            bands[0] = new ScissorBand(_kClipX0, _kClipY0, _kClipX1, _kClipY1);
            return 1;
        }

        int cx0 = _kClipX0 - rt.X + rt.Margin, cy0 = _kClipY0 - rt.Y;
        int cx1 = _kClipX1 - rt.X + rt.Margin, cy1 = _kClipY1 - rt.Y;
        if (_kWideMode is WidePrimitiveMode.CoreOnly or WidePrimitiveMode.WorldCore
                or WidePrimitiveMode.CoreDepthTest or WidePrimitiveMode.CoreDepthOnly
                or WidePrimitiveMode.CoreUser && rt.Margin > 0)
        {
            cx0 = rt.Margin;
            cx1 = rt.Margin + rt.W - 1;
        }
        else if (rt.Margin > 0 && _kClipX0 <= rt.X && _kClipX1 >= rt.X + rt.W - 1)
        {
            cx0 = 0;
            cx1 = rt.Wide1x - 1;
        }

        // Side-band primitives used to scissor the whole wide RT and discard the
        // 4:3 core in the fragment shader. On Adreno that shades (and often
        // framebuffer-fetches) the entire centre for every spanning WGEO triangle.
        if (rt.Margin > 0 && NeedsSplitScissor(_kWideMode))
        {
            int n = 0;
            int left1 = Math.Min(cx1, rt.Margin - 1);
            if (cx0 <= left1)
                bands[n++] = new ScissorBand(cx0, cy0, left1, cy1);
            int right0 = Math.Max(cx0, rt.Margin + rt.W);
            if (right0 <= cx1)
                bands[n++] = new ScissorBand(right0, cy0, cx1, cy1);
            return n;
        }

        bands[0] = new ScissorBand(cx0, cy0, cx1, cy1);
        return 1;
    }

    void DrawScissored(ReadOnlySpan<ScissorBand> bands, int bandCount, int scale, int first, uint count)
    {
        for (int i = 0; i < bandCount; i++)
        {
            var b = bands[i];
            if (b.Empty) continue;
            _gl.Scissor(b.X0 * scale, b.Y0 * scale,
                (uint)Math.Max(0, (b.X1 - b.X0 + 1) * scale),
                (uint)Math.Max(0, (b.Y1 - b.Y0 + 1) * scale));
            _gl.DrawArrays(PrimitiveType.Triangles, first, count);
        }
    }

    public unsafe void Flush()
    {
        if (_count == 0) return;
        _frameFlushes++;
        _frameVertices += _count;

        var rt = _kTarget;
        uint destTex;
        if (rt == null)
        {
            _vram.BindDraw();
            destTex = _vram.Texture;
        }
        else
        {
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
            _gl.Viewport(0, 0, (uint)rt.TexW, (uint)rt.TexH);
            destTex = rt.Tex;
        }

        // Display render targets are separate from the PS1 texture VRAM. Most
        // Crash batches therefore have no feedback dependency at all. Only
        // synchronize when the fragment shader genuinely reads the texture that
        // is currently attached for drawing (mask checks, or direct VRAM draws).
        bool readsDrawTarget = (_kCheckMask != 0 && _glesFramebufferFetchPath == GlesFramebufferFetchPath.None) ||
                               (rt == null && BatchSamplesVram());
        if (readsDrawTarget)
        {
            Barrier();
        }

        bool extension = _kWideMode == WidePrimitiveMode.WorldExtensionSides;
        bool user = _kWideMode == WidePrimitiveMode.WorldUserSides;
        bool coreUser = _kWideMode == WidePrimitiveMode.CoreUser;
        bool depthOnly = _kWideMode == WidePrimitiveMode.CoreDepthOnly;
        bool worldPass = _kWideMode is WidePrimitiveMode.WorldSides or WidePrimitiveMode.WorldCore;
        bool depthTest = rt != null && _kWideMode is WidePrimitiveMode.WorldSides or WidePrimitiveMode.WorldCore
            or WidePrimitiveMode.WorldExtensionSides or WidePrimitiveMode.WorldUserSides or WidePrimitiveMode.DepthTest
            or WidePrimitiveMode.CoreDepthTest or WidePrimitiveMode.CoreDepthOnly or WidePrimitiveMode.CoreUser;
        if (extension)
        {
            // Extensions participate in real depth, including against the
            // retail mesh's black backing planes. Only coplanar overlaps yield
            // to the original surface, avoiding flicker at the shared seam.
            _gl.Enable(EnableCap.PolygonOffsetFill);
            _gl.PolygonOffset(1f, 1f);
        }
        else if (user || coreUser)
        {
            // Wide Editor triangles: the other way round, a coplanar copy of a
            // retail face (retextured by hand) must cover the original.
            _gl.Enable(EnableCap.PolygonOffsetFill);
            _gl.PolygonOffset(-1f, -1f);
        }
        else _gl.Disable(EnableCap.PolygonOffsetFill);
        if (depthTest)
        {
            _gl.Enable(EnableCap.DepthTest);
            _gl.DepthFunc(DepthFunction.Less);
            // Crash marks a primitive semi-transparent when only selected STP
            // texels blend. The opaque texels still form solid world surfaces,
            // so the native-wide world pass must establish depth for the whole
            // triangle. Object translucency keeps the conventional no-write path.
            // An object's core part only tests against the scenery: its own
            // faces keep the ordering table's order, edges included.
            _gl.DepthMask(worldPass || extension || user || depthOnly
                || !_kTransparent && _kWideMode is not (WidePrimitiveMode.CoreDepthTest or WidePrimitiveMode.CoreUser));
        }
        else
        {
            _gl.Disable(EnableCap.DepthTest);
            _gl.DepthMask(false);
        }
        // Core depth for Wide Editor triangles: depth only, the game paints the colour.
        if (depthOnly) _gl.ColorMask(false, false, false, false);
        _gl.Disable(EnableCap.CullFace);
        _gl.Enable(EnableCap.ScissorTest);
        int s = GlVram.Scale;
        Span<ScissorBand> bands = stackalloc ScissorBand[2];
        int bandCount = BuildScissorBands(rt, bands);

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        bool splitFetch = _glesFramebufferFetchPath != GlesFramebufferFetchPath.None && _progPrimFast != 0 &&
                          rt != null && _kCheckMask == 0 &&
                          (GlVram.Scale >= 8 || IsNativeWidePass(_kWideMode));
        if (splitFetch)
        {
            // Upload the complete PS1 draw list once, then switch shaders only
            // at opaque/transparent boundaries. This preserves exact primitive
            // order (important on the map) without repeating buffer uploads and
            // uniform setup for every blend-mode change during Crash's spin.
            UploadBatchVertices();
            BindPrimState(true, rt, destTex);
            BindPrimState(false, rt, destTex);
            _gl.Disable(EnableCap.Blend);

            int runStart = 0;
            while (runStart < _count)
            {
                bool transparent = (_verts[runStart].Texpage & 0x1000) != 0;
                int runEnd = runStart + 3;
                while (runEnd < _count &&
                       ((_verts[runEnd].Texpage & 0x1000) != 0) == transparent)
                    runEnd += 3;

                _gl.UseProgram(transparent ? _progPrim : _progPrimFast);
                if (_glesShadingRate != null)
                    _glesShadingRate(transparent ? 0x96A6u : 0x96A9u);
                DrawScissored(bands, bandCount, s, runStart, (uint)(runEnd - runStart));
                runStart = runEnd;
            }
            if (_glesShadingRate != null)
                _glesShadingRate(0x96A6); // GL_SHADING_RATE_1X1_PIXELS_QCOM
        }
        else
        {
            BindPrimState(false, rt, destTex);
            UploadBatchVertices();

            // Coarse shading cannot accelerate a mixed framebuffer-fetch shader,
            // but remains useful on the fixed-function fallback.
            bool coarseShading = _glesFramebufferFetchPath == GlesFramebufferFetchPath.None &&
                                 _glesShadingRate != null && GlVram.Scale >= 8;
            if (coarseShading) _glesShadingRate!(0x96A9); // GL_SHADING_RATE_2X2_PIXELS_QCOM

            if (_glesFramebufferFetchPath != GlesFramebufferFetchPath.None)
            {
                _gl.Disable(EnableCap.Blend);
                DrawScissored(bands, bandCount, s, 0, (uint)_count);
            }
            else if (_gles && !_kSubtractBatch)
            {
                _gl.Enable(EnableCap.Blend);
                _gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
                _gl.BlendFuncSeparate(BlendingFactor.Src1Color, BlendingFactor.OneMinusSrc1Alpha,
                    BlendingFactor.One, BlendingFactor.Zero);
                DrawScissored(bands, bandCount, s, 0, (uint)_count);
            }
            else if (_gles)
            {
                _gl.Enable(EnableCap.Blend);
                _gl.BlendEquationSeparate(BlendEquationModeEXT.FuncReverseSubtract, BlendEquationModeEXT.FuncAdd);
                _gl.BlendFuncSeparate(BlendingFactor.Src1Color, BlendingFactor.OneMinusSrc1Alpha,
                    BlendingFactor.One, BlendingFactor.Zero);
                DrawScissored(bands, bandCount, s, 0, (uint)_count);
            }
            else if (!_kTransparent)
            {
                _gl.Disable(EnableCap.Blend);
                DrawScissored(bands, bandCount, s, 0, (uint)_count);
            }
            else
            {
                _gl.Enable(EnableCap.Blend);
                _gl.BlendFuncSeparate(BlendingFactor.Src1Color, BlendingFactor.Src1Alpha, BlendingFactor.One, BlendingFactor.Zero);
                if (_kBlend == 2)
                {
                    _gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
                    SetBlend(0f, 1f);
                    DrawScissored(bands, bandCount, s, 0, (uint)_count);

                    if (readsDrawTarget) Barrier();
                    _gl.BlendEquationSeparate(BlendEquationModeEXT.FuncReverseSubtract, BlendEquationModeEXT.FuncAdd);
                    SetBlend(1f, 1f);
                    _gl.Uniform4(_uBlendOpaque, 0f, 0f, 0f, 1f);
                    // The native 16:9 world pass writes depth in the first draw:
                    // the subtractive draw of the same triangles must pass at
                    // equal depth, or subtractive shadows vanish from the bands.
                    if (depthTest) _gl.DepthFunc(DepthFunction.Lequal);
                    DrawScissored(bands, bandCount, s, 0, (uint)_count);
                    if (depthTest) _gl.DepthFunc(DepthFunction.Less);
                }
                else
                {
                    _gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
                    SetBlend(_kBlend switch { 0 => 0.5f, 3 => 0.25f, _ => 1f }, _kBlend == 0 ? 0.5f : 1f);
                    DrawScissored(bands, bandCount, s, 0, (uint)_count);
                }
            }

            if (coarseShading) _glesShadingRate!(0x96A6); // GL_SHADING_RATE_1X1_PIXELS_QCOM
        }

        _gl.Disable(EnableCap.ScissorTest);
        _gl.DepthMask(true);
        if (depthOnly) _gl.ColorMask(true, true, true, true);
        if (rt != null) { rt.Dirty = true; rt.LastDrawFrame = _frame; }
        else if (HdTextures.Active)
            HdTextures.NoteGpuWrite(_kClipX0, _kClipY0, _kClipX1 - _kClipX0 + 1, _kClipY1 - _kClipY0 + 1);
        _count = 0;
        _batchHdPage = -1;
    }

    // Native 16:9 flushes several batches per frame. On Adreno, rewriting the
    // 8 MB stream buffer while an earlier batch of the same frame still uses it
    // makes the driver allocate and copy a whole new 8 MB store each time, then
    // wait on the GPU (#67: ~140 fps in 4:3 fell to ~43 fps in 16:9). Respecify
    // exactly the batch instead: the driver orphans the old store, no copy.
    // Mesa's d3d12 driver (WSL) behaves the same with every Crash frame's ~240
    // batches: N. Sanity Beach drew 13/s with 55 ms of GPU work, 30/s after.
    // Windows drivers handle the in-place rewrite fine, so keep it there.
    unsafe void UploadBatchVertices()
    {
        if (!_gles && OperatingSystem.IsWindows())
        {
            _gl.BufferSubData<GlVertex>(BufferTargetARB.ArrayBuffer, 0, _verts.AsSpan(0, _count));
            return;
        }
        fixed (GlVertex* data = _verts)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_count * sizeof(GlVertex)), data,
                BufferUsageARB.StreamDraw);
    }

    bool BatchSamplesVram()
    {
        for (int i = 0; i < _count; i += 3)
            if ((_verts[i].Texpage & 0x8000) == 0)
                return true;
        return false;
    }

    void SetBlend(float src, float dst) => _gl.Uniform4(_uBlend, src, src, src, dst);

    // Prefer the driver's texture barrier (core on desktop GL 4.5, otherwise the
    // NV/EXT extension). It resolves the PS1 VRAM feedback dependency without
    // stalling the CPU after every batch. Flush is a conservative fallback for
    // drivers without any of them.
    void Barrier()
    {
        if (!_gles && CoreTextureBarrier)
            _vram.Barrier();
        else if (_glesTextureBarrier != null)
            _glesTextureBarrier();
        else
            _gl.Flush();
    }

    public void Present(in HleDispEnv disp) => PresentDisplay(disp.X, disp.Y, disp.W, disp.H, disp.Rgb24);

    public unsafe (uint tex, int w, int h, float aspect) PresentDisplay(int dispX, int dispY, int w, int h, bool rgb24 = false, int outW = 0, int outH = 0)
    {
        if (!Ready || w <= 0 || h <= 0) return (0, 0, 0, GpuHle.OutputAspect);
        _classifyValid = false;
        _frame++;
        Flush();

        for (int i = 0; i < _rts.Length; i++)
        {
            if (_rts[i] is not { } rt) continue;
            if (_frame - rt.LastDrawFrame > 300)
            {
                // Preserve deferred display-RT contents before recycling the
                // texture. Texture feedback, VRAM copies and CPU reads already
                // write back on demand; presenting alone does not need a full
                // high-resolution copy into the monolithic VRAM texture.
                if (rt.Dirty) Writeback(rt);
                rt.Destroy(_gl);
                _rts[i] = null;
            }
        }

        GlDisplayRt? src = null;
        if (!rgb24)
            foreach (var rt in _rts)
            {
                // A dirty RT is the authoritative framebuffer even when a static
                // scene has not submitted new geometry for several frames.
                if (rt == null || (!rt.Dirty && _frame - rt.LastDrawFrame > 4)) continue;
                if (dispX < rt.X || dispY < rt.Y || dispX + w > rt.X + rt.W || dispY + h > rt.Y + rt.H) continue;
                if (src == null || rt.LastDrawFrame > src.LastDrawFrame) src = rt;
            }

        // Only show side margins while they were filled this frame. Otherwise present
        // the 4:3 core alone (clean black pillars) — avoids flickering stale gutter pixels.
        bool showWide = GpuHle.ShouldPresentWide(src is { Margin: > 0 }, src is { HasWideWorld: true });
        int w1x = showWide ? w + src!.Margin * 2 : w;
        int h1x = h;
        float aspect = showWide ? GpuHle.WideAspect : GpuHle.OutputAspect;
        _presentNativeH = h1x;
        _presentAspect = aspect;

        int presentScale = GlVram.Scale;
        int fbW = w1x * presentScale;
        int fbH = h1x * presentScale;
        if (outW > 0 && outH > 0)
        {
            // Never rasterize the intermediate presentation texture above the
            // number of pixels the output surface can actually display. The
            // internal render targets remain true 1/2/4/8x, so this only removes
            // a redundant 4K pass before Android downsamples to its 1080p panel.
            int visibleW = outW;
            int visibleH = Math.Max(1, (int)MathF.Round(visibleW / aspect));
            if (visibleH > outH)
            {
                visibleH = outH;
                visibleW = Math.Max(1, (int)MathF.Round(visibleH * aspect));
            }
            if ((long)visibleW * visibleH < (long)fbW * fbH)
            {
                fbW = visibleW;
                fbH = visibleH;
            }
        }
        // Nearest when native scale, or when the player asked for crisp pixels.
        bool nearest = presentScale <= 1 || GpuHle.PresentNearest;
        EnsurePresentSize(fbW, fbH, nearest);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _presentFbo);
        _gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.Blend);
        _gl.Disable(EnableCap.ScissorTest);
        _gl.Disable(EnableCap.CullFace);

        _gl.UseProgram(rgb24 ? _progPresent24 : _progPresent);
        _gl.BindVertexArray(_presentVao);
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2D, src?.Tex ?? _vram.Texture);
        if (rgb24)
        {
            _gl.Uniform2(_uPresent24Origin, (float)dispX, dispY);
            _gl.Uniform2(_uPresent24Size, (float)w, h);
        }
        else if (src != null)
        {
            int ox, ow, texW;
            if (showWide)
            {
                // Full wide RT including side margins (extra FOV).
                ox = 0;
                ow = src.Wide1x;
                texW = src.Wide1x;
            }
            else if (src.Margin > 0)
            {
                // Wide RT exists but WideFov off: crop to 4:3 core only.
                ox = src.Margin + dispX - src.X;
                ow = w;
                texW = src.Wide1x;
            }
            else
            {
                ox = dispX - src.X;
                ow = w;
                texW = src.W;
            }
            _gl.Uniform2(_uPresentOrigin, (float)ox, dispY - src.Y);
            _gl.Uniform2(_uPresentSize, (float)ow, h1x);
            _gl.Uniform2(_uPresentTexSize, (float)texW, src.H);
        }
        else
        {
            _gl.Uniform2(_uPresentOrigin, (float)dispX, dispY);
            _gl.Uniform2(_uPresentSize, (float)w, h);
            _gl.Uniform2(_uPresentTexSize, (float)VramShadow.Width, VramShadow.Height);
        }
        _gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);

        // Uncapped pacing re-presents the same image between game draws. Only
        // publish stats for presents that carried new geometry, or the HUD reads 0.
        if (_frameFlushes > 0)
        {
            DrawnFrames++;
            LastFrameFlushes = _frameFlushes;
            LastFrameWritebacks = _frameWritebacks;
            LastFrameVertices = _frameVertices;
            LastFrameCpuReads = _frameCpuReads;
            _frameCpuReads = 0;
            _frameFlushes = 0;
            _frameWritebacks = 0;
            _frameVertices = 0;
        }

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        return (_presentTex, fbW, fbH, aspect);
    }

    unsafe void EnsurePresentSize(int w, int h, bool nearest)
    {
        if (w == _presentW && h == _presentH && nearest == _presentNearest) return;
        _gl.BindTexture(TextureTarget.Texture2D, _presentTex);
        _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        var filter = nearest ? GLEnum.Nearest : GLEnum.Linear;
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)filter);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)filter);
        // Some GLES drivers do not refresh an attachment that was connected
        // while its texture still had no storage. Reattach after allocation.
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _presentFbo);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _presentTex, 0);
        _presentW = w; _presentH = h; _presentNearest = nearest;
    }

    /// <summary>The texture <see cref="PresentDisplay"/> renders into.</summary>
    public uint PresentTexture => _presentTex;

    GlCrt? Crt()
    {
        if (_crt == null && !_crtFailed)
        {
            // Built on first use so players who never enable the filter pay nothing.
            var crt = new GlCrt(_gl, _presentVao, _gles);
            if (crt.Init()) _crt = crt;
            else
            {
                crt.Dispose();
                _crtFailed = true;
                LastDiagnostic = "crt: shader build failed";
            }
        }
        return _crt;
    }

    /// <summary>
    /// Run the CRT filter over the last presented frame into a texture of exactly
    /// <paramref name="width"/>×<paramref name="height"/> screen pixels (desktop
    /// output panel). Returns 0 when the filter is unavailable.
    /// </summary>
    public uint RenderCrt(int width, int height)
    {
        if (!Ready || _presentW <= 0 || _presentH <= 0 || width <= 0 || height <= 0 || Crt() is not { } crt)
            return 0;
        uint tex = crt.RenderToTexture(_presentTex, _presentNearest, _presentNativeH, _presentAspect, width, height);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        return tex;
    }

    /// <summary>
    /// Read the high-resolution present target into Android-compatible ARGB pixels.
    /// OpenGL's bottom-left origin is flipped here so callers can upload the result
    /// directly into a Bitmap without another allocation.
    /// </summary>
    public unsafe bool ReadPresentArgb(Span<int> destination)
    {
        var count = _presentW * _presentH;
        if (!Ready || count <= 0 || destination.Length < count) return false;
        var byteCount = count * 4;
        if (_readback.Length < byteCount) _readback = new byte[byteCount];

        // GL_FRAMEBUFFER binds both read and draw targets and is the most
        // consistently supported path on Android GLES drivers.
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _presentFbo);
        fixed (byte* raw = _readback)
            _gl.ReadPixels(0, 0, (uint)_presentW, (uint)_presentH,
                PixelFormat.Rgba, PixelType.UnsignedByte, raw);

        for (var y = 0; y < _presentH; y++)
        {
            // VRAM row zero is the top of the PS1 image but was uploaded at GL
            // row zero (the bottom), so the GL readback is already top-first
            // for Android. Flipping it here would display the game upside down.
            var sourceRow = y * _presentW * 4;
            var targetRow = y * _presentW;
            for (var x = 0; x < _presentW; x++)
            {
                var source = sourceRow + x * 4;
                destination[targetRow + x] = unchecked((int)(0xFF000000u |
                    ((uint)_readback[source] << 16) |
                    ((uint)_readback[source + 1] << 8) |
                    _readback[source + 2]));
            }
        }
        CheckError("readback");
        return true;
    }

    /// <summary>
    /// Composite the high-resolution present texture straight into the current
    /// EGL window surface. This is Android's fast path: no glReadPixels, managed
    /// pixel conversion, Bitmap allocation, or CPU-to-GPU upload.
    /// </summary>
    public void PresentToDefaultFramebuffer(int surfaceWidth, int surfaceHeight, float aspect)
    {
        if (!Ready || _presentTex == 0 || surfaceWidth <= 0 || surfaceHeight <= 0)
            return;

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        _gl.Viewport(0, 0, (uint)surfaceWidth, (uint)surfaceHeight);
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.Blend);
        _gl.Disable(EnableCap.ScissorTest);
        _gl.Disable(EnableCap.CullFace);
        // Magenta makes the EGL surface/viewport visible while validating the
        // direct Android presentation path; the final build restores black.
        _gl.ClearColor(0f, 0f, 0f, 1f);
        _gl.Clear(ClearBufferMask.ColorBufferBit);

        var fitted = DisplayLayout.Fit(
            surfaceWidth, surfaceHeight, aspect, _presentNativeH, GpuHle.IntegerScale);
        int targetWidth = Math.Clamp((int)MathF.Round(fitted.Width), 1, surfaceWidth);
        int targetHeight = Math.Clamp((int)MathF.Round(fitted.Height), 1, surfaceHeight);
        int targetX = (surfaceWidth - targetWidth) / 2;
        int targetY = (surfaceHeight - targetHeight) / 2;

        // The window surface is bottom-up, which matches crtemu's own orientation.
        if (GpuHle.CrtFilter && Crt() is { } crt)
        {
            crt.Render(_presentTex, _presentNearest, _presentNativeH, aspect,
                0, targetX, targetY, targetWidth, targetHeight, flipY: false);
            return;
        }

        _gl.Viewport(targetX, targetY, (uint)targetWidth, (uint)targetHeight);

        _gl.UseProgram(_progPresent);
        _gl.BindVertexArray(_presentVao);
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2D, _presentTex);
        // The PS1's top row lives at GL texture row zero. Flip only during this
        // final GPU pass so the Android surface receives conventional top-down video.
        _gl.Uniform2(_uPresentOrigin, 0f, (float)_presentH);
        _gl.Uniform2(_uPresentSize, (float)_presentW, (float)-_presentH);
        _gl.Uniform2(_uPresentTexSize, (float)_presentW, (float)_presentH);
        _gl.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
    }

    void CheckError(string stage)
    {
        var error = _gl.GetError();
        if (error != GLEnum.NoError)
            LastDiagnostic = $"{stage}: {error}";
    }

    public void Dispose()
    {
        foreach (var rt in _rts) rt?.Destroy(_gl);
        foreach (var t in _hdPages) if (t != 0) _gl.DeleteTexture(t);
        _hdPages = [];
        HdTextures.ResetGpu();
        _crt?.Dispose();
        _vram.Dispose();
        if (_vbo != 0) _gl.DeleteBuffer(_vbo);
        if (_presentVbo != 0) _gl.DeleteBuffer(_presentVbo);
        if (_vao != 0) _gl.DeleteVertexArray(_vao);
        if (_presentVao != 0) _gl.DeleteVertexArray(_presentVao);
        if (_progPrim != 0) _gl.DeleteProgram(_progPrim);
        if (_progPrimFast != 0) _gl.DeleteProgram(_progPrimFast);
        if (_progPresent != 0) _gl.DeleteProgram(_progPresent);
        if (_progPresent24 != 0) _gl.DeleteProgram(_progPresent24);
        if (_presentTex != 0) _gl.DeleteTexture(_presentTex);
        if (_presentFbo != 0) _gl.DeleteFramebuffer(_presentFbo);
    }
}
