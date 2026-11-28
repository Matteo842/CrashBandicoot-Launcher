using Android.Content;
using Android.Graphics;
using Android.Views;
using Path = Android.Graphics.Path;

namespace CrashBandicoot.AndroidRuntime;

/// <summary>
/// One row of <see cref="AndroidPauseMenu"/>, drawn like the desktop pause card
/// (CrashUi.Row): Bungee label, vector icon in the gutter (dark gray idle, colored
/// and animated when selected), Wumpa fade highlight with a left bar. The leave row is red.
/// </summary>
sealed class PauseRowView : View
{
    public enum Icon { Resume, SaveState, LoadState, Settings, Map, Leave }

    static readonly Color Sand = Color.Rgb(244, 228, 188);
    static readonly Color Muted = Color.Rgb(176, 166, 140);
    static readonly Color Disabled = Color.Argb(153, 122, 117, 104);
    static readonly Color Wumpa = Color.Rgb(255, 138, 0);
    static readonly Color WumpaHot = Color.Rgb(255, 176, 32);
    static readonly Color Danger = Color.Rgb(255, 72, 56);
    static readonly Color MarkRed = Color.Rgb(224, 24, 24);
    static readonly Color IconIdle = Color.Rgb(96, 94, 86);
    static readonly Color IconIdleDark = Color.Rgb(74, 72, 66);
    static readonly Color IconIdleDeep = Color.Rgb(46, 44, 40);
    static readonly Color IconOff = Color.Argb(179, 64, 62, 56);
    static readonly Color Go = Color.Rgb(96, 208, 72);
    static readonly Color Steel = Color.Rgb(184, 192, 202);
    static readonly Color MapLight = Color.Rgb(236, 208, 152);
    static readonly Color MapDark = Color.Rgb(204, 168, 108);
    static readonly Color MapTrail = Color.Rgb(120, 62, 20);

    readonly Icon _icon;
    readonly string _label;
    readonly string? _tag;
    readonly Typeface _labelFont;
    readonly Typeface _tagFont;
    readonly float _dp;
    readonly Paint _fill = new(PaintFlags.AntiAlias);
    readonly Paint _stroke = new(PaintFlags.AntiAlias);
    readonly Paint _text = new(PaintFlags.AntiAlias);
    readonly Path _path = new();
    bool _hot;
    float _t;
    float _phase;
    long _last;

    public PauseRowView(Context context, Icon icon, string label, string? tag, Typeface labelFont, Typeface tagFont)
        : base(context)
    {
        _icon = icon;
        _label = label.TrimEnd('.').ToUpperInvariant();
        _tag = tag;
        _labelFont = labelFont;
        _tagFont = tagFont;
        _dp = context.Resources?.DisplayMetrics?.Density ?? 1f;
        _fill.SetStyle(Paint.Style.Fill);
        _stroke.SetStyle(Paint.Style.Stroke);
        _stroke.StrokeCap = Paint.Cap.Butt;
        _stroke.StrokeJoin = Paint.Join.Miter;
        Clickable = true;
        Focusable = false;
    }

