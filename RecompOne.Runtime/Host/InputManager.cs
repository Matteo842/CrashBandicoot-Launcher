using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.Input;
using Silk.NET.SDL;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Hardware;
using EventBus = RecompOne.Runtime.Events.Event;
using KeyboardEvent = RecompOne.Runtime.Events.KeyboardEvent;
using MouseEvent = RecompOne.Runtime.Events.MouseEvent;
using ControllerEvent = RecompOne.Runtime.Events.ControllerEvent;
using MouseAction = RecompOne.Runtime.Events.MouseAction;
using EvMouseButton = RecompOne.Runtime.Events.MouseButton;

namespace RecompOne.Runtime.Host;

internal static unsafe class InputManager
{
    static IKeyboard?_keyboard;
    static IMouse?_mouse;
    static Sdl?_sdl;
    static GameController* _pad0;
    static GameController* _pad1;

    const int AxisThreshold = 8000;
    const int StickThreshold = 16000;
    const int LeftTrigger = 100;
    const int RightTrigger = 101;
    const int LeftStickLeft = 102;
    const int LeftStickRight = 103;
    const int LeftStickUp = 104;
    const int LeftStickDown = 105;
    const int RightStickLeft = 106;
    const int RightStickRight = 107;
    const int RightStickUp = 108;
    const int RightStickDown = 109;
    static bool _topBarToggle;
    static bool _fullscreenToggle;
    static bool _sessionMarker;
    static bool _editorKey;
    static bool _cheatMenuToggle;
    static bool _pauseMenuToggle;
    static int _frameRateIndex = -1;
    static SaveStateKey _saveStateKey;
    static readonly HashSet<Key> _keysDown = [];

    /// <summary>Quick save hotkeys (#130): F5 save, F6/F7 slot, F8 load.</summary>
    public enum SaveStateKey { None, Save, PreviousSlot, NextSlot, Load }

    public static SaveStateKey ConsumeSaveStateKey() { var v = _saveStateKey; _saveStateKey = SaveStateKey.None; return v; }

    public static bool ConsumeTopBarToggle() { var v = _topBarToggle; _topBarToggle = false; return v; }
    public static bool ConsumeFullscreenToggle(){ var v = _fullscreenToggle; _fullscreenToggle = false; return v; }
    public static bool ConsumeSessionMarker() { var v = _sessionMarker; _sessionMarker = false; return v; }
    /// <summary>F12 held: open the Wide Editor (tools/WideEditor) at the current camera.</summary>
    public static bool ConsumeEditorKey() { var v = _editorKey; _editorKey = false; return v; }
    public static bool ConsumeCheatMenuToggle() { var v = _cheatMenuToggle; _cheatMenuToggle = false; return v; }
    public static bool ConsumePauseMenuToggle() { var v = _pauseMenuToggle; _pauseMenuToggle = false; return v; }
    public static bool TryConsumeFrameRateIndex(out int index)
    {
        index = _frameRateIndex;
        _frameRateIndex = -1;
        return (uint)index < (uint)ViewConfig.FrameRateOptionValues.Length;
    }

    /// <summary>Host / async-key path can request a toggle without Silk KeyDown.</summary>
    public static void RequestFullscreenToggle() => _fullscreenToggle = true;

    /// <summary>Host / async-key path can request a cheat-menu toggle without Silk KeyDown.</summary>
    public static void RequestCheatMenuToggle() => _cheatMenuToggle = true;

    /// <summary>Host / async-key path can request a pause-menu toggle without Silk KeyDown.</summary>
    public static void RequestPauseMenuToggle() => _pauseMenuToggle = true;

    /// <summary>Host / async-key path can request a frame-rate preset without Silk KeyDown.</summary>
    public static void RequestFrameRateIndex(int index)
    {
        if (!ConfigManager.View.FrameRateHotkeys) return;
        if ((uint)index < (uint)ViewConfig.FrameRateOptionValues.Length)
            _frameRateIndex = index;
    }

