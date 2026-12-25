using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using SilkGlfw = Silk.NET.GLFW;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using Silk.NET.Windowing;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Host.Window;

namespace RecompOne.Runtime.Host;

/// <summary>Thrown when the game window closes while embedded in a host form (instead of killing the process).</summary>
public sealed class GameSessionEndedException : Exception
{
    public GameSessionEndedException() : base("Game session ended.") { }
}

internal static partial class HostWindow
{
    const int GwlStyle = -16;
    const int WsChild = 0x40000000;
    const int WsVisible = 0x10000000;
    const int WsClipSiblings = 0x04000000;
    const int WsCaption = 0x00C00000;
    const int WsThickFrame = 0x00040000;
    const int WsMinimizeBox = 0x00020000;
    const int WsMaximizeBox = 0x00010000;
    const int WsSysMenu = 0x00080000;
    const int WsPopup = unchecked((int)0x80000000);
    const int SwMaximize = 3;
    const int SwRestore = 9;
    const uint GaRoot = 2;

    static IWindow? _window;
    static IInputContext? _input;
    static GL? _gl;
    static ImGuiController? _imgui;
    /// <summary>Replaces <see cref="_imgui"/> on an OpenGL ES context (#167).</summary>
    static GlesImGuiController? _imguiEs;

    /// <summary>"OpenGL 4.3 Core", "OpenGL ES 3.1", "Vulkan 1.3.280 (GPU)", … for the dev HUD and bug reports.</summary>
    internal static string RendererName => _window == null ? "none" : UsingVulkan ? VulkanName : _context.Name;
    static Gpu? _gpu;

    static uint _displayTex;
    static uint _vramTex;
    static uint _ramTex;
    static Hle.GlBackend? _glBackend;

    static byte[] _rgbDisplay = [];
    static byte[] _rgbVram = [];
    static byte[]? _ramFront;
    static byte[]? _ramBack;
    static Task? _ramTask;
    static volatile bool _ramReady;
    static int _ramFrame;

    /// <summary>True once the 16 MB RAM-map ping-pong buffers have been allocated.</summary>
    internal static bool RamMapBuffersAllocated => _ramFront != null;

    static bool _layoutPending = true;
    static bool _closed;
    static DiscPickerPopup? _discPicker;

    /// <summary>When set before <see cref="Initialize"/>, the Silk window is parented into this HWND.</summary>
    static nint _embedParent;
    static nint _embedChild;
    static bool _embedded;

    /// <summary>Parent HWND for the next game session (0 = standalone window). Ignored on non-Windows.</summary>
    public static void SetEmbedParent(nint hwnd) =>
        _embedParent = OperatingSystem.IsWindows() ? hwnd : 0;

    public static bool IsEmbedded => _embedded;

    /// <summary>Whether the embedded game belongs to the current foreground window.</summary>
    static volatile bool _windowFocused = true;

    /// <summary>
    /// The game window (or the launcher hosting it) is the foreground window. Gamepads are read
    /// through SDL with no window of its own, so SDL keeps reporting them while another game is in
    /// front; input code checks this instead.
    /// </summary>
    public static bool HasFocus =>
        OperatingSystem.IsWindows() && _embedded ? IsInputActive : _windowFocused;

    public static bool IsInputActive
    {
        get
        {
            if (!OperatingSystem.IsWindows() || !_embedded) return true;
            if (_embedChild == 0) return false;
            var foreground = GetForegroundWindow();
            return foreground != 0
                && GetAncestor(foreground, GaRoot) == GetAncestor(_embedChild, GaRoot);
        }
    }

    public static void Initialize(string title)
    {
        ConfigManager.Load();
        ResetSessionState();

        try
        {
            var embed = _embedParent != 0;
            var options = WindowOptions.Default with
            {
                Size = new Vector2D<int>(1280, 720),
                // Hide off-screen until SetParent — avoids a brief second-window flash.
                Position = embed ? new Vector2D<int>(-32000, -32000) : new Vector2D<int>(100, 100),
                Title = title,
                VSync = ConfigManager.View.VSync,
                UpdatesPerSecond = 0,
                FramesPerSecond = 0,
                WindowBorder = embed ? WindowBorder.Hidden : WindowBorder.Resizable,
                WindowState = !embed && ConfigManager.View.Fullscreen ? WindowState.Fullscreen : WindowState.Normal,
            };
            // Vulkan (Auto on Windows, or chosen) falls back to the OpenGL chain on any failure.
            // ImGui is created here too, so a failure there still reaches the fallback.
            if (!ConfigManager.View.DesktopWantsVulkan
                || !TryCreateVulkanWindow(options) || !TryLoadVulkanUi())
                CreateGlWindow(options);
            LogWindowEvents(_window!);
            _windowFocused = true;
            _window!.FocusChanged += focused => _windowFocused = focused;
            _window!.Render += OnRender;
            _window.Closing += OnClosing;
            // Silk raises Load inside Initialize; OnLoad runs here instead so a context
            // that fails to open never leaves half-registered panels behind.
            OnLoad();
            Console.WriteLine($"[Host] {RendererName} window ready");

            // GLFW defaults to a generic icon — use the exe/ApplicationIcon instead (Windows).
            if (OperatingSystem.IsWindows()
                && _window.Native?.Win32 is { } win32 && win32.Hwnd != 0)
                ApplyProcessIcon(win32.Hwnd);

            if (embed && OperatingSystem.IsWindows())
                TryEmbedIntoParent(_embedParent);

            // Match shell + hide menu/tab chrome when starting already in fullscreen.
            if (ConfigManager.View.Fullscreen)
                SetFullscreen(true);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[Host] window unavailable: {e.GetType().Name}: {e.Message}");
            Console.Error.WriteLine(
                "[Host] Need OpenGL 3.3+ or OpenGL ES 3.0+. In a VM try: LIBGL_ALWAYS_SOFTWARE=1 ./CrashBandicoot --run <cue>");
            Console.Error.WriteLine("[Host] Or enable 3D acceleration / use a host with a real GPU.");
            // A headless session used to keep running behind a black launcher panel
            // with music and no input (#80). Fail the launch with the reason instead.
            _window?.Dispose();
            _window = null;
            throw new InvalidOperationException(
                $"Could not open the game window: {e.Message}. " +
                "The game needs a GPU driver with OpenGL 3.3 or OpenGL ES 3.0; update the graphics driver.", e);
        }
    }

