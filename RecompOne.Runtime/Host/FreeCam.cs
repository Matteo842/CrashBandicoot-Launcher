using System.Diagnostics;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Memory;
using Silk.NET.Input;

namespace RecompOne.Runtime.Host;

/// <summary>
/// Free camera. It runs on the draw-only passes of <see cref="FramePacing"/>'s interpolated
/// mode: the 30 Hz game steps never see the moved camera, and with <see cref="TimeStopped"/>
/// there are no steps at all, only passes that redraw the same instant. The guest state is
/// put back after every pass, so nothing done here reaches the game or a save.
/// The game's own world list holds only what its camera sees; while the free camera draws,
/// the native-wide renderer draws every loaded mesh over the whole frame instead
/// (<see cref="GpuHle.NativeWideWholeFrame"/>).
/// </summary>
public static class FreeCam
{
    /// <summary>Guest units per metre (400 integer units, 8 fraction bits).</summary>
    const double Metre = 102400.0;
    /// <summary>
    /// Farthest from the game's camera, per axis. Object positions are 16-bit relative to the
    /// camera (82 m), and past the loaded zones there is nothing to see.
    /// </summary>
    const double MaxDistance = 60 * Metre;
    const double MinSpeed = 0.5, MaxSpeed = 60;
    const double DefaultSpeed = 5;
    const double TurnPerSecond = 1100;      // 4096 = full turn
    const double TurnPerPixel = 2.2;
    const double MaxPitch = 1000;           // just under a quarter turn

    static bool _active;
    static bool _havePose;
    static double _x, _y, _z, _yaw, _pitch;
    static long _lastTs;
    static long _notReadySince;
    static bool _pausedAudio;
    static bool _forcedWide;
    static bool _mouseLook;
    static System.Numerics.Vector2 _mouseLast;
    static bool _toggleHeld, _timeHeld, _helpHeld, _resetHeld, _hudHeld, _exitHeld;

    public static bool Active => _active;

    /// <summary>The game is held still; off = it keeps running (the pad stays released).</summary>
    public static bool TimeStopped { get; set; } = true;

    /// <summary>Do not draw the counters and other HUD objects.</summary>
    public static bool HideHud { get; set; } = true;

    /// <summary>Show the control list on screen.</summary>
    public static bool ShowHelp { get; set; } = true;

    /// <summary>Metres per second.</summary>
    public static double Speed { get; set; } = DefaultSpeed;

    /// <summary>Platform message (toast). The desktop shows it with the HUD flash.</summary>
    public static Action<string>? Message { get; set; }

    /// <summary>This pass is drawn from the free camera.</summary>
    public static bool Drawing => _active && FramePacing.InterpRenderPass;

    public static void Toggle()
    {
        if (_active) Stop();
        else Start();
    }

    public static bool Start()
    {
        if (_active) return true;
        if (!FramePacing.FreeCamAllowed(Runtime.Mem))
        {
            Message?.Invoke(GameRegion.IsPal ? "Free cam: not on PAL yet" : "Free cam works inside a level");
            return false;
        }
        _active = true;
        _havePose = false;
        _lastTs = 0;
        _notReadySince = 0;
        _mouseLook = false;
        TimeStopped = true;
        if (GpuHle.WideAspect <= 0f)
        {
            _forcedWide = true;
            GpuHle.WideAspect = 16f / 9f;
            GpuHle.RefreshWideFov();
        }
        return true;
    }

    public static void Stop()
    {
        if (!_active) return;
        _active = false;
        if (_pausedAudio)
        {
            _pausedAudio = false;
            Audio.Paused = false;
        }
        if (_forcedWide)
        {
            _forcedWide = false;
            if (!Config.ConfigManager.View.Widescreen)
            {
                GpuHle.WideAspect = 0f;
                GpuHle.RefreshWideFov();
            }
        }
    }

    /// <summary>Back to where the game's camera is.</summary>
    public static void ResetPose() => _havePose = false;

    /// <summary>Place the camera relative to the game's one (diagnostics): metres, 4096 = full turn.</summary>
    public static void Nudge(double right, double up, double forward, double yaw, double pitch)
    {
        _nudge = (right, up, forward, yaw, pitch);
        _havePose = false;
    }

    static (double Right, double Up, double Forward, double Yaw, double Pitch)? _nudge;

    /// <summary>
    /// The pass's camera: replace the game's pose with the free one. Rotation is
    /// Rz(-z) Rx(-x) Ry(-y) on world axes with y up, so a positive x looks up.
    /// </summary>
    internal static void Pose(ref int tx, ref int ty, ref int tz, ref int rx, ref int ry, ref int rz)
    {
        if (!_havePose)
        {
            _havePose = true;
            _x = tx; _y = ty; _z = tz;
            _yaw = ry & 0xFFF;
            _pitch = Math.Clamp(Signed(rx), -MaxPitch, MaxPitch);
            if (_nudge is { } n)
            {
                _yaw += n.Yaw;
                _pitch = Math.Clamp(_pitch + n.Pitch, -MaxPitch, MaxPitch);
                Move(n.Right * Metre, n.Up * Metre, n.Forward * Metre);
            }
        }
        _x = Math.Clamp(_x, tx - MaxDistance, tx + MaxDistance);
        _y = Math.Clamp(_y, ty - MaxDistance, ty + MaxDistance);
        _z = Math.Clamp(_z, tz - MaxDistance, tz + MaxDistance);
        tx = (int)Math.Round(_x);
        ty = (int)Math.Round(_y);
        tz = (int)Math.Round(_z);
        rx = (int)Math.Round(_pitch) & 0xFFF;
        ry = (int)Math.Round(_yaw) & 0xFFF;
        rz = 0;
    }

