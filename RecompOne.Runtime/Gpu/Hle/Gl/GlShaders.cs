using Silk.NET.OpenGL;

namespace RecompOne.Runtime.Hle;

public enum GlesFramebufferFetchPath
{
    None,
    Ext,
    Arm,
}

internal static class GlShaders
{
    /// <summary>
    /// GLSL ES version for GLES contexts: 320 on Android, the context's own
    /// version for the desktop ES fallback (#167; Raspberry Pi stops at ES 3.1).
    /// The shaders only use ES 3.0 features.
    /// </summary>
    public static int EsVersion { get; set; } = 320;

    public const string FullscreenVs = """
        #version 330 core
        layout(location = 0) in vec2 aPos;
        out vec2 vUv;
        void main() {
            vUv = aPos * 0.5 + 0.5;
            gl_Position = vec4(aPos, 0.0, 1.0);
        }
        """;

    public const string PresentFs = """
        #version 330 core
        in vec2 vUv;
        uniform sampler2D uVram;
        uniform vec2 uOrigin;
        uniform vec2 uSize;
        uniform vec2 uTexSize;
        out vec4 oColor;
        void main() {
            vec2 t = (uOrigin + vUv * uSize) / uTexSize;
            // Source texels behind one output pixel. A high internal resolution on
            // a smaller window must average them: keeping one and dropping the rest
            // lets subpixel motion (dejitter) shimmer through fine distant detail.
            vec2 span = vec2(abs(dFdx(t).x), abs(dFdy(t).y));
            ivec2 n = clamp(ivec2(ceil(span * vec2(textureSize(uVram, 0)) - 0.01)), ivec2(1), ivec2(8));
            if (n.x * n.y == 1) {
                oColor = vec4(texture(uVram, t).rgb, 1.0);
                return;
            }
            vec2 stepUv = span / vec2(n);
            vec2 first = t - 0.5 * span + 0.5 * stepUv;
            vec3 sum = vec3(0.0);
            for (int y = 0; y < n.y; y++)
                for (int x = 0; x < n.x; x++)
                    sum += texture(uVram, first + stepUv * vec2(float(x), float(y))).rgb;
            oColor = vec4(sum / float(n.x * n.y), 1.0);
        }
        """;

    public const string Present24Fs = """
        #version 330 core
        in vec2 vUv;
        uniform sampler2D uVram;
        uniform vec2 uOrigin;
        uniform vec2 uSize;
        uniform int uScale;
        out vec4 oColor;

        int u5(float f) { return int(floor(f * 31.0 + 0.5)); }
        int texel16(int lin) {
            vec4 p = texelFetch(uVram, ivec2((lin & 1023) * uScale, ((lin >> 10) & 511) * uScale), 0);
            return u5(p.r) | (u5(p.g) << 5) | (u5(p.b) << 10) | (int(ceil(p.a)) << 15);
        }
        int byteAt(int b) {
            int t = texel16(b >> 1);
            return (b & 1) == 0 ? (t & 0xff) : ((t >> 8) & 0xff);
        }
        void main() {
            int px = int(floor(vUv.x * uSize.x));
            int py = int(floor(vUv.y * uSize.y));
            int ty = int(uOrigin.y) + py;
            int base = (ty * 1024 + int(uOrigin.x)) * 2 + px * 3;
            oColor = vec4(float(byteAt(base)) / 255.0, float(byteAt(base + 1)) / 255.0,
                          float(byteAt(base + 2)) / 255.0, 1.0);
        }
        """;