    public static void Initialize(IInputContext input)
    {
        if (input.Keyboards.Count > 0)
        {
            _keyboard = input.Keyboards[0];
            _keyboard.KeyDown += OnKeyDown;
            _keyboard.KeyUp += OnKeyUp;
        }

        if (input.Mice.Count > 0)
        {
            _mouse = input.Mice[0];
            _mouse.MouseMove += OnMouseMove;
            _mouse.MouseDown += OnMouseDown;
            _mouse.MouseUp += OnMouseUp;
            _mouse.Scroll += OnScroll;
        }


        try
        {
            _sdl = Sdl.GetApi();
            _sdl.SetHint("SDL_JOYSTICK_RAWINPUT", "0");
            _sdl.InitSubSystem(Sdl.InitGamecontroller);
            GamepadMappings.Add(_sdl);
            Rescan();
        }
        catch { _sdl = null; }
    }

    public static bool IsConnected => _pad0 != null;

    public static bool IsPadConnected(int pad) => pad == 0 ? _pad0 != null : _pad1 != null;

    // Prefer our own edge-tracked set: IsKeyPressed is unreliable with a manual DoEvents pump.
    public static bool IsKeyDown(Key k) => IsKeyDownReconciled(k);

    static bool IsKeyDownReconciled(Key k)
    {
        // A WinForms-hosted GLFW child can lose focus back to its parent without
        // Silk receiving another key event. The host hotkeys already use this
        // Win32 path for that reason; use it for gameplay bindings as well.
        if (OperatingSystem.IsWindows() && HostWindow.IsEmbedded
            && KeyBindingNames.ToVirtualKey(k) is int vk)
        {
            bool down = HostWindow.IsInputActive
                && (GetAsyncKeyState(vk) & 0x8000) != 0;
            if (down) _keysDown.Add(k);
            else _keysDown.Remove(k);
            return down;
        }

        if (_keyboard != null)
        {
            try
            {
                bool hw = _keyboard.IsKeyPressed(k);
                if (!hw) _keysDown.Remove(k);
                else _keysDown.Add(k);
                return hw;
            }
            catch
            {
                // fall through to tracked set
            }
        }
        return _keysDown.Contains(k);
    }

    /// <summary>
    /// The pointer is on a menu or panel (set once per frame by the window): the click is
    /// for that, not for Crash. Capture asks for buttons with it ignored.
    /// </summary>
    public static bool UiOwnsMouse { get; set; }

    /// <summary>A text box has the keyboard (set once per frame by the window).</summary>
    public static bool UiOwnsKeyboard { get; set; }

    public static Vector2 MousePosition => _mouse?.Position ?? Vector2.Zero;

    static float _wheel;

    /// <summary>Wheel ticks since the last call.</summary>
    public static float ConsumeWheel() { var v = _wheel; _wheel = 0; return v; }