    static double Signed(int angle) => ((angle + 0x800) & 0xFFF) - 0x800;

    static void Move(double right, double up, double forward)
    {
        double yaw = _yaw * (Math.PI / 2048), pitch = _pitch * (Math.PI / 2048);
        double sy = Math.Sin(yaw), cy = Math.Cos(yaw), sp = Math.Sin(pitch), cp = Math.Cos(pitch);
        _x += right * cy - forward * cp * sy;
        _y += up + forward * sp;
        _z += -right * sy - forward * cp * cy;
    }

    /// <summary>Once per host present, on the game thread.</summary>
    public static void Tick()
    {
        bool typing = InputManager.UiOwnsKeyboard;
        bool alt = InputManager.IsKeyDown(Key.AltLeft) || InputManager.IsKeyDown(Key.AltRight);
        if (Edge(ref _toggleHeld, !typing && !alt && InputManager.IsKeyDown(Key.F4))
            && Config.ConfigManager.View.FreeCamHotkey)
            Toggle();
        if (!_active) return;

        long now = Stopwatch.GetTimestamp();
        double dt = _lastTs == 0 ? 0 : Math.Min((now - _lastTs) / (double)Stopwatch.Frequency, 0.1);
        _lastTs = now;

        // A cutscene, a demo or a loading screen: the draw-only passes stop and so does this.
        if (FramePacing.InterpEngaged) _notReadySince = 0;
        else if (_notReadySince == 0) _notReadySince = now;
        else if (now - _notReadySince > 4 * Stopwatch.Frequency)
        {
            Stop();
            Message?.Invoke("Free cam off: not available here");
            return;
        }

        bool hold = TimeStopped && FramePacing.InterpEngaged;
        if (hold != _pausedAudio || hold && !Audio.Paused)
        {
            _pausedAudio = hold;
            Audio.Paused = hold;
        }

        ReadControls(dt, typing);
    }

    static bool Edge(ref bool held, bool down)
    {
        bool edge = down && !held;
        held = down;
        return edge;
    }

    static void ReadControls(double dt, bool typing)
    {
        double right = 0, up = 0, forward = 0, turn = 0, look = 0, rate = 1;
        bool time = false, help = false, reset = false, hud = false, exit = false;

        if (!typing)
        {
            bool K(Key k) => InputManager.IsKeyDown(k);
            if (K(Key.D)) right++;
            if (K(Key.A)) right--;
            if (K(Key.W)) forward++;
            if (K(Key.S)) forward--;
            if (K(Key.E) || K(Key.Space)) up++;
            if (K(Key.Q)) up--;
            if (K(Key.Right)) turn++;
            if (K(Key.Left)) turn--;
            if (K(Key.Up)) look++;
            if (K(Key.Down)) look--;
            if (K(Key.ShiftLeft) || K(Key.ShiftRight)) rate = 4;
            if (K(Key.ControlLeft) || K(Key.ControlRight)) rate = 0.25;
            time = K(Key.T);
            help = K(Key.H);
            reset = K(Key.R);
            hud = K(Key.J);
        }

        if (InputManager.TryReadPad(out ushort state, out float lx, out float ly, out float rx, out float ry))
        {
            bool P(ushort button) => (state & button) == 0;
            right += lx;
            forward -= ly;
            turn += rx;
            look -= ry;
            if (P(Controller.R2)) up++;
            if (P(Controller.L2)) up--;
            if (P(Controller.Right)) right++;
            if (P(Controller.Left)) right--;
            if (P(Controller.Up)) forward++;
            if (P(Controller.Down)) forward--;
            if (P(Controller.R1)) rate *= 4;
            if (P(Controller.L1)) rate *= 0.25;
            time |= P(Controller.Triangle);
            reset |= P(Controller.Square);
            exit |= P(Controller.Circle);
        }

        if (Edge(ref _timeHeld, time)) TimeStopped = !TimeStopped;
        if (Edge(ref _helpHeld, help)) ShowHelp = !ShowHelp;
        if (Edge(ref _hudHeld, hud)) HideHud = !HideHud;
        if (Edge(ref _resetHeld, reset)) { _nudge = null; ResetPose(); Speed = DefaultSpeed; return; }
        if (Edge(ref _exitHeld, exit)) { Stop(); return; }

        float wheel = InputManager.ConsumeWheel();
        if (wheel != 0 && !InputManager.UiOwnsMouse)
            Speed = Math.Clamp(Speed * Math.Pow(1.25, wheel), MinSpeed, MaxSpeed);

        if (!_havePose) return;
        bool button = InputManager.IsMouseDown(MouseButton.Left) || InputManager.IsMouseDown(MouseButton.Right);
        var mouse = InputManager.MousePosition;
        if (!button) _mouseLook = false;
        else if (_mouseLook)
        {
            _yaw -= (mouse.X - _mouseLast.X) * TurnPerPixel;
            _pitch -= (mouse.Y - _mouseLast.Y) * TurnPerPixel;
        }
        else if (!InputManager.UiOwnsMouse) _mouseLook = true;
        _mouseLast = mouse;

        // Seen from above a growing yaw turns to the left.
        _yaw -= turn * TurnPerSecond * dt;
        _pitch = Math.Clamp(_pitch + look * TurnPerSecond * 0.75 * dt, -MaxPitch, MaxPitch);
        _yaw = (_yaw % 4096 + 4096) % 4096;

        double length = Math.Sqrt(right * right + up * up + forward * forward);
        if (length <= 0 || dt <= 0) return;
        double step = Speed * rate * Metre * dt / Math.Max(1, length);
        Move(right * step, up * step, forward * step);
    }
}