    /// <summary>Context the window was opened with (#167).</summary>
    static GlContextChoice _context;

    /// <summary>
    /// Open the window with the first context of the Renderer chain the driver
    /// accepts: OpenGL 4.3 Core, then 3.3 Core, then OpenGL ES 3.2/3.1/3.0 (#167, #80).
    /// </summary>
    static void CreateGlWindow(WindowOptions options)
    {
        string? lastError = null;
        foreach (var choice in GlContextChoice.Chain(ConfigManager.View.GraphicsApi))
        {
            Console.WriteLine($"[Host] creating {choice.Name} window…");
            Console.Out.Flush();
            _window = Silk.NET.Windowing.Window.Create(options with { API = choice.Api });
            InstallGlfwErrorLog();
            // Off Windows Silk segfaults inside GLFW when the context cannot be created,
            // so each context is tried on a hidden window first. On Windows Silk throws.
            if (!ProbeGlContext(choice))
            {
                lastError = $"{choice.Name}: {_lastGlfwError ?? "not supported"}";
                Console.Error.WriteLine($"[Host] {lastError}");
                _window.Dispose();
                _window = null;
                continue;
            }
            DisableFullscreenAutoIconify();
            SetContextCreationApi(choice.Egl);
            Console.WriteLine("[Host] window object created, initializing GLFW/GL…");
            Console.Out.Flush();
            try
            {
                _window.Initialize();
            }
            catch (Exception e) when (OperatingSystem.IsWindows())
            {
                lastError = $"{choice.Name}: {e.Message}";
                Console.Error.WriteLine($"[Host] {lastError}");
                _window.Dispose();
                _window = null;
                continue;
            }
            _context = choice;
            Console.WriteLine($"[Host] {choice.Name} context created");
            return;
        }
        throw new InvalidOperationException(
            "no OpenGL 4.3, OpenGL 3.3 or OpenGL ES 3.0 context could be created" +
            (lastError != null ? $" (last error: {lastError})" : ""));
    }

    // Silk.NET throws GLFW errors only on Windows; elsewhere it queues them in a
    // list nobody reads, so a failed GL context on Linux gave no reason at all.
    static SilkGlfw.GlfwCallbacks.ErrorCallback? _glfwErrorLog;
    static string? _lastGlfwError;
    static int _glfwErrorCount;

    static void InstallGlfwErrorLog()
    {
        if (OperatingSystem.IsWindows() || !SilkGlfw.GlfwProvider.GLFW.IsValueCreated) return;
        _glfwErrorLog ??= (code, description) =>
        {
            try
            {
                // Expected noise once the window exists: NO_WINDOW_CONTEXT and
                // PLATFORM_UNAVAILABLE come from Silk probing native handles of other
                // platforms, FEATURE_UNAVAILABLE from window position/icon on Wayland.
                if ((int)code is 0x1000A or 0x1000C or 0x1000E) return;
                var text = $"{code}: {description}";
                if (text == _lastGlfwError) return;
                _lastGlfwError = text;
                if (++_glfwErrorCount <= 20)
                    Console.Error.WriteLine("[GLFW] " + text);
            }
            catch
            {
                // never throw back into native GLFW
            }
        };
        SilkGlfw.GlfwProvider.GLFW.Value.SetErrorCallback(_glfwErrorLog);
    }

    /// <summary>
    /// Off Windows, Silk.NET keeps going when GLFW cannot create the window and then
    /// segfaults inside GLFW on the null handle. Try the same context on a hidden
    /// 1x1 window first so that case moves on to the next context instead.
    /// </summary>
    static unsafe bool ProbeGlContext(GlContextChoice choice)
    {
        if (OperatingSystem.IsWindows() || !SilkGlfw.GlfwProvider.GLFW.IsValueCreated) return true;
        var glfw = SilkGlfw.GlfwProvider.GLFW.Value;
        _lastGlfwError = null;
        glfw.DefaultWindowHints();
        glfw.WindowHint(SilkGlfw.WindowHintBool.Visible, false);
        glfw.WindowHint(SilkGlfw.WindowHintClientApi.ClientApi,
            choice.Es ? SilkGlfw.ClientApi.OpenGLES : SilkGlfw.ClientApi.OpenGL);
        glfw.WindowHint(SilkGlfw.WindowHintContextApi.ContextCreationApi,
            choice.Egl ? SilkGlfw.ContextApi.EglContextApi : SilkGlfw.ContextApi.NativeContextApi);
        glfw.WindowHint(SilkGlfw.WindowHintInt.ContextVersionMajor, choice.Major);
        glfw.WindowHint(SilkGlfw.WindowHintInt.ContextVersionMinor, choice.Minor);
        if (!choice.Es)
            glfw.WindowHint(SilkGlfw.WindowHintOpenGlProfile.OpenGlProfile, SilkGlfw.OpenGlProfile.Core);
        if (choice.ForwardCompatible)
            glfw.WindowHint(SilkGlfw.WindowHintBool.OpenGLForwardCompat, true);
        glfw.WindowHint(SilkGlfw.WindowHintInt.DepthBits, 24);
        glfw.WindowHint(SilkGlfw.WindowHintInt.StencilBits, 8);
        var probe = glfw.CreateWindow(1, 1, "GL probe", null, null);
        glfw.DefaultWindowHints();
        if (probe == null) return false;
        glfw.DestroyWindow(probe);
        return true;
    }