    /// <summary>
    /// First pad as it is held, whatever the game is allowed to see: buttons (active low, the
    /// pad bindings without the sticks) and sticks as -1..1 with a dead zone. Includes the
    /// phone's touch and Bluetooth buttons.
    /// </summary>
    public static bool TryReadPad(out ushort state, out float lx, out float ly, out float rx, out float ry)
    {
        state = 0xFFFF;
        lx = ly = rx = ry = 0;
        static float Stick(byte v)
        {
            float f = Math.Clamp((v - 127.5f) / 127.5f, -1f, 1f);
            return MathF.Abs(f) < 0.2f ? 0f : f;
        }
        if (_sdl != null && _pad0 != null)
        {
            var pad = ConfigManager.Game.Pad;
            void B(int[] bindings, ushort bit, ref ushort s)
            {
                foreach (int b in bindings)
                    if (!IsStickBinding(b) && Pressed(_pad0, b)) s = (ushort)(s & ~bit);
            }
            B(pad.Cross, Controller.Cross, ref state); B(pad.Circle, Controller.Circle, ref state);
            B(pad.Square, Controller.Square, ref state); B(pad.Triangle, Controller.Triangle, ref state);
            B(pad.L1, Controller.L1, ref state); B(pad.R1, Controller.R1, ref state);
            B(pad.L2, Controller.L2, ref state); B(pad.R2, Controller.R2, ref state);
            B(pad.Up, Controller.Up, ref state); B(pad.Down, Controller.Down, ref state);
            B(pad.Left, Controller.Left, ref state); B(pad.Right, Controller.Right, ref state);
            lx = Stick(AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Leftx)));
            ly = Stick(AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Lefty)));
            rx = Stick(AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Rightx)));
            ry = Stick(AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Righty)));
            return true;
        }
        state = (ushort)~(Controller.VirtualButtons | Controller.PhysicalButtons);
        if (!Controller.PhysicalConnected) return state != 0xFFFF;
        lx = Stick(Controller.PhysicalLeftX);
        ly = Stick(Controller.PhysicalLeftY);
        rx = Stick(Controller.PhysicalRightX);
        ry = Stick(Controller.PhysicalRightY);
        return true;
    }

    /// <summary>
    /// Mouse messages follow the pointer, not the focus, so Silk's state also holds for the
    /// window embedded in the launcher.
    /// </summary>
    public static bool IsMouseDown(MouseButton button)
    {
        if (_mouse == null || !HostWindow.HasFocus) return false;
        try { return _mouse.IsButtonPressed(button); }
        catch { return false; }
    }

    /// <summary>Any bindable mouse button held, as its settings name.</summary>
    public static string? PressedMouseName()
    {
        for (int i = 0; i < KeyBindingNames.MouseNames.Length; i++)
            if (IsMouseDown(MouseButton.Left + i)) return KeyBindingNames.MouseNames[i];
        return null;
    }

    static bool IsBindingDown(string name) =>
        KeyBindingNames.TryParseMouse(name, out var button)
            ? !UiOwnsMouse && IsMouseDown(button)
            : KeyBindingNames.AnyPressed(name, IsKeyDown);

    public static void Poll()
    {
        PollFullscreenHotkeys();
        PollCheatMenuHotkey();
        PollPauseMenuHotkey();
        PollFrameRateHotkeys();
        PollSaveStateHotkeys();
        PollEditorHotkey();
        PollGamepadEvents();
        _padActive = ConfigManager.View.BackgroundPadInput || HostWindow.HasFocus;
        PollKeyboard();
        PollGamepads();
        ApplyVirtualPad();
        AnalogMovement.ApplyStickDirections();
        Controller.Connected2 = _pad1 != null || HasAnyKey(ConfigManager.Game.Keys2);
        StartPauseMenu.Filter(_pad0 != null && AnyPressed(_pad0, ConfigManager.Game.Pad.Start));
    }

    /// <summary>Pause menu buttons (<see cref="ReadMenuPad"/>).</summary>
    [Flags]
    public enum MenuPad
    {
        None = 0,
        Up = 1 << 0,
        Down = 1 << 1,
        Left = 1 << 2,
        Right = 1 << 3,
        Cross = 1 << 4,
        Circle = 1 << 5,
        L1 = 1 << 6,
        R1 = 1 << 7,
        L2 = 1 << 8,
        R2 = 1 << 9,
        /// <summary>Start, Select: only mark the pad as in use.</summary>
        Other = 1 << 10,
    }

    /// <summary>
    /// Menu buttons on either pad in the launcher layout, not the game bindings: D-pad or left
    /// stick, Cross (A) / Circle (B), L1/R1, L2/R2.
    /// </summary>
    public static MenuPad ReadMenuPad() => _sdl == null ? MenuPad.None : ReadMenuPad(_pad0) | ReadMenuPad(_pad1);

    static MenuPad ReadMenuPad(GameController* ctrl)
    {
        if (ctrl == null) return MenuPad.None;
        var b = MenuPad.None;
        if (Pressed(ctrl, (int)GameControllerButton.DpadUp) || Pressed(ctrl, LeftStickUp)) b |= MenuPad.Up;
        if (Pressed(ctrl, (int)GameControllerButton.DpadDown) || Pressed(ctrl, LeftStickDown)) b |= MenuPad.Down;
        if (Pressed(ctrl, (int)GameControllerButton.DpadLeft) || Pressed(ctrl, LeftStickLeft)) b |= MenuPad.Left;
        if (Pressed(ctrl, (int)GameControllerButton.DpadRight) || Pressed(ctrl, LeftStickRight)) b |= MenuPad.Right;
        if (Pressed(ctrl, (int)GameControllerButton.A)) b |= MenuPad.Cross;
        if (Pressed(ctrl, (int)GameControllerButton.B)) b |= MenuPad.Circle;
        if (Pressed(ctrl, (int)GameControllerButton.Leftshoulder)) b |= MenuPad.L1;
        if (Pressed(ctrl, (int)GameControllerButton.Rightshoulder)) b |= MenuPad.R1;
        if (Pressed(ctrl, LeftTrigger)) b |= MenuPad.L2;
        if (Pressed(ctrl, RightTrigger)) b |= MenuPad.R2;
        if (Pressed(ctrl, (int)GameControllerButton.Start) || Pressed(ctrl, (int)GameControllerButton.Back))
            b |= MenuPad.Other;
        return b;
    }

    // Embedded child HWND often doesn't get Silk KeyDown (focus on parent / lost focus).
    // Edge-detect F1 / F11 / Alt+Enter / cheat menu / Esc / 1–5 via GetAsyncKeyState so toggles always work.
    static bool _asyncF1;
    static bool _asyncF11;
    static long _editorKeySince = -1;
    static bool _editorKeyFired;
    static bool _asyncAltEnter;
    static bool _asyncCheatMenu;
    static bool _asyncPauseMenu;
    static readonly bool[] _asyncFrameRate = new bool[5];
    static readonly bool[] _asyncSaveState = new bool[4];
    const int VkF1 = 0x70;
    const int VkF5 = 0x74;
    const int VkF11 = 0x7A;
    const int VkShift = 0x10;
    const int VkControl = 0x11;
    const int VkMenu = 0x12;   // either Alt
    const int VkReturn = 0x0D;
    const int VkEscape = 0x1B;
    const int Vk1 = 0x31;
    const int VkNumpad1 = 0x61;

    /// <summary>F12 held for 1.5 s opens the Wide Editor: a tap (macros, stray
    /// presses) does nothing, and holding on fires once.</summary>
    static void PollEditorHotkey()
    {
        bool down = OperatingSystem.IsWindows()
            ? AsyncDown(VkF11 + 1) && HostWindow.IsInputActive
            : _keysDown.Contains(Key.F12);
        long now = Environment.TickCount64;
        if (!down)
        {
            _editorKeySince = -1;
            _editorKeyFired = false;
            return;
        }
        if (_editorKeySince < 0) _editorKeySince = now;
        if (!_editorKeyFired && now - _editorKeySince >= 1500)
        {
            _editorKey = true;
            _editorKeyFired = true;
        }
    }

    static void PollFullscreenHotkeys()
    {
        // Win32 fallback for embedded HWND (focus often stays on the WinForms parent).
        // Standalone Silk windows get F11 / Alt+Enter via OnKeyDown.
        if (!OperatingSystem.IsWindows()) return;

        // F1 = menu bar; only while the game window is in front (GetAsyncKeyState is global).
        bool f1 = AsyncDown(VkF1);
        if (f1 && !_asyncF1 && HostWindow.IsInputActive) _topBarToggle = true;
        _asyncF1 = f1;

        bool f11 = (GetAsyncKeyState(VkF11) & 0x8000) != 0;
        if (f11 && !_asyncF11) _fullscreenToggle = true;
        _asyncF11 = f11;

        bool alt = (GetAsyncKeyState(VkMenu) & 0x8000) != 0;
        bool enter = (GetAsyncKeyState(VkReturn) & 0x8000) != 0;
        bool altEnter = alt && enter;
        if (altEnter && !_asyncAltEnter) _fullscreenToggle = true;
        _asyncAltEnter = altEnter;
    }

    static void PollCheatMenuHotkey()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (KeyBindingNames.ToVirtualKey(ResolveCheatMenuKey()) is not int vk) return;
        bool down = (GetAsyncKeyState(vk) & 0x8000) != 0;
        if (down && !_asyncCheatMenu) _cheatMenuToggle = true;
        _asyncCheatMenu = down;
    }

    static void PollPauseMenuHotkey()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool down = (GetAsyncKeyState(VkEscape) & 0x8000) != 0;
        if (down && !_asyncPauseMenu) _pauseMenuToggle = true;
        _asyncPauseMenu = down;
    }

    static void PollFrameRateHotkeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool active = HostWindow.IsInputActive && ConfigManager.View.FrameRateHotkeys;
        bool mods = AsyncDown(VkShift) || AsyncDown(VkControl) || AsyncDown(VkMenu);
        for (int i = 0; i < _asyncFrameRate.Length; i++)
        {
            bool down = AsyncDown(Vk1 + i) || AsyncDown(VkNumpad1 + i);
            if (active && !mods && down && !_asyncFrameRate[i])
                _frameRateIndex = i;
            _asyncFrameRate[i] = down;
        }
    }

    /// <summary>
    /// The launcher keeps focus on its WinForms parent, so the embedded game reads
    /// F5–F8 with GetAsyncKeyState. Everywhere else Silk's KeyDown does it — never
    /// both, or one press would step two slots.
    /// </summary>
    static bool SaveStateKeysAsync => OperatingSystem.IsWindows() && HostWindow.IsEmbedded;

    static void PollSaveStateHotkeys()
    {
        if (!SaveStateKeysAsync) return;
        bool active = HostWindow.IsInputActive && ConfigManager.View.SaveStates;
        for (int i = 0; i < _asyncSaveState.Length; i++)
        {
            bool down = AsyncDown(VkF5 + i);
            if (active && down && !_asyncSaveState[i])
                _saveStateKey = (SaveStateKey)(i + 1);
            _asyncSaveState[i] = down;
        }
    }

    static SaveStateKey SaveStateKeyFrom(Key key) => key switch
    {
        Key.F5 => SaveStateKey.Save,
        Key.F6 => SaveStateKey.PreviousSlot,
        Key.F7 => SaveStateKey.NextSlot,
        Key.F8 => SaveStateKey.Load,
        _ => SaveStateKey.None,
    };

    static bool AsyncDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);

    public static int? GetFirstPressedPadButton(int pad = 0)
    {
        var ctrl = pad == 0 ? _pad0 : _pad1;
        if (_sdl == null || ctrl == null || !_padActive) return null;
        for (int b = 0; b < (int)GameControllerButton.Max; b++)
            if (_sdl.GameControllerGetButton(ctrl, (GameControllerButton)b) != 0)
                return b;
        if (Pressed(ctrl, LeftTrigger)) return LeftTrigger;
        if (Pressed(ctrl, RightTrigger)) return RightTrigger;
        for (int b = LeftStickLeft; b <= RightStickDown; b++)
            if (Pressed(ctrl, b)) return b;
        return null;
    }

    static bool IsStickBinding(int b) => b is >= LeftStickLeft and <= RightStickDown;

    static (GameControllerAxis Axis, bool Positive) AxisBinding(int b) => b switch
    {
        LeftStickLeft   => (GameControllerAxis.Leftx,  false),
        LeftStickRight  => (GameControllerAxis.Leftx,  true),
        LeftStickUp     => (GameControllerAxis.Lefty,  false),
        LeftStickDown   => (GameControllerAxis.Lefty,  true),
        RightStickLeft  => (GameControllerAxis.Rightx, false),
        RightStickRight => (GameControllerAxis.Rightx, true),
        RightStickUp    => (GameControllerAxis.Righty, false),
        _               => (GameControllerAxis.Righty, true),
    };

    public static void Shutdown()
    {
        if (_keyboard != null)
        {
            _keyboard.KeyDown -= OnKeyDown;
            _keyboard.KeyUp -= OnKeyUp;
            _keyboard = null;
        }

        if (_mouse != null)
        {
            _mouse.MouseMove -= OnMouseMove;
            _mouse.MouseDown -= OnMouseDown;
            _mouse.MouseUp -= OnMouseUp;
            _mouse.Scroll -= OnScroll;
            _mouse = null;
        }

        _keysDown.Clear();
        Controller.SetVirtualPadState(0);
        CloseControllers();
        _sdl?.QuitSubSystem(Sdl.InitGamecontroller);
        _sdl?.Dispose();
        _sdl = null;
    }

    static void PollGamepadEvents()
    {
        if (_sdl == null) return;
        Silk.NET.SDL.Event ev;
        bool changed = false;
        bool anyCtrl = EventBus.HasAnyListeners<ControllerEvent>();
        while (_sdl.PollEvent(&ev) != 0)
        {
            if (ev.Type == (uint)EventType.Controllerdeviceadded) changed = true;
            if (ev.Type == (uint)EventType.Controllerdeviceremoved) changed = true;
            if (!anyCtrl) continue;
            if (ev.Type == (uint)EventType.Controllerbuttondown || ev.Type == (uint)EventType.Controllerbuttonup)
                EventBus.Dispatch(new ControllerEvent
                {
                    Device = ev.Cbutton.Which,
                    Button = ev.Cbutton.Button,
                    Pressed = ev.Type == (uint)EventType.Controllerbuttondown,
                });
            else if (ev.Type == (uint)EventType.Controlleraxismotion)
                EventBus.Dispatch(new ControllerEvent
                {
                    Device = ev.Caxis.Which,
                    Axis = ev.Caxis.Axis,
                    Value = ev.Caxis.Value / 32768f,
                });
        }
        if (changed) Rescan();
    }

    static void CloseControllers()
    {
        if (_pad0 != null) { _sdl?.GameControllerClose(_pad0); _pad0 = null; }
        if (_pad1 != null) { _sdl?.GameControllerClose(_pad1); _pad1 = null; }
    }

    static void Rescan()
    {
        if (_sdl == null) return;
        CloseControllers();
        int n = _sdl.NumJoysticks();
        for (int i = 0; i < n; i++)
        {
            if (_sdl.IsGameController(i) != SdlBool.True) continue;
            var ctrl = _sdl.GameControllerOpen(i);
            if (ctrl == null) continue;
            if (_pad0 == null) _pad0 = ctrl;
            else { _pad1 = ctrl; break; }
        }
    }

    static void PollKeyboard()
    {
        var kb = _keyboard;
        if (kb == null)
        {
            Controller.State = 0xFFFF;
            Controller.State2 = 0xFFFF;
            return;
        }
        Controller.State = KeyState(kb, ConfigManager.Game.Keys);
        Controller.State2 = KeyState(kb, ConfigManager.Game.Keys2);
    }

    static ushort KeyState(IKeyboard kb, KeyBindings cfg)
    {
        ushort s = 0xFFFF;
        void B(string keyName, ushort bit)
        {
            if (IsBindingDown(keyName))
                s &= (ushort)~bit;
        }

        B(cfg.Cross,    Controller.Cross);
        B(cfg.Circle,   Controller.Circle);
        B(cfg.Square,   Controller.Square);
        B(cfg.Triangle, Controller.Triangle);
        B(cfg.L1,       Controller.L1);
        B(cfg.R1,       Controller.R1);
        B(cfg.L2,       Controller.L2);
        B(cfg.R2,       Controller.R2);
        B(cfg.L3,       Controller.L3);
        B(cfg.R3,       Controller.R3);
        B(cfg.Start,    Controller.Start);
        B(cfg.Select,   Controller.Select);
        B(cfg.Up,       Controller.Up);
        B(cfg.Down,     Controller.Down);
        B(cfg.Left,     Controller.Left);
        B(cfg.Right,    Controller.Right);

        return s;
    }

    static bool HasAnyKey(KeyBindings cfg) =>
        cfg.Cross.Length > 0 || cfg.Circle.Length > 0 || cfg.Square.Length > 0 || cfg.Triangle.Length > 0 ||
        cfg.L1.Length > 0 || cfg.R1.Length > 0 || cfg.L2.Length > 0 || cfg.R2.Length > 0 ||
        cfg.L3.Length > 0 || cfg.R3.Length > 0 || cfg.Start.Length > 0 || cfg.Select.Length > 0 ||
        cfg.Up.Length > 0 || cfg.Down.Length > 0 || cfg.Left.Length > 0 || cfg.Right.Length > 0;

    static void PollGamepads()
    {
        if (_sdl == null) return;

        if (_pad0 != null)
        {
            Controller.State = PadState(_pad0, ConfigManager.Game.Pad, Controller.State);
            Controller.LeftX = AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Leftx));
            Controller.LeftY = AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Lefty));
            Controller.RightX = AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Rightx));
            Controller.RightY = AxisToByte(_sdl.GameControllerGetAxis(_pad0, GameControllerAxis.Righty));
        }

        if (_pad1 != null)
        {
            Controller.State2 = PadState(_pad1, ConfigManager.Game.Pad2, Controller.State2);
            Controller.LeftX2 = AxisToByte(_sdl.GameControllerGetAxis(_pad1, GameControllerAxis.Leftx));
            Controller.LeftY2 = AxisToByte(_sdl.GameControllerGetAxis(_pad1, GameControllerAxis.Lefty));
            Controller.RightX2 = AxisToByte(_sdl.GameControllerGetAxis(_pad1, GameControllerAxis.Rightx));
            Controller.RightY2 = AxisToByte(_sdl.GameControllerGetAxis(_pad1, GameControllerAxis.Righty));
        }
        else
        {
            Controller.LeftX2 = Controller.LeftY2 = Controller.RightX2 = Controller.RightY2 = 0x80;
        }
    }

    static void ApplyVirtualPad()
    {
        var pressed = (ushort)(Controller.VirtualButtons | Controller.PhysicalButtons);
        Controller.State = (ushort)(Controller.State & ~pressed);
        if (!Controller.PhysicalConnected) return;
        Controller.LeftX = Controller.PhysicalLeftX;
        Controller.LeftY = Controller.PhysicalLeftY;
        Controller.RightX = Controller.PhysicalRightX;
        Controller.RightY = Controller.PhysicalRightY;
    }

    static ushort PadState(GameController* ctrl, GamepadBindings pad, ushort s)
    {
        s = Apply(ctrl, pad.Cross,    Controller.Cross,    s);
        s = Apply(ctrl, pad.Circle,   Controller.Circle,   s);
        s = Apply(ctrl, pad.Square,   Controller.Square,   s);
        s = Apply(ctrl, pad.Triangle, Controller.Triangle, s);
        s = Apply(ctrl, pad.L1,       Controller.L1,       s);
        s = Apply(ctrl, pad.R1,       Controller.R1,       s);
        s = Apply(ctrl, pad.L2,       Controller.L2,       s);
        s = Apply(ctrl, pad.R2,       Controller.R2,       s);
        s = Apply(ctrl, pad.L3,       Controller.L3,       s);
        s = Apply(ctrl, pad.R3,       Controller.R3,       s);
        s = Apply(ctrl, pad.Start,    Controller.Start,    s);
        s = Apply(ctrl, pad.Select,   Controller.Select,   s);
        s = Apply(ctrl, pad.Up,       Controller.Up,       s);
        s = Apply(ctrl, pad.Down,     Controller.Down,     s);
        s = Apply(ctrl, pad.Left,     Controller.Left,     s);
        s = Apply(ctrl, pad.Right,    Controller.Right,    s);
        return s;
    }

    static ushort Apply(GameController* ctrl, int[] bindings, ushort bit, ushort s) =>
        AnyPressed(ctrl, bindings) ? (ushort)(s & ~bit) : s;

    static bool AnyPressed(GameController* ctrl, int[] bindings)
    {
        foreach (var binding in bindings)
            if (Pressed(ctrl, binding))
                return true;
        return false;
    }

    /// <summary>False while another window is in front (see <see cref="HostWindow.HasFocus"/>).</summary>
    static bool _padActive = true;

    static bool Pressed(GameController* ctrl, int binding)
    {
        if (_sdl == null || !_padActive) return false;
        if (binding == LeftTrigger)
            return _sdl.GameControllerGetAxis(ctrl, GameControllerAxis.Triggerleft) > AxisThreshold;
        if (binding == RightTrigger)
            return _sdl.GameControllerGetAxis(ctrl, GameControllerAxis.Triggerright) > AxisThreshold;
        if (IsStickBinding(binding))
        {
            var (axis, positive) = AxisBinding(binding);
            short v = _sdl.GameControllerGetAxis(ctrl, axis);
            return positive ? v > StickThreshold : v < -StickThreshold;
        }
        return _sdl.GameControllerGetButton(ctrl, (GameControllerButton)binding) != 0;
    }

    static byte AxisToByte(short axis)
    {
        if (!_padActive) return 0x80;
        float f = Math.Clamp(axis * 1.3f / 32768.0f, -1.0f, 1.0f);
        return (byte)Math.Clamp((int)MathF.Round((f + 1.0f) * 127.5f), 0, 255);
    }

    public static void SetRumble(byte large, byte small)
    {
        if (!_padActive) large = small = 0;
        if (_sdl != null && _pad0 != null)
        {
            ushort lo = (ushort)(large * 257);
            ushort hi = small != 0 ? (ushort)65535 : (ushort)0;
            uint duration = large == 0 && small == 0 ? 0u : 500u;
            _sdl.GameControllerRumble(_pad0, lo, hi, duration);
            return;
        }

        Controller.RumbleRequested?.Invoke(large, small);
    }

    static void OnKeyDown(IKeyboard kb, Key key, int _)
    {
        if (key != Key.Unknown) _keysDown.Add(key);
        if (key == Key.F1)  _topBarToggle = true;
        if (key == Key.F9)  _sessionMarker = true;
        if (key == Key.F11) _fullscreenToggle = true;
        if (key == Key.Escape) _pauseMenuToggle = true;
        if (key == ResolveCheatMenuKey()) _cheatMenuToggle = true;
        if (!SaveStateKeysAsync && ConfigManager.View.SaveStates && SaveStateKeyFrom(key) is var stateKey
            && stateKey != SaveStateKey.None)
            _saveStateKey = stateKey;
        if (ConfigManager.View.FrameRateHotkeys && !HostModifierDown())
        {
            int fps = FrameRateIndexFromKey(key);
            if (fps >= 0) _frameRateIndex = fps;
        }
        // Alt+Enter — common fullscreen shortcut (Enter alone stays Start/Cross).
        if (key is Key.Enter or Key.KeypadEnter
            && (_keysDown.Contains(Key.AltLeft) || _keysDown.Contains(Key.AltRight)))
        {
            _fullscreenToggle = true;
            _keysDown.Remove(key);
        }

        if (EventBus.HasAnyListeners<KeyboardEvent>())
        {
            EventBus.Dispatch(new KeyboardEvent{
                Key = (int)key,
                Pressed = true
            });
        }
    }

    static void OnKeyUp(IKeyboard kb, Key key, int _)
    {
        _keysDown.Remove(key);
        if (EventBus.HasAnyListeners<KeyboardEvent>())
        {
            EventBus.Dispatch(new KeyboardEvent{
                Key = (int)key,
                Pressed = false
            });
        }
    }

    static int FrameRateIndexFromKey(Key key) => key switch
    {
        Key.Number1 or Key.Keypad1 => 0,
        Key.Number2 or Key.Keypad2 => 1,
        Key.Number3 or Key.Keypad3 => 2,
        Key.Number4 or Key.Keypad4 => 3,
        Key.Number5 or Key.Keypad5 => 4,
        _ => -1,
    };

    static bool HostModifierDown() =>
        _keysDown.Contains(Key.ShiftLeft) || _keysDown.Contains(Key.ShiftRight) ||
        _keysDown.Contains(Key.ControlLeft) || _keysDown.Contains(Key.ControlRight) ||
        _keysDown.Contains(Key.AltLeft) || _keysDown.Contains(Key.AltRight);

    static Key ResolveCheatMenuKey()
    {
        var name = ConfigManager.View.CheatMenuKey;
        if (string.IsNullOrWhiteSpace(name)) return Key.F3;
        return KeyBindingNames.TryParse(name, out var bound) ? bound : Key.F3;
    }

    static void OnMouseMove(IMouse mouse, Vector2 position)
    {
        if (EventBus.HasAnyListeners<MouseEvent>())
        {
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Move,
                X = (int)position.X,
                Y = (int)position.Y
            });
        }
    }

    static void OnMouseDown(IMouse mouse, MouseButton mouseButton)
    {
        if (EventBus.HasAnyListeners<MouseEvent>())
        {
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Button,
                Button = MapMouseButton(mouseButton),
                Pressed = true,
                X = (int)mouse.Position.X,
                Y = (int)mouse.Position.Y
            });
        }
    }

    static void OnMouseUp(IMouse mouse, MouseButton mouseButton)
    {
        if (EventBus.HasAnyListeners<MouseEvent>())
        {
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Button,
                Button = MapMouseButton(mouseButton),
                Pressed = false,
                X = (int)mouse.Position.X,
                Y = (int)mouse.Position.Y
            });
        }
    }
    
    static void OnScroll(IMouse mouse, ScrollWheel wheel)
    {
        _wheel += wheel.Y;
        if (EventBus.HasAnyListeners<MouseEvent>())
        {
            EventBus.Dispatch(new MouseEvent
            {
                Action = MouseAction.Wheel,
                Wheel = (int)wheel.Y,
                X = (int)mouse.Position.X,
                Y = (int)mouse.Position.Y
            });
        }
    }
    static EvMouseButton MapMouseButton(MouseButton button) => button switch
    {
        MouseButton.Left => EvMouseButton.Left,
        MouseButton.Right => EvMouseButton.Right,
        MouseButton.Middle => EvMouseButton.Middle,
        _ => EvMouseButton.None
    };

}