    public const string PrimVs = """
        #version 330 core
        layout(location = 0) in vec2  inPos;
        layout(location = 1) in uint  inColor;
        layout(location = 2) in int   inClut;
        layout(location = 3) in int   inTexpage;
        layout(location = 4) in vec2  inUV;
        layout(location = 5) in float inInvZ;

        out vec4 vColor;
        out vec2 vUV;
        out float vInvZ;
        flat out ivec2 clutBase;
        flat out ivec2 pageBase;
        flat out int   texMode;
        flat out int   vDither;
        flat out int   vSemiTrans;
        flat out int   vBlendMode;

        uniform vec2 uVertexOffset;
        uniform vec2 uPosBias;
        uniform vec2 uFbInv;

        void main() {
            vec2 p = (inPos + uVertexOffset + uPosBias) * uFbInv - 1.0;
            // Keep the entire near-clipped Crash world inside the usable depth
            // range. A scale of 256 collapsed Z=near..256 to exactly zero, so
            // unrelated close polygons became equal and allocation order won.
            float depth = inInvZ > 0.0 ? 1.0 - clamp(inInvZ * 64.0, 0.0, 1.0) : 0.5;
            gl_Position = vec4(p, depth * 2.0 - 1.0, 1.0);

            vColor = vec4(float(inColor & 0xFFu), float((inColor >> 8) & 0xFFu), float((inColor >> 16) & 0xFFu), 0.0) / 255.0;
            vDither = (inTexpage >> 10) & 1;
            vSemiTrans = (inTexpage >> 12) & 1;
            vBlendMode = (inTexpage >> 13) & 3;
            vInvZ = inInvZ;

            if ((inTexpage & 0x8000) != 0) {
                texMode = 4;
            } else if ((inTexpage & 0x800) != 0) {
                // HD replacement: inUV is already in atlas texels (HdTextures).
                texMode = 5;
                vUV = inUV;
            } else {
                texMode = (inTexpage >> 7) & 3;
                vUV = inUV;
                pageBase = ivec2((inTexpage & 0xf) * 64, ((inTexpage >> 4) & 1) * 256);
                clutBase = ivec2((inClut & 0x3f) * 16, (inClut >> 6) & 0x1ff);
            }
        }
        """;