    /// <summary>
    /// Silk sets the client API and version but not GLFW's context creation API,
    /// and it never resets hints, so an EGL choice is set here before Initialize.
    /// </summary>
    static void SetContextCreationApi(bool egl)
    {
        if (OperatingSystem.IsWindows() || !SilkGlfw.GlfwProvider.GLFW.IsValueCreated) return;
        SilkGlfw.GlfwProvider.GLFW.Value.WindowHint(SilkGlfw.WindowHintContextApi.ContextCreationApi,
            egl ? SilkGlfw.ContextApi.EglContextApi : SilkGlfw.ContextApi.NativeContextApi);
    }

    /// <summary>
    /// GLFW minimizes a fullscreen window (and restores the desktop video mode) as
    /// soon as it loses focus. On Linux that fires while the launcher hides and on
    /// some compositors keeps flipping, so fullscreen blinks between the game and a
    /// black screen at ~1 FPS (#129). Windows never takes this path (the game is
    /// embedded in the launcher), so only change it elsewhere.
    /// </summary>
    static void DisableFullscreenAutoIconify()
    {
        if (OperatingSystem.IsWindows() || !SilkGlfw.GlfwProvider.GLFW.IsValueCreated) return;
        SilkGlfw.GlfwProvider.GLFW.Value.WindowHint(SilkGlfw.WindowHintBool.AutoIconify, false);
    }

    static int _windowEventLogCount;

    /// <summary>Log fullscreen/minimize/focus changes on Linux so a report's last-run.txt shows them.</summary>
    static void LogWindowEvents(IWindow window)
    {
        if (OperatingSystem.IsWindows()) return;
        _windowEventLogCount = 0;
        void Log(string text)
        {
            if (++_windowEventLogCount <= 40)
                Console.WriteLine("[Host] window " + text);
        }
        window.StateChanged += state => Log("state " + state);
        window.FocusChanged += focused => Log(focused ? "focused" : "lost focus");
    }

    static void ResetSessionState()
    {
        _closed = false;
        _endSessionRequested = false;
        _ending = false;
        _layoutPending = true;
        _gpu = null;
        _input = null;
        _gl = null;
        _imgui = null;
        _imguiEs = null;
        _glBackend = null;
        _displayTex = _vramTex = _ramTex = 0;
        _discPicker = null;
        ResetVulkanState();
        _embedded = false;
        _embedChild = 0;
        _chromeFsActive = false;
        _ramTask = null;
        _ramReady = false;
        _ramFrame = 0;
        SaveStates.CancelRequests();
    }

    static void TryEmbedIntoParent(nint parent)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (_window?.Native?.Win32 is not { } win32 || parent == 0)
            return;

        var child = win32.Hwnd;
        if (child == 0) return;

        // Borderless child of the launcher panel.
        var style = GetWindowLong(child, GwlStyle);
        style &= ~(WsCaption | WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsSysMenu | WsPopup);
        style |= WsChild | WsVisible | WsClipSiblings;
        SetWindowLong(child, GwlStyle, style);

        SetParent(child, parent);
        _embedChild = child;
        _embedded = true;
        FitEmbeddedToParent();