    /// <summary>Selected (pad cursor or last touched). Eases in like the desktop hover.</summary>
    public bool Hot
    {
        get => _hot;
        set
        {
            if (_hot == value) return;
            _hot = value;
            PostInvalidateOnAnimation();
        }
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        long now = Java.Lang.JavaSystem.NanoTime();
        float dt = _last == 0 ? 0f : Math.Min((now - _last) / 1e9f, 0.1f);
        bool hot = _hot && Enabled;
        _t = hot ? Math.Min(1f, _t + dt * 12f) : Math.Max(0f, _t - dt * 12f);
        _phase = (_phase + dt * _t) % 3600f;

        float w = Width, h = Height;
        float size = 20f * _dp; // desktop row font px; icon and gutter scale with it
        float t = Enabled ? _t : 0f;
        bool danger = _icon == Icon.Leave;
        var accent = danger ? Danger : Wumpa;
        var accentHot = danger ? Danger : WumpaHot;

        if (t > 0.01f)
        {
            _fill.SetShader(new LinearGradient(0, 0, w, 0,
                WithAlpha(accent, 0.24f * t), WithAlpha(accent, 0f), Shader.TileMode.Clamp!));
            canvas.DrawRect(0, 0, w, h, _fill);
            _fill.SetShader(null);
            _fill.Color = WithAlpha(accentHot, t);
            canvas.DrawRect(0, 0, 3f * _dp, h, _fill);
        }

        float cx = size * 0.72f, cy = h * 0.5f, r = size * 0.42f;
        DrawIconShape(canvas, cx, cy + 2f * _dp, r, t, shadow: true);
        DrawIconShape(canvas, cx, cy, r, t, shadow: false);

        // Label: Bungee, sand → accent as it eases in, slides 6 dp.
        float textSize = 17f * _dp;
        _text.SetTypeface(_labelFont);
        _text.TextSize = textSize;
        float tagWidth = 0f;
        if (_tag != null)
        {
            _text.SetTypeface(_tagFont);
            _text.TextSize = 13f * _dp;
            tagWidth = _text.MeasureText(_tag) + 14f * _dp;
            _text.SetTypeface(_labelFont);
            _text.TextSize = textSize;
        }
        float x = size * 1.45f + 6f * t * _dp;
        float room = w - x - tagWidth - 4f * _dp;
        float labelWidth = _text.MeasureText(_label);
        if (labelWidth > room && room > 0)
            _text.TextSize = textSize * room / labelWidth;
        var fm = _text.GetFontMetrics()!;
        float baseline = cy - (fm.Ascent + fm.Descent) * 0.5f;
        var color = Enabled ? Lerp(Sand, accentHot, t) : Disabled;
        _text.Color = WithAlpha(Color.Black, 0.7f * color.A / 255f);
        canvas.DrawText(_label, x, baseline + 2f * _dp, _text);
        _text.Color = color;
        canvas.DrawText(_label, x, baseline, _text);

        if (_tag != null)
        {
            _text.SetTypeface(_tagFont);
            _text.TextSize = 13f * _dp;
            _text.Color = Enabled ? Muted : Disabled;
            var tm = _text.GetFontMetrics()!;
            canvas.DrawText(_tag, w - _text.MeasureText(_tag) - 8f * _dp,
                cy - (tm.Ascent + tm.Descent) * 0.5f, _text);
        }

        // Hot icons keep animating (phase); a fading row redraws until it is idle.
        bool animating = hot || _t > 0f;
        _last = animating ? now : 0;
        if (animating) PostInvalidateOnAnimation();
    }