    public const string PrimFs = """
        #version 330 core
        in vec4 vColor;
        in vec2 vUV;
        in float vInvZ;
        flat in ivec2 clutBase;
        flat in ivec2 pageBase;
        flat in int   texMode;
        flat in int   vDither;
        flat in int   vSemiTrans;
        flat in int   vBlendMode;

        #ifdef GLES_FRAMEBUFFER_FETCH_EXT
        layout(location = 0) inout vec4 FragColor;
        #elif defined(GLES_FRAMEBUFFER_FETCH_ARM)
        layout(location = 0) out vec4 FragColor;
        #elif defined(GLES_OPAQUE_ONLY)
        layout(location = 0) out vec4 FragColor;
        #else
        layout(location = 0, index = 0) out vec4 FragColor;
        layout(location = 0, index = 1) out vec4 BlendColor;
        #endif

        uniform sampler2D uVram;
        uniform sampler2D uDest;
        uniform sampler2D uHd;
        uniform ivec4 uTexWindow;
        uniform vec4  uBlend;
        uniform vec4  uBlendOpaque = vec4(1.0, 1.0, 1.0, 0.0);
        uniform float uSetMask;
        uniform int   uCheckMask;
        uniform int   uScale;
        uniform int   uFilterMode;
        uniform float uFilterStrength;
        uniform int   uDedither;
        uniform int   uScaledDither;
        uniform vec2  uPosBias;
        uniform int   uWideMode;
        uniform vec2  uWideCore;

        const int ditherTbl[16] = int[16](
            -4,  0, -3,  1,
             2, -2,  3, -1,
            -3,  1, -4,  0,
             3, -1,  2, -2 );

        int u5(float f) { return int(floor(f * 31.0 + 0.5)); }
        vec4 fetch(ivec2 c) { return texelFetch(uVram, (c & ivec2(1023, 511)) * uScale, 0); }
        int fetch16(ivec2 c) {
            vec4 p = fetch(c);
            return u5(p.r) | (u5(p.g) << 5) | (u5(p.b) << 10) | (int(ceil(p.a)) << 15);
        }
        vec3 quant5(ivec3 c8) {
            // Dedither = true-color: keep 8-bit, no ordered dither.
            // (Old path skipped dither but still crushed to 5-bit into an RGB555 RT,
            //  which made edges shimmer when the camera moved.)
            if (uDedither != 0)
                return clamp(vec3(c8), 0.0, 255.0) / 255.0;
            if (vDither != 0) {
                // Scaled: one dither cell per PS1 pixel, as on hardware.
                // Unscaled: one per internal pixel, finer above 1x.
                ivec2 vp = uScaledDither != 0
                    ? ivec2(floor(gl_FragCoord.xy / float(uScale) - uPosBias))
                    : ivec2(floor(gl_FragCoord.xy - uPosBias * float(uScale)));
                c8 = clamp(c8 + ditherTbl[(vp.y & 3) * 4 + (vp.x & 3)], 0, 255);
            }
            return vec3(min(c8 >> 3, 31)) / 31.0;
        }

        ivec2 wrapUv(ivec2 uv) {
            uv = (uv & uTexWindow.xy) | uTexWindow.zw;
            return uv & ivec2(0xff);
        }

        bool isTransparent(vec4 t) {
            return t.rgb == vec3(0.0) && t.a < 0.5;
        }

        vec4 sampleNearest(ivec2 uv) {
            uv = wrapUv(uv);
            if (texMode == 0) {
                int s = fetch16(ivec2(pageBase.x + (uv.x >> 2), pageBase.y + uv.y));
                int idx = (s >> ((uv.x & 3) << 2)) & 0xf;
                return fetch(ivec2(clutBase.x + idx, clutBase.y));
            }
            if (texMode == 1) {
                int s = fetch16(ivec2(pageBase.x + (uv.x >> 1), pageBase.y + uv.y));
                int idx = (s >> ((uv.x & 1) << 3)) & 0xff;
                return fetch(ivec2(clutBase.x + idx, clutBase.y));
            }
            return fetch(ivec2(pageBase.x + uv.x, pageBase.y + uv.y));
        }

        // Keep bilinear taps inside the same 16x16 UV cell. Crash packs unrelated
        // tiles in VRAM; crossing the boundary pulls green/junk and draws a grid.
        ivec2 tileTap(ivec2 base, ivec2 off) {
            ivec2 t = base + off;
            if ((base.x >> 4) != (t.x >> 4) || (base.y >> 4) != (t.y >> 4))
                return base;
            return t;
        }

        vec4 sampleBilinearF(vec2 uvf, vec2 f) {
            ivec2 i00 = ivec2(floor(uvf));
            vec4 c00 = sampleNearest(i00);
            vec4 c10 = sampleNearest(tileTap(i00, ivec2(1, 0)));
            vec4 c01 = sampleNearest(tileTap(i00, ivec2(0, 1)));
            vec4 c11 = sampleNearest(tileTap(i00, ivec2(1, 1)));

            // Skip transparent PS1 key color so sprite edges don't go muddy.
            float w00 = (1.0 - f.x) * (1.0 - f.y) * (isTransparent(c00) ? 0.0 : 1.0);
            float w10 = f.x * (1.0 - f.y) * (isTransparent(c10) ? 0.0 : 1.0);
            float w01 = (1.0 - f.x) * f.y * (isTransparent(c01) ? 0.0 : 1.0);
            float w11 = f.x * f.y * (isTransparent(c11) ? 0.0 : 1.0);
            float wsum = w00 + w10 + w01 + w11;
            if (wsum < 1e-4) return vec4(0.0);

            return (c00 * w00 + c10 * w10 + c01 * w01 + c11 * w11) / wsum;
        }

        vec4 sampleBilinear(vec2 uvf) {
            return sampleBilinearF(uvf, fract(uvf));
        }

        vec4 sampleSharpBilinear(vec2 uvf) {
            // Pull weights toward texel centers - less soap than plain bilinear.
            vec2 f = fract(uvf);
            f = clamp((f - 0.5) * 2.0 + 0.5, 0.0, 1.0);
            return sampleBilinearF(uvf, f);
        }

        vec4 sampleSoftSmooth(vec2 uvf) {
            // Soften bilinear weights (no 3x3 - that bled across atlas seams).
            vec2 f = fract(uvf);
            f = f * f * (3.0 - 2.0 * f);
            return sampleBilinearF(uvf, f);
        }

        vec4 applyFilter(vec2 uv, vec4 nearest, float strength) {
            if (uFilterMode == 0 || strength <= 0.001) return nearest;
            vec4 filtered = nearest;
            if (uFilterMode == 1)
                filtered = sampleBilinear(uv);
            else if (uFilterMode == 2)
                filtered = sampleSharpBilinear(uv);
            else if (uFilterMode == 3)
                filtered = sampleSoftSmooth(uv);
            if (isTransparent(filtered)) return nearest;
            return mix(nearest, filtered, clamp(strength, 0.0, 1.0));
        }

        vec4 blendFactors(bool stp) {
        #ifdef GLES_UNIFIED_BLEND
            if (vSemiTrans == 0 || !stp) return vec4(1.0);
            if (vBlendMode == 0) return vec4(0.5, 0.5, 0.5, 0.5);
            if (vBlendMode == 3) return vec4(0.25, 0.25, 0.25, 0.0);
            return vec4(1.0, 1.0, 1.0, 0.0);
        #else
            return stp ? uBlend : uBlendOpaque;
        #endif
        }

        vec4 outputColor(vec4 source, bool stp) {
        #ifdef GLES_FRAMEBUFFER_FETCH
            if (vSemiTrans == 0 || !stp) return source;
            vec3 destination = GLES_DESTINATION_COLOR.rgb;
            vec3 blended;
            if (vBlendMode == 0)
                blended = (destination + source.rgb) * 0.5;
            else if (vBlendMode == 1)
                blended = destination + source.rgb;
            else if (vBlendMode == 2)
                blended = destination - source.rgb;
            else
                blended = destination + source.rgb * 0.25;
            return vec4(clamp(blended, 0.0, 1.0), source.a);
        #elif defined(GLES_OPAQUE_ONLY)
            return source;
        #else
            BlendColor = blendFactors(stp);
            return source;
        #endif
        }

        void main() {
            if (uWideMode == 1) {
                // Safety net: side-band draws scissor to the margins. Do not
                // rely on this discard for the 4:3 core — it kills mobile fill.
                float x1 = gl_FragCoord.x / float(uScale);
                if (x1 >= uWideCore.x && x1 < uWideCore.y) discard;
            }
        #ifdef GLES_FRAMEBUFFER_FETCH
            if (uCheckMask != 0 && GLES_DESTINATION_COLOR.a >= 0.5) discard;
        #else
            if (uCheckMask != 0 && texelFetch(uDest, ivec2(gl_FragCoord.xy), 0).a >= 0.5) discard;
        #endif

            if (texMode == 4) {
                FragColor = outputColor(
                    vec4(quant5(ivec3(vColor.rgb * 255.0 + 0.5)), uSetMask), true);
                return;
            }

            if (texMode == 5) {
                // HD replacement. Alpha: < 0.25 transparent, < 0.75 STP (semi), else opaque.
                vec4 hd = uFilterMode != 0
                    ? texture(uHd, vUV / vec2(textureSize(uHd, 0)))
                    : texelFetch(uHd, ivec2(floor(vUV)), 0);
                if (hd.a < 0.25) discard;
                bool hdStp = hd.a < 0.75;
                ivec3 h8;
                if (uDedither != 0) {
                    h8 = ivec3(hd.rgb * 255.0 * vec3(vColor.rgb * 255.0) / 128.0 + 0.5);
                } else {
                    ivec3 t8 = ivec3(hd.rgb * 31.0 + 0.5) << 3;
                    h8 = (t8 * ivec3(vColor.rgb * 255.0 + 0.5)) >> 7;
                }
                FragColor = outputColor(vec4(quant5(h8), max(hdStp ? 1.0 : 0.0, uSetMask)), hdStp);
                return;
            }

            // Affine UVs (PS1). Perspective path disabled — unstable GTE Z matching.
            vec2 uv = vUV;

            int rawU = dFdx(uv.x) < 0.0 ? int(ceil(uv.x - 0.0001)) : int(floor(uv.x + 0.0001));
            int rawV = dFdy(uv.y) < 0.0 ? int(ceil(uv.y - 0.0001)) : int(floor(uv.y + 0.0001));
            vec4 nearest = sampleNearest(ivec2(rawU, rawV));
            if (isTransparent(nearest)) discard;

            vec4 texel = applyFilter(uv, nearest, uFilterStrength);
            ivec3 c8;
            if (uDedither != 0) {
                vec3 t8 = texel.rgb * 255.0;
                c8 = ivec3(t8 * vec3(vColor.rgb * 255.0) / 128.0 + 0.5);
            } else {
                ivec3 t8 = ivec3(texel.rgb * 31.0 + 0.5) << 3;
                c8 = (t8 * ivec3(vColor.rgb * 255.0 + 0.5)) >> 7;
            }
            FragColor = outputColor(
                vec4(quant5(c8), max(texel.a, uSetMask)), texel.a >= 0.5);
        }
        """;