        // The launcher control that was visible before game mode can retain keyboard
        // focus after SetParent. Give focus to the GLFW child so Silk receives normal
        // key events (game input, ImGui navigation and mod KeyboardEvent callbacks).
        SetFocus(child);
    }

    /// <summary>Keep the OpenGL child sized to the host panel (call on panel resize).</summary>
    public static void FitEmbeddedToParent()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!_embedded || _embedChild == 0 || _embedParent == 0) return;
        if (!GetClientRect(_embedParent, out var rc)) return;
        int w = Math.Max(1, rc.Right - rc.Left);
        int h = Math.Max(1, rc.Bottom - rc.Top);
        MoveWindow(_embedChild, 0, 0, w, h, true);
        if (_window != null)
            _window.Size = new Vector2D<int>(w, h);
    }

    public static void Present(Gpu? gpu)
    {
        _gpu = gpu;
        if (_window == null) return;
        try { _window.DoEvents(); }
        catch (Exception e) {
            Console.WriteLine(e.Message);
        }
        if (_window.IsClosing || _endSessionRequested) { EndSession(); return; }
        InputManager.Poll();
        if (InputManager.ConsumeTopBarToggle())
        {
            ConfigManager.View.HideTopBar = !ConfigManager.View.HideTopBar;
            ConfigManager.SaveView(PanelManager.Panels);
        }
        if (InputManager.ConsumeFullscreenToggle())
        {
            ConfigManager.View.Fullscreen = !ConfigManager.View.Fullscreen;
            SetFullscreen(ConfigManager.View.Fullscreen);
            ConfigManager.SaveView(PanelManager.Panels);
        }
        if (InputManager.ConsumeSessionMarker())
            RecompOne.Runtime.Diagnostics.SessionLog.Marker();
        if (InputManager.ConsumeEditorKey())
            FramePacing.OpenWideEditor();
        if (InputManager.ConsumeCheatMenuToggle())
        {
            if (PanelManager.Get<DevMenuPopup>() is { } dev)
                dev.IsOpen = !dev.IsOpen;
        }
        if (InputManager.ConsumePauseMenuToggle())
        {
            if (!ExitToMapInjector.Active)
            {
                // Single Esc pipeline: Dev Menu, then pause (Settings page back to pause first).
                if (PanelManager.Get<DevMenuPopup>() is { IsOpen: true } dev)
                    dev.HandleEscape();
                else if (PanelManager.Get<PauseMenuPopup>() is { } pause)
                    pause.HandleEscape();
            }
        }
        // Start in place of the game's pause screen, pad Start to resume (StartPauseMenu).
        if (StartPauseMenu.ConsumeToggle() && !ExitToMapInjector.Active
            && PanelManager.Get<PauseMenuPopup>() is { } startPause)
            startPause.IsOpen = !startPause.IsOpen;
        if (StartPauseMenu.ConsumeExit() && PanelManager.Get<PauseMenuPopup>() is { IsOpen: true } exitPause)
            exitPause.ExitToMap();
        if (InputManager.TryConsumeFrameRateIndex(out int fpsIndex)
            && ConfigManager.View.FrameRateHotkeys
            && !ImGuiWantsTextInput()
            && FrameRateSetting.TryApplyIndex(fpsIndex))
            DevHudOverlay.Flash(ViewConfig.FrameRateLabels[fpsIndex]);
        if (ConfigManager.View.SaveStates)
        {
            switch (InputManager.ConsumeSaveStateKey())
            {
                case InputManager.SaveStateKey.Save: SaveStates.RequestSave(SaveStates.Slot); break;
                case InputManager.SaveStateKey.Load: SaveStates.RequestLoad(SaveStates.Slot); break;
                case InputManager.SaveStateKey.PreviousSlot: SaveStates.StepSlot(-1); break;
                case InputManager.SaveStateKey.NextSlot: SaveStates.StepSlot(1); break;
            }
        }
        else
            InputManager.ConsumeSaveStateKey();
        // Mute must survive BiosB.PadRead's late Poll — applied via ApplyOverlay.
        ExitToMapInjector.MuteGameplay =
            PanelManager.Get<PauseMenuPopup>()?.IsOpen == true && !ExitToMapInjector.Active;
        ExitToMapInjector.Tick();
        Cheats.CheatManager.Apply();
        Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Events);
        _window.DoRender();
        Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Swap);
        InputManager.UiOwnsMouse = ImGuiWantsMouse();
        InputManager.UiOwnsKeyboard = ImGuiWantsTextInput();
        // Pause menu may request leave during Draw — end only after ImGui finishes.
        if (_endSessionRequested || _window.IsClosing)
            EndSession();
    }

    static bool ImGuiWantsMouse()
    {
        try
        {
            return ImGui.GetCurrentContext() != IntPtr.Zero && ImGui.GetIO().WantCaptureMouse;
        }
        catch
        {
            return false;
        }
    }

    static bool ImGuiWantsTextInput()
    {
        try
        {
            return ImGui.GetCurrentContext() != IntPtr.Zero && ImGui.GetIO().WantTextInput;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Pump window/input events without presenting a frame (for pad sampling mid-frame).</summary>
    public static void PumpInput()
    {
        if (_window == null) return;
        try { _window.DoEvents(); } catch { }
        if (_window.IsClosing || _endSessionRequested) { EndSession(); return; }
        InputManager.Poll();
        ExitToMapInjector.ApplyOverlay();
    }

    internal static void Pump()
    {
        if (_window == null) return;
        try { _window.DoEvents(); } catch { }
        if (_window.IsClosing || _endSessionRequested) { EndSession(); return; }
        _window.DoRender();
        if (_endSessionRequested || _window.IsClosing)
            EndSession();
    }

    static void EndSession()
    {
        if (_ending) return;
        _ending = true;
        _endSessionRequested = false;
        var embedded = _embedded;
        Runtime.Shutdown();
        if (embedded)
            throw new GameSessionEndedException();
        Environment.Exit(0);
    }

    /// <summary>
    /// Request leaving the game session. Safe to call from ImGui Draw —
    /// the session ends after the current frame finishes rendering.
    /// </summary>
    public static void RequestEndSession() => _endSessionRequested = true;

    static bool _frozen;

    /// <summary>
    /// Pause menu open: park the game thread here and keep drawing the last game frame and
    /// the UI, so nothing in the game advances (cutscenes, demos, music, timers). Returns
    /// when the menu closes, also for Exit to Map; Return to Launcher ends the session in Present.
    /// </summary>
    public static void HoldWhilePaused()
    {
        if (_window == null || !PauseHolds()) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        _frozen = true;
        Audio.Paused = true;
        try
        {
            while (_window != null && PauseHolds())
            {
                Present(_gpu);
                FrameClock.Throttle();
                // Uncapped without VSync would spin the menu at thousands of FPS.
                if (FrameClock.SkipThrottle)
                    PreciseSleep.Sleep(3.0);
                Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Wait);
                Diagnostics.FrameTimer.EndFrame();
            }
        }
        finally
        {
            _frozen = false;
            Audio.Paused = false;
            FramePacing.SkipWallTime(System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }

    static bool PauseHolds() =>
        PanelManager.Get<PauseMenuPopup>()?.IsOpen == true && !ExitToMapInjector.Active;

    public static void Shutdown()
    {
        if (_window != null)
        {
            // Close() only requests shutdown; its Closing callback is not guaranteed
            // to run before control returns to WinForms. Tear down input first so a
            // queued key-up cannot call the disposed ImGui context in the launcher loop.
            OnClosing();
            if (!_window.IsClosing)
                _window.Close();
            _window.Dispose();
            _window = null;
        }
        else
        {
            InputManager.Shutdown();
        }
        _embedParent = 0;
        _embedChild = 0;
        _embedded = false;
        // Avoid launcher SaveView seeing a dangling ImGui context after the session ends.
        try { if (ImGui.GetCurrentContext() != IntPtr.Zero) ImGui.SetCurrentContext(IntPtr.Zero); }
        catch { /* ImGui may already be torn down */ }
    }

    static bool _chromeFsActive;
    static bool _savedHideTopBar;
    static bool _endSessionRequested;
    static bool _ending;

    public static void SetFullscreen(bool on)
    {
        ApplyFullscreenChrome(on);

        if (OperatingSystem.IsWindows() && _embedded && _embedParent != 0)
        {
            // Child HWND can't take exclusive fullscreen — ask the launcher shell
            // (borderless cover of the monitor). Fall back to maximize if no host handler.
            if (!Runtime.TryHostFullscreen(on))
            {
                var root = GetAncestor(_embedParent, GaRoot);
                if (root != 0)
                    ShowWindow(root, on ? SwMaximize : SwRestore);
            }
            FitEmbeddedToParent();
            return;
        }

        if (_window == null) return;
        // Window options already opened it fullscreen; a second SetWindowMonitor
        // re-acquires the monitor (video mode, compositor bypass) for nothing.
        var state = on ? WindowState.Fullscreen : WindowState.Normal;
        if (_window.WindowState != state)
            _window.WindowState = state;
    }

    /// <summary>
    /// Immersive mode: hide Settings/Mods/Debug menu. Output tab is hidden separately
    /// by <see cref="OutputPanel"/> when Fullscreen is on.
    /// </summary>
    static void ApplyFullscreenChrome(bool on)
    {
        if (on)
        {
            if (!_chromeFsActive)
            {
                _savedHideTopBar = ConfigManager.View.HideTopBar;
                _chromeFsActive = true;
            }
            ConfigManager.View.HideTopBar = true;
        }
        else if (_chromeFsActive)
        {
            ConfigManager.View.HideTopBar = _savedHideTopBar;
            _chromeFsActive = false;
            // Re-dock Output after immersive ##FullscreenOutput stopped submitting "Output".
            _layoutPending = true;
        }
    }

    /// <summary>
    /// Enable the experimental 16:9 world renderer. Supported gameplay scenes
    /// reveal additional geometry at the original projection scale, and objects
    /// in the extra view keep drawing. Other scenes retain 4:3 until supported.
    /// </summary>
    public static void ApplyWidescreen(bool on)
    {
        Hle.GpuHle.WideAspect = on ? 16f / 9f : 0f;
        Hle.GpuHle.RefreshWideFov();
    }

    /// <summary>Enable/disable host swap-interval VSync and relax software frame throttle.</summary>
    public static void ApplyVSync(bool on)
    {
        ConfigManager.View.VSync = on;
        ApplyFramePacing();
    }

    /// <summary>Push FrameRate + VSync into FrameClock / the Silk window.</summary>
    public static void ApplyFramePacing()
    {
        var view = ConfigManager.View;
        int rate = view.FrameRate;
        // PAL speed is a software cap below the monitor rate: VSync alone would present at 60.
        FrameClock.SkipThrottle = rate == ViewConfig.FrameRateUncapped
            || (view.VSync && rate != ViewConfig.FrameRatePalSpeed);
        FrameClock.TargetHz = rate switch
        {
            ViewConfig.FrameRatePalSpeed => 25,
            120 => 120,
            240 => 240,
            _ => 60,
        };
        FramePacing.OnFrameRateChanged();
        if (_vkSwapchain != null)
        {
            // No GL swap interval on a Vulkan window: FIFO vs MAILBOX/IMMEDIATE.
            _vkSwapchain.VSync = view.VSync;
            return;
        }
        if (_window == null) return;
        try { _window.VSync = view.VSync; }
        catch { /* some backends reject runtime changes */ }
    }

    public static bool IsKeyDown(Key k) => InputManager.IsKeyDown(k);

    public static void RequestDiscPath() => _discPicker?.Show();

    public static void WaitForValidDisc() // wait for disc path to be valid before running it!!
    {
        if (_window == null) return;

        while (StartupNotice.NeedsAck)
        {
            try { _window.DoEvents(); } catch { }
            if (_window.IsClosing) { EndSession(); return; }
            InputManager.Poll();
            _window.DoRender();
        }

        while (true)
        {
            var path = ConfigManager.Game.CdPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return;

            try { _window.DoEvents(); } catch { }
            if (_window.IsClosing) { EndSession(); return; }
            InputManager.Poll();
            _window.DoRender();
        }
    }

    const int WmSetIcon = 0x0080;
    const nint IconSmall = 0;
    const nint IconBig = 1;

    static void ApplyProcessIcon(nint hwnd)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || hwnd == 0) return;
            _ = ExtractIconEx(exe, 0, out var large, out var small, 1);
            if (large != 0)
                SendMessage(hwnd, WmSetIcon, IconBig, large);
            if (small != 0)
                SendMessage(hwnd, WmSetIcon, IconSmall, small);
        }
        catch
        {
            // keep default window icon
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint SetParent(nint hWndChild, nint hWndNewParent);

    [DllImport("user32.dll")]
    static extern nint SetFocus(nint hWnd);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool MoveWindow(nint hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string lpszFile, int nIconIndex, out nint phiconLarge, out nint phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetClientRect(nint hWnd, out Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint GetAncestor(nint hWnd, uint gaFlags);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    static void OnLoad()
    {
        // The Vulkan path already opened input for its ImGui controller.
        _input ??= _window!.CreateInput();
        InputManager.Initialize(_input);

        if (UsingVulkan) LoadVulkanRenderer();
        else LoadGlRenderer();

        PanelManager.Register(new OutputPanel());
        PanelManager.Register(new VramViewerPanel());
        PanelManager.Register(new CpuStatePanel());
        PanelManager.Register(new RamMapPanel());
        PanelManager.Register(new MemoryEditorPanel());
        PanelManager.Register(new SpuViewerPanel());
        PanelManager.Register(new CdDebugPanel());
        PanelManager.Register(new ConsolePanel());
        PanelManager.Register(new OverlayEventsPanel());
        PanelManager.Register(new Modding.ModsPopup());
        PanelManager.Register(new DevMenuPopup());
        PanelManager.Register(new PauseMenuPopup());
        PanelManager.Register(new AboutPopup());

        SettingsRegistry.Register(new InputSettingsSection());
        SettingsRegistry.Register(new DisplaySettingsSection());
        SettingsRegistry.Register(new AudioSettingsSection());

        DevMenuRegistry.Register(new CheatsDevMenuSection());
        DevMenuRegistry.Register(new LevelsDevMenuSection());
        DevMenuRegistry.Register(new LevelWarpDevMenuSection());
        DevMenuRegistry.Register(new DisplayDevMenuSection());
        DevMenuRegistry.Register(new FreeCamDevMenuSection());
        FreeCam.Message = DevHudOverlay.Flash;
        DevMenuRegistry.Register(new RenderingDevMenuSection());
        DevMenuRegistry.Register(new AudioDevMenuSection());
        DevMenuRegistry.Register(new ModsDevMenuSection());
        DevMenuRegistry.Register(new DebugDevMenuSection());
        DevMenuRegistry.Register(new EngineDevMenuSection());

        _discPicker = new DiscPickerPopup();
        PanelManager.Register(_discPicker);

        ConfigManager.ApplyViewToPanels(PanelManager.Panels);

        var cdPath = ConfigManager.Game.CdPath;
        if (string.IsNullOrWhiteSpace(cdPath) || !File.Exists(cdPath))
            _discPicker.Show();
    }

    static void LoadGlRenderer()
    {
        _gl = GL.GetApi(_window);
        _gl.ClearColor(0.08f, 0.08f, 0.08f, 1f);

        var fb = _window!.FramebufferSize;
        _gl.Viewport(0, 0, (uint)fb.X, (uint)fb.Y);
        _window.FramebufferResize += size => _gl?.Viewport(0, 0, (uint)size.X, (uint)size.Y);
        _displayTex = CreateTexture(_gl);
        _vramTex= CreateTexture(_gl);
        _ramTex = CreateTexture(_gl);

        int internalRes = ConfigManager.View.InternalResolution;
        Hle.GlVram.Scale = internalRes;
        var driver = GlDriverInfo.Capture(_gl, _context.Es, name => _window!.GLContext!.GetProcAddress(name));
        Console.WriteLine($"[Host] renderer {_context.Name}: {driver.Summary}");
        _glBackend = new Hle.GlBackend(_gl);
        driver.Configure(_glBackend);
        _glBackend.InitGl(_context.Es, driver.FramebufferFetch, driver.GlslEsVersion);
        if (!_glBackend.Ready)
            Console.Error.WriteLine(driver.HleBlendSupported
                ? $"[Host] GPU renderer failed ({_glBackend.LastDiagnostic}); using the software renderer"
                : "[Host] driver has no framebuffer fetch or dual-source blending; using the software renderer");
        Hle.GpuHle.Active = _glBackend.Ready;
        Hle.GpuHle.Backend = _glBackend;
        ApplyHleSettings(internalRes);

        if (_context.Es)
            _imguiEs = new GlesImGuiController(_gl, _window, new ImGuiInputContext(_input!), ConfigureImGui);
        else
            _imgui = new ImGuiController(_gl, _window, new ImGuiInputContext(_input!), null, ConfigureImGui);
    }

    /// <summary>Renderer options shared by the OpenGL and Vulkan backends.</summary>
    static void ApplyHleSettings(int internalRes)
    {
        Hle.GpuHle.NativeResolution = internalRes <= 1;
        Hle.GpuHle.TextureFilter = ConfigManager.View.TextureFilter;
        Hle.GpuHle.TextureFilterStrength = ConfigManager.View.TextureFilterStrength;
        Hle.GpuHle.Dedither = ConfigManager.View.Dedither;
        Hle.GpuHle.ScaledDither = ConfigManager.View.ScaledDither;
        Hle.GpuHle.Dejitter = ConfigManager.View.Dejitter;
        Hle.GpuHle.PresentNearest = ConfigManager.View.PresentNearest;
        Hle.GpuHle.CrtFilter = ConfigManager.View.CrtFilter;
        Hle.GpuHle.CrtCurvature = ConfigManager.View.CrtCurvature;
        ApplyWidescreen(ConfigManager.View.Widescreen);
        ApplyVSync(ConfigManager.View.VSync);

        AutoTune.MaxResolution = 8;
        AutoTune.DisplayMaxHz = _window?.Monitor?.VideoMode.RefreshRate ?? 0;
        AutoTune.ApplyLive = () => GraphicsPresets.ApplyLive(ConfigManager.View);
        AutoTune.SaveConfig = () => ConfigManager.SaveView(PanelManager.Panels);
    }

    static void ConfigureImGui()
    {
        var io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
        io.ConfigWindowsMoveFromTitleBarOnly = true;
        unsafe { io.NativePtr->IniFilename = null; }
        CrashUi.LoadFonts();

        // Load saved sizes/positions for debug panels, but always re-dock Output
        // to the center — a bad interface.ini (or launcher SaveView with a stale
        // ImGui context) used to leave Output as a tiny floating 640×480 window.
        _ = Config.ConfigManager.ApplyImGuiLayout();
        _layoutPending = true;
    }

    /// <summary>
    /// Silk's ImGuiController computes the framebuffer scale with int division, so
    /// at a fractional Wayland scale (175%: 2240/1280) it gets 1 and ImGui draws the
    /// whole UI into the bottom-left corner of the window (#187). ImGui reads the
    /// value in Render, so correcting it after Update applies to this frame.
    /// </summary>
    static void FixFramebufferScale()
    {
        var io = ImGui.GetIO();
        var fb = _window!.FramebufferSize;
        if (io.DisplaySize.X > 0 && io.DisplaySize.Y > 0)
            io.DisplayFramebufferScale = new Vector2(fb.X / io.DisplaySize.X, fb.Y / io.DisplaySize.Y);
    }

    static void ApplyUiScale()
    {
        if (_window == null) return;
        var fb = _window.FramebufferSize;
        // 1280×720 baseline; grow on 1440p/4K so popups aren't tiny.
        float s = Math.Clamp(Math.Min(fb.X / 1280f, fb.Y / 720f), 1f, 2.25f);
        ImGui.GetIO().FontGlobalScale = s;
    }

    static void OnRender(double dt)
    {
        if (UsingVulkan)
        {
            OnRenderVulkan(dt);
            return;
        }
        Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Events);
        var gl = _gl!;
        // Pad input for the pause menu is queued before ImGui's NewFrame.
        PauseMenuPad.Update();
        if (_imguiEs != null) _imguiEs.Update((float)dt);
        else
        {
            _imgui!.Update((float)dt);
            FixFramebufferScale();
        }
        ApplyUiScale();
        Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Ui);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        var fbDef = _window!.FramebufferSize;
        gl.Viewport(0, 0, (uint)fbDef.X, (uint)fbDef.Y);
        gl.ClearColor(0.08f, 0.08f, 0.08f, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit);

        bool ramMapOpen = TickDebugViews();

        var gpu = _gpu;
        if (gpu != null)
        {
            if (_frozen)
            {
                // Paused (HoldWhilePaused): keep the last presented texture. Re-presenting
                // idle render targets would drop the 16:9 margins after a few frames.
            }
            else if (Hle.GpuHle.Active && _glBackend is { Ready: true } && gpu.DisplayEnabled)
            {
                var wf = _window!.FramebufferSize;
                int displayY = gpu.DisplayY;
                int displayHeight = gpu.DisplayHeight;
                CropNtscOverscan(ref displayY, ref displayHeight);
                var (tex, tw, th, aspect) = _glBackend.PresentDisplay(
                    gpu.DisplayX, displayY,
                    gpu.DisplayWidth, displayHeight,
                    gpu.Display24Bit,
                    outW: wf.X, outH: wf.Y);
                if (tex != 0)
                    OutputPanel.SetTexture(tex, tw, th, aspect, displayHeight);
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
                gl.Viewport(0, 0, (uint)wf.X, (uint)wf.Y);
            }
            else
            {
                UploadDisplayTexture(gl, gpu);
            }

            if (PanelManager.Get<VramViewerPanel>()?.IsOpen == true)
                UploadVramTexture(gl, gpu);
        }

        if (ramMapOpen)
        {
            QueueRamConvert();
            if (_ramReady) FlushRamTexture(gl);
        }
        Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Render);

        DrawUi();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.Viewport(0, 0, (uint)fbDef.X, (uint)fbDef.Y);
        if (_imguiEs != null) _imguiEs.Render();
        else _imgui!.Render();
        Diagnostics.FrameTimer.Mark(Diagnostics.FrameTimer.Phase.Ui);
    }

    /// <summary>Frame diagnostics and RAM logging for the debug panels. True when the RAM map is open.</summary>
    static bool TickDebugViews()
    {
        Diagnostics.HostDiagnostics.TickFrame();
        Runtime.RamLog.Tick();
        bool ramMapOpen = PanelManager.Get<RamMapPanel>()?.IsOpen == true;
        bool memEditOpen = PanelManager.Get<MemoryEditorPanel>()?.IsOpen == true;
        if (ramMapOpen || memEditOpen)
            Runtime.RamLog.EnsureAllocated();
        Memory.RamLogger.TrackReads = ramMapOpen || memEditOpen;
        return ramMapOpen;
    }

    /// <summary>Every ImGui window of the frame: menus, panels, popups and HUD overlays.</summary>
    static void DrawUi()
    {
        if (!ConfigManager.View.HideTopBar)
            MainMenuBar.Draw();

        DrawDockspace();
        PanelManager.DrawPanels();
        MenuRegistry.DrawWindows();
        Modding.ModLoadingPopup.Draw();
        NoticePopup.Draw();
        if (StartupNotice.NeedsAck) StartupNotice.Draw();
        BoxCounterOverlay.Draw();
        GemHintsOverlay.Draw();
        ModHudOverlay.Draw();
        FreeCamOverlay.Draw();
        DevHudOverlay.Draw();
    }

    static void DrawDockspace()
    {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos);
        ImGui.SetNextWindowSize(viewport.WorkSize);
        ImGui.SetNextWindowViewport(viewport.ID);

        const ImGuiWindowFlags hostFlags = ImGuiWindowFlags.NoDocking | 
                                           ImGuiWindowFlags.NoTitleBar |
                                           ImGuiWindowFlags.NoCollapse |
                                           ImGuiWindowFlags.NoResize |
                                           ImGuiWindowFlags.NoMove |
                                           ImGuiWindowFlags.NoBringToFrontOnFocus |
                                           ImGuiWindowFlags.NoBackground;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.Begin("##DockHost", hostFlags);
        ImGui.PopStyleVar(3);
        uint dockId = ImGui.GetID("##MainDock");
        // Only count real content/debug panels — Settings/Mods popups must not
        // flip DockSpace flags (old code used an invalid 4096 flag when count<=1).
        int contentOpen = PanelManager.Panels.Count(p =>
            p.IsOpen &&
            p is not AboutPopup and not Modding.ModsPopup
                and not DiscPickerPopup and not DevMenuPopup and not PauseMenuPopup);
        var dockFlags = ImGuiDockNodeFlags.PassthruCentralNode | ImGuiDockNodeFlags.AutoHideTabBar;
        if (contentOpen <= 1)
            dockFlags |= ImGuiDockNodeFlags.NoDockingSplit | ImGuiDockNodeFlags.NoUndocking;
        ImGui.DockSpace(dockId, Vector2.Zero, dockFlags);

        if (_layoutPending)
        {
            _layoutPending = false;
            DockBuilder.SetupCenterLayout(dockId, viewport.WorkSize, "Output", dockFlags);
        }

        ImGui.End();
    }

    static void OnClosing()
    {
        if (_closed) return;
        _closed = true;
        ConfigManager.SaveView(PanelManager.Panels);
        ConfigManager.SaveGame();
        PanelManager.Shutdown();
        InputManager.Shutdown();
        _glBackend?.Dispose();
        _imgui?.Dispose();
        _imguiEs?.Dispose();
        _imguiVk?.Dispose();
        _imguiVk = null;
        // ImGuiController.Dispose only frees renderer resources; the input context
        // owns the keyboard callbacks and must be disposed to unsubscribe them.
        _input?.Dispose();
        _input = null;
        _gl?.DeleteTexture(_displayTex);
        _gl?.DeleteTexture(_vramTex);
        _gl?.DeleteTexture(_ramTex);
        // After ImGui: its textures and pipeline belong to the Vulkan device.
        DisposeVulkan();
    }

    static uint CreateTexture(GL gl)
    {
        var tex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, tex);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        return tex;
    }

    static void UploadDisplayTexture(GL gl, Gpu gpu)
    {
        int w = gpu.DisplayWidth, y = gpu.DisplayY, h = gpu.DisplayHeight;
        CropNtscOverscan(ref y, ref h);
        if (!gpu.DisplayEnabled || w <= 0 || h <= 0) return;
        int needed = w * h * 3;
        if (_rgbDisplay.Length < needed) _rgbDisplay = new byte[needed];
        ConvertDisplay(gpu, w, y, h);
        gl.BindTexture(TextureTarget.Texture2D, _displayTex);
        gl.TexImage2D<byte>(TextureTarget.Texture2D, 0, InternalFormat.Rgb, (uint)w, (uint)h, 0,
            PixelFormat.Rgb, PixelType.UnsignedByte, _rgbDisplay.AsSpan(0, needed));
        OutputPanel.SetTexture(_displayTex, w, h);
    }

    static void CropNtscOverscan(ref int displayY, ref int displayHeight)
    {
        // Crash renders 216 content lines inside its 240-line NTSC display area.
        // The remaining twelve rows at each edge are blank TV overscan, not part
        // of the image, so presenting them produces visible horizontal bands.
        int crop = displayHeight switch { 240 => 12, 480 => 24, _ => 0 };
        if (crop == 0) return;
        displayY += crop;
        displayHeight -= crop * 2;
    }

    static ushort[] _vramView = new ushort[Gpu.VramWidth * Gpu.VramHeight];
    static void UploadVramTexture(GL gl, Gpu gpu)
    {
        const int sz = Gpu.VramWidth * Gpu.VramHeight * 3;
        if (_rgbVram.Length < sz) _rgbVram = new byte[sz];
        ushort[] src;
        if (Hle.GpuHle.Active && _glBackend is { Ready: true })
        {
            _glBackend.ReadVram(0, 0, Gpu.VramWidth, Gpu.VramHeight, _vramView);
            src = _vramView;
        }
        else src = gpu.Vram;
        ConvertVramToBuffer(src, _rgbVram);
        gl.BindTexture(TextureTarget.Texture2D, _vramTex);
        gl.TexImage2D<byte>(TextureTarget.Texture2D, 0, InternalFormat.Rgb, Gpu.VramWidth, Gpu.VramHeight, 0, PixelFormat.Rgb, PixelType.UnsignedByte, _rgbVram.AsSpan(0, sz));
        VramViewerPanel.SetTexture(_vramTex, Gpu.VramWidth, Gpu.VramHeight);
    }

    static void EnsureRamMapBuffers()
    {
        if (_ramFront != null) return;
        int n = Memory.RamLogger.Width * Memory.RamLogger.Height * 4;
        _ramFront = new byte[n];
        _ramBack = new byte[n];
    }

    static void QueueRamConvert()
    {
        EnsureRamMapBuffers();
        Runtime.RamLog.EnsureAllocated();
        if (_ramTask is { IsCompleted: false }) return;
        if (++_ramFrame < 6) return;
        _ramFrame = 0;
        var psMem = Runtime.Mem as Memory.PSMemory;
        if (psMem == null) return;
        var ram = psMem.RamBuffer;
        var back = _ramBack!;
        _ramTask = Task.Run(() => Runtime.RamLog.BuildTexture(ram, back))
            .ContinueWith(_ =>
            {
                (_ramFront, _ramBack) = (_ramBack, _ramFront);
                _ramReady = true;
            }, TaskContinuationOptions.ExecuteSynchronously);
    }

    static void FlushRamTexture(GL gl)
    {
        if (_ramFront == null) return;
        _ramReady = false;
        gl.BindTexture(TextureTarget.Texture2D, _ramTex);
        gl.TexImage2D<byte>(TextureTarget.Texture2D, 0, InternalFormat.Rgba,
            Memory.RamLogger.Width, Memory.RamLogger.Height, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, _ramFront);
        RamMapPanel.SetTexture(_ramTex);
    }

    static void ConvertDisplay(Gpu gpu, int w, int displayY, int h)
    {
        var vram = gpu.Vram;
        int dx = gpu.DisplayX, dy = displayY;
        int o = 0;
        if (gpu.Display24Bit)
        {
            for (int y = 0; y < h; y++)
            {
                int lineByte = ((dy + y) * Gpu.VramWidth + dx) * 2;
                for (int x = 0; x < w; x++)
                {
                    int bo = lineByte + x * 3;
                    _rgbDisplay[o++] = VramByte(vram, bo);
                    _rgbDisplay[o++] = VramByte(vram, bo + 1);
                    _rgbDisplay[o++] = VramByte(vram, bo + 2);
                }
            }
        }
        else
        {
            for (int y = 0; y < h; y++)
            {
                int line = ((dy + y) & (Gpu.VramHeight - 1)) * Gpu.VramWidth;
                for (int x = 0; x < w; x++)
                {
                    ushort px = vram[line + ((dx + x) & (Gpu.VramWidth - 1))];
                    _rgbDisplay[o++] = (byte)((px & 0x1F) << 3);
                    _rgbDisplay[o++] = (byte)(((px >> 5) & 0x1F) << 3);
                    _rgbDisplay[o++] = (byte)(((px >> 10) & 0x1F) << 3);
                }
            }
        }
    }

    static void ConvertVramToBuffer(ushort[] vram, byte[] output)
    {
        int o = 0;
        for (int y = 0; y < Gpu.VramHeight; y++)
        for (int x = 0; x < Gpu.VramWidth; x++)
        {
            ushort px = vram[y * Gpu.VramWidth + x];
            output[o++] = (byte)((px & 0x1F) << 3);
            output[o++] = (byte)(((px >> 5) & 0x1F) << 3);
            output[o++] = (byte)(((px >> 10) & 0x1F) << 3);
        }
    }

    static byte VramByte(ushort[] vram, int byteOffset)
    {
        int hw = (byteOffset >> 1) & (Gpu.VramWidth * Gpu.VramHeight - 1);
        ushort v = vram[hw];
        return (byte)((byteOffset & 1) == 0 ? v & 0xFF : v >> 8);
    }
}