    /// <summary>Port of CrashUi.IconShape; the shadow pass draws only the silhouette.</summary>
    void DrawIconShape(Canvas c, float cx, float cy, float r, float t, bool shadow)
    {
        Color P(Color hot, Color idle) =>
            shadow ? Color.Argb(140, 0, 0, 0) : Enabled ? Lerp(idle, hot, t) : IconOff;
        float X(float v) => cx + v * r;
        float Y(float v) => cy + v * r;
        float phase = _phase;

        switch (_icon)
        {
            case Icon.Resume:
            {
                // Play triangle that pulses, with a fading ghost sliding out behind it.
                float s = 1f + 0.08f * MathF.Sin(phase * 7f) * t;
                const float o = 0.08f;
                if (!shadow && t > 0.01f)
                {
                    float g = o - 0.45f * t;
                    Triangle(c, X(g - 0.6f * s), Y(-0.85f * s), X(g + 0.85f * s), cy,
                        X(g - 0.6f * s), Y(0.85f * s), WithAlpha(Go, 0.3f * t));
                }
                Triangle(c, X(o - 0.6f * s), Y(-0.85f * s), X(o + 0.85f * s), cy,
                    X(o - 0.6f * s), Y(0.85f * s), P(Go, IconIdle));
                break;
            }
            case Icon.SaveState:
            case Icon.LoadState:
            {
                // Arrow into (save) or out of (load) a tray; the arrow bobs when hot.
                var col = P(WumpaHot, IconIdle);
                float th = Math.Max(1.5f, 0.2f * r);
                _path.Reset();
                _path.MoveTo(X(-0.8f), Y(0.3f));
                _path.LineTo(X(-0.8f), Y(0.85f));
                _path.LineTo(X(0.8f), Y(0.85f));
                _path.LineTo(X(0.8f), Y(0.3f));
                _stroke.Color = col;
                _stroke.StrokeWidth = th;
                c.DrawPath(_path, _stroke);
                float bob = 0.16f * MathF.Sin(phase * 8f) * t;
                _stroke.StrokeWidth = th * 1.1f;
                if (_icon == Icon.SaveState)
                {
                    c.DrawLine(cx, Y(-0.95f + bob), cx, Y(0.05f + bob), _stroke);
                    Triangle(c, X(-0.38f), Y(bob), X(0.38f), Y(bob), cx, Y(0.48f + bob), col);
                }
                else
                {
                    c.DrawLine(cx, Y(0.45f + bob), cx, Y(-0.5f + bob), _stroke);
                    Triangle(c, X(0.38f), Y(-0.45f + bob), X(-0.38f), Y(-0.45f + bob), cx, Y(-0.95f + bob), col);
                }
                break;
            }
            case Icon.Settings:
            {
                // Gear that spins while hot and coasts to a stop.
                float a = phase * 2.6f;
                var col = P(Steel, IconIdle);
                const int teeth = 8;
                _fill.Color = col;
                for (int i = 0; i < teeth; i++)
                {
                    float ang = a + i * MathF.Tau / teeth;
                    float dx = MathF.Cos(ang) * r, dy = MathF.Sin(ang) * r;
                    float sx = -dy, sy = dx;
                    _path.Reset();
                    _path.MoveTo(cx + dx * 0.6f - sx * 0.2f, cy + dy * 0.6f - sy * 0.2f);
                    _path.LineTo(cx + dx - sx * 0.13f, cy + dy - sy * 0.13f);
                    _path.LineTo(cx + dx + sx * 0.13f, cy + dy + sy * 0.13f);
                    _path.LineTo(cx + dx * 0.6f + sx * 0.2f, cy + dy * 0.6f + sy * 0.2f);
                    _path.Close();
                    c.DrawPath(_path, _fill);
                }
                _stroke.Color = col;
                _stroke.StrokeWidth = 0.4f * r;
                c.DrawCircle(cx, cy, 0.5f * r, _stroke); // body ring 0.3r..0.7r
                break;
            }
            case Icon.Map:
            {
                // Folded pirate map; when hot the dotted trail marches to a pulsing red X.
                float[] xs = { -0.9f, -0.3f, 0.3f, 0.9f };
                static float Top(int k) => k % 2 == 0 ? -0.72f : -0.88f;
                for (int i = 0; i < 3; i++)
                {
                    _fill.Color = i % 2 == 0 ? P(MapLight, IconIdle) : P(MapDark, IconIdleDark);
                    _path.Reset();
                    _path.MoveTo(X(xs[i]), Y(Top(i)));
                    _path.LineTo(X(xs[i + 1]), Y(Top(i + 1)));
                    _path.LineTo(X(xs[i + 1]), Y(Top(i + 1) + 1.6f));
                    _path.LineTo(X(xs[i]), Y(Top(i) + 1.6f));
                    _path.Close();
                    c.DrawPath(_path, _fill);
                }
                if (shadow) break;

                _fill.Color = P(MapTrail, IconIdleDeep);
                float p0x = -0.62f, p0y = 0.5f, p1x = -0.2f, p1y = -0.7f, p2x = 0.48f, p2y = -0.18f;
                const int dots = 5;
                float march = phase * 1.5f % 1f;
                for (int k = 0; k < dots; k++)
                {
                    float u = (k + march) / dots * 0.8f;
                    float qx = (1 - u) * (1 - u) * p0x + 2 * (1 - u) * u * p1x + u * u * p2x;
                    float qy = (1 - u) * (1 - u) * p0y + 2 * (1 - u) * u * p1y + u * u * p2y;
                    c.DrawCircle(X(qx), Y(qy), Math.Max(1f, 0.08f * r), _fill);
                }
                float xr = 0.2f * (1f + 0.3f * MathF.Sin(phase * 8f) * t);
                _stroke.Color = P(MarkRed, IconIdleDeep);
                _stroke.StrokeWidth = Math.Max(1.5f, 0.14f * r);
                c.DrawLine(X(p2x - xr), Y(p2y - xr), X(p2x + xr), Y(p2y + xr), _stroke);
                c.DrawLine(X(p2x - xr), Y(p2y + xr), X(p2x + xr), Y(p2y - xr), _stroke);
                break;
            }
            case Icon.Leave:
            {
                // Red X: quarter turn as the selection eases in, then a light pulse.
                float a = t * MathF.PI * 0.5f;
                float s = 1f + 0.1f * MathF.Sin(phase * 9f) * t;
                var col = P(Danger, IconIdle);
                float th = Math.Max(2f, 0.3f * r);
                _stroke.Color = col;
                _stroke.StrokeWidth = th;
                _stroke.StrokeCap = Paint.Cap.Round;
                for (int i = 0; i < 2; i++)
                {
                    float ang = a + MathF.PI * 0.25f + i * MathF.PI * 0.5f;
                    float dx = MathF.Cos(ang) * 0.75f * r * s, dy = MathF.Sin(ang) * 0.75f * r * s;
                    c.DrawLine(cx - dx, cy - dy, cx + dx, cy + dy, _stroke);
                }
                _stroke.StrokeCap = Paint.Cap.Butt;
                break;
            }
        }
    }

    void Triangle(Canvas c, float x0, float y0, float x1, float y1, float x2, float y2, Color color)
    {
        _path.Reset();
        _path.MoveTo(x0, y0);
        _path.LineTo(x1, y1);
        _path.LineTo(x2, y2);
        _path.Close();
        _fill.Color = color;
        c.DrawPath(_path, _fill);
    }

    static Color WithAlpha(Color c, float alpha) =>
        Color.Argb((int)(Math.Clamp(alpha, 0f, 1f) * 255f + 0.5f), c.R, c.G, c.B);

    static Color Lerp(Color a, Color b, float t) => Color.Argb(
        (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
        (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
}