    public static uint Build(GL gl, string vsSrc, string fsSrc, string name, bool gles = false,
        GlesFramebufferFetchPath framebufferFetch = GlesFramebufferFetchPath.None,
        bool opaqueOnly = false)
    {
        uint vs = CompileStage(gl, ShaderType.VertexShader, AdaptSource(vsSrc, gles, framebufferFetch, opaqueOnly), name);
        uint fs = CompileStage(gl, ShaderType.FragmentShader, AdaptSource(fsSrc, gles, framebufferFetch, opaqueOnly), name);
        if (vs == 0 || fs == 0) return 0;

        uint prog = gl.CreateProgram();
        gl.AttachShader(prog, vs);
        gl.AttachShader(prog, fs);
        gl.LinkProgram(prog);
        gl.GetProgram(prog, ProgramPropertyARB.LinkStatus, out int ok);
        if (ok == 0)
        {
            Console.WriteLine($"[GlBackend] link failed ({name}): {gl.GetProgramInfoLog(prog)}");
            gl.DeleteProgram(prog);
            prog = 0;
        }
        gl.DeleteShader(vs);
        gl.DeleteShader(fs);
        return prog;
    }

    static string Ascii(string s)
    {
        var a = s.ToCharArray();
        for (int i = 0; i < a.Length; i++) if (a[i] > 0x7F) a[i] = ' ';
        return new string(a);
    }

    static string AdaptSource(string source, bool gles, GlesFramebufferFetchPath framebufferFetch,
        bool opaqueOnly)
    {
        if (!gles) return source;

        var header = $"#version {EsVersion} es";
        if (source.Contains("index = 1", StringComparison.Ordinal))
            header += opaqueOnly
                ? "\n#define GLES_OPAQUE_ONLY 1"
                : framebufferFetch switch
            {
                GlesFramebufferFetchPath.Ext =>
                    "\n#extension GL_EXT_shader_framebuffer_fetch : require" +
                    "\n#define GLES_FRAMEBUFFER_FETCH 1" +
                    "\n#define GLES_FRAMEBUFFER_FETCH_EXT 1" +
                    "\n#define GLES_DESTINATION_COLOR FragColor",
                GlesFramebufferFetchPath.Arm =>
                    "\n#extension GL_ARM_shader_framebuffer_fetch : require" +
                    "\n#define GLES_FRAMEBUFFER_FETCH 1" +
                    "\n#define GLES_FRAMEBUFFER_FETCH_ARM 1" +
                    "\n#define GLES_DESTINATION_COLOR gl_LastFragColorARM",
                _ => "\n#extension GL_EXT_blend_func_extended : require",
            };
        header += "\n#define GLES_UNIFIED_BLEND 1\nprecision highp float;\nprecision highp int;";
        return source
            .Replace("#version 330 core", header, StringComparison.Ordinal)
            .Replace("uniform vec4  uBlendOpaque = vec4(1.0, 1.0, 1.0, 0.0);",
                "uniform vec4  uBlendOpaque;", StringComparison.Ordinal);
    }

    static uint CompileStage(GL gl, ShaderType type, string src, string name)
    {
        uint sh = gl.CreateShader(type);
        gl.ShaderSource(sh, Ascii(src));
        gl.CompileShader(sh);
        gl.GetShader(sh, ShaderParameterName.CompileStatus, out int ok);
        if (ok == 0)
        {
            Console.WriteLine($"[GlBackend] compile failed ({name} {type}) {gl.GetShaderInfoLog(sh)}");
            gl.DeleteShader(sh);
            return 0;
        }
        return sh;
    }
}
