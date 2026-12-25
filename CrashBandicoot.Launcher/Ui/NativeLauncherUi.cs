using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text.Json;

namespace CrashBandicoot.Launcher.Ui;

/// <summary>
/// Native WinForms launcher surface (menu, sheets, prepare overlay).
/// </summary>
public sealed partial class NativeLauncherUi : UserControl, ILauncherUi
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    static readonly (string Label, string Id)[] KeyFields =
    [
        ("Cross", "cross"), ("Circle", "circle"), ("Square", "square"), ("Triangle", "triangle"),
        ("Start", "start"), ("Select", "select"),
        ("Up", "up"), ("Down", "down"), ("Left", "left"), ("Right", "right"),
        ("Cheat menu", "cheatMenu"),
    ];

    static readonly string[] SettingsTabNames = ["Display", "Graphics", "Audio", "Gameplay"];

    static readonly Dictionary<string, string> FocusLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cue"] = "Problem with the .cue",
        ["chd"] = "Problem with the .chd",
        ["bin"] = "Problem with the .bin",
        ["pair"] = ".cue + .bin pair",
        ["game"] = "Wrong game / region",
        ["other"] = "Launcher error",
    };

    readonly Panel _stage = new() { Dock = DockStyle.Fill };
    // ~60 Hz for the menu icon animations; the crate bob is scaled by real dt.
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 16 };
    readonly System.Diagnostics.Stopwatch _animClock = System.Diagnostics.Stopwatch.StartNew();
    double _animLast;
    readonly List<MenuHit> _menuHits = [];

    Image? _map;
    Font? _fontCrash;
    Font? _fontRecomp;
    Font? _fontMenu;
    Font? _fontMenuHot;
    Font? _fontChip;
    Font? _fontFooter;
    Font? _fontVer;
    Font? _fontInfo;
    Font? _fontMark;

    Rectangle _crateRect;
    Rectangle _infoRect;
    Rectangle _chipRect;
    Rectangle _brandCrashRect;
    Rectangle _brandRecompRect;
    int _hoverMenu = -1;
    bool _hoverInfo;
    bool _hoverChip;
    // Select disc breathes green while there is nothing playable yet.
    float _chipPulseTime;
    const float ChipPulsePeriod = 1.8f;
    bool ChipNeedsAttention => !_canStart && !_preparing;
    // "Start game" letters pop in one by one when the game becomes ready.
    // About 1 s total and the row is clickable from the first frame.
    float _startRevealTime = -1f;
    const float RevealLetterTime = 0.40f;
    const float RevealStagger = 0.0667f;
    /// <summary>Controller/keyboard focus: 0–5 menu, 6 info, 7 disc chip.</summary>
    const int MenuCount = 6;
    const int FocusInfo = 6;
    const int FocusChip = 7;
    const int FocusCount = 8;

    int _focusIndex;
    // Start Game is disabled until the disc check finishes; focus it then unless the player moved.
    bool _startFocusPending = true;
    bool _canStart;
    float _cratePhase;
    // Hot-row icon ease and animation phase per menu entry (MenuIcons).
    readonly float[] _menuT = new float[MenuCount];
    readonly float[] _menuPhase = new float[MenuCount];
    string _status = "";
    string _statusKind = "";
    string _discPath = "";
    string _version = "v2.9";
    bool _disposed;
    readonly LauncherGamepad _pad = new();

    // Sheets / overlays
    // Game prepare: drawn as a bar in the footer (replaces chip + path).
    bool _preparing;
    float _prepFraction;
    string _prepDetail = "";
    Panel? _sheetHost;
    Panel? _activeSheet;
    bool _sheetFill;
    /// <summary>Whether the Samples & stubs group is expanded in the Mods sheet.</summary>
    bool _modsStubExpanded;
    /// <summary>Settings tab shown when the sheet opens again (kept while the launcher runs).</summary>
    int _settingsTab;

    // Settings / controls / cheats / mods state buffers
    readonly Dictionary<string, KeyCaptureBox> _keyBoxes = new(StringComparer.Ordinal);
    ThemeSlider? _vol;
    ThemeCheck? _muted;
    ThemeCheck? _lowLatencyAudio;
    ThemeCheck? _fullscreen;
    ThemeCheck? _widescreen;
    ThemeCheck? _interpolatedFps;
    ComboBox? _frameRate;
    ComboBox? _internalRes;
    ComboBox? _renderer;
    ComboBox? _texFilter;
    ThemeSlider? _filterStrength;
    Label? _filterStrengthLabel;
    ThemeCheck? _dedither;
    ThemeCheck? _hiResDither;
    ThemeCheck? _dejitter;
    ThemeCheck? _crtFilter;
    ThemeCheck? _crtCurvature;
    ThemeCheck? _autoTune;
    ThemeCheck? _saveLives;
    ThemeCheck? _analogMovement;
    ThemeCheck? _boxCounter;
    ThemeCheck? _classicBoxCounter;
    ThemeCheck? _classicBoxCounterOnBreak;
    ThemeCheck? _gemHints;
    ThemeCheck? _gemSparkle;
    ThemeCheck? _singleBoxDrop;
    ThemeCheck? _newGemOnly;
    ThemeCheck? _pityMask;
    ThemeCheck? _introOnNewGame;
    ThemeCheck? _doubleWumpaCrate;
    ThemeCheck? _mapWrapAround;
    ThemeCheck? _cortexPowerFirst;
    ThemeCheck? _fixOversights;
    ThemeCheck? _startPauseMenu;
    ThemeCheck? _cheatLives;
    ThemeCheck? _cheatLevel;
    ThemeCheck? _cheatGod;
    ThemeCheck? _cheatFly;
    ThemeCheck? _frameRateHotkeys;
    ThemeCheck? _saveStates;
    ThemeCheck? _freeCamHotkey;
    readonly Dictionary<string, ThemeCheck> _modChecks = new(StringComparer.OrdinalIgnoreCase);
    JsonElement _pendingDiscoveredMods;

    public NativeLauncherUi()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        Dock = DockStyle.Fill;
        BackColor = NativeTheme.Night;

        _stage.SetStylePublic();
        _stage.Dock = DockStyle.Fill;
        _stage.BackColor = NativeTheme.Night;
        _stage.Paint += OnStagePaint;
        _stage.Resize += (_, _) => LayoutHits();
        _stage.MouseMove += OnStageMouseMove;
        _stage.MouseLeave += (_, _) =>
        {
            _hoverMenu = -1;
            _hoverInfo = _hoverChip = false;
            _stage.Cursor = Cursors.Default;
            _stage.Invalidate();
        };
        _stage.MouseClick += OnStageMouseClick;
        _stage.TabStop = true;
        Controls.Add(_stage);

        VisibleChanged += (_, _) =>
        {
            if (_disposed) return;
            if (Visible)
            {
                _pad.TryEnsureInit();
                _anim.Start();
            }
            else
            {
                // Free the SDL pad so the runtime can open it for gameplay.
                _pad.Release();
                _anim.Stop();
            }
        };

        _anim.Tick += (_, _) =>
        {
            var now = _animClock.Elapsed.TotalSeconds;
            var dt = (float)Math.Min(0.1, now - _animLast);
            _animLast = now;
            _cratePhase += 0.065f * dt / 0.033f;
            if (_cratePhase > MathF.PI * 2) _cratePhase -= MathF.PI * 2;
            _stage.Invalidate(_crateRect.InflateCopy(12, 16));
            if (ChipNeedsAttention)
            {
                _chipPulseTime += dt;
                _stage.Invalidate(_chipRect.InflateCopy(10, 10));
            }
            else
            {
                _chipPulseTime = 0f;
            }
            AnimateMenu(dt);
            AnimateStartReveal(dt);
            PollController();
        };
    }

    public Control? AsControl => this;

    public event EventHandler<LauncherUiMessageEventArgs>? MessageReceived;

    public Task InitializeAsync(string uiDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uiDirectory);
        NativeTheme.LoadFonts(uiDirectory);
        RecompOne.Runtime.Host.Window.TextShaper.Warm(k => BeginInvoke(() => GlyphToast.Pop(this, k)));

        _fontCrash = NativeTheme.MakeBungee(64);
        _fontRecomp = NativeTheme.MakeBungee(28);
        _fontMenu = NativeTheme.MakeBungee(38);
        _fontMenuHot = NativeTheme.MakeBungee(38);
        _fontChip = NativeTheme.MakeNunito(15, extraBold: true);
        _fontFooter = NativeTheme.MakeNunito(15);
        _fontVer = NativeTheme.MakeNunito(26);
        _fontInfo = NativeTheme.MakeBungee(18);
        _fontMark = NativeTheme.MakeBungee(112);

        var mapPath = Path.Combine(uiDirectory, "world_map.png");
        if (File.Exists(mapPath))
        {
            using var fs = File.OpenRead(mapPath);
            _map = Image.FromStream(fs);
        }

        BuildOverlays();
        LayoutHits();
        EnsureFocusValid();
        _pad.TryEnsureInit();
        _anim.Start();

        // Defer ready so host has subscribed MessageReceived (InitAsync order).
        BeginInvoke(() =>
        {
            Emit(new { type = "ready" });
            _stage.Focus();
        });
        // 3.0: switch off store mods that were withdrawn since the last start.
        RecompOne.Runtime.Modding.StoreFront.StoreUi.CheckBlockedAtStart(
            a => { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); }, ShowBlockedMods);
        return Task.CompletedTask;
    }

    public void PostJson(string json)
    {
        if (_disposed || IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => PostJson(json));
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            switch (typeEl.GetString())
            {
                case "state":
                    if (root.TryGetProperty("state", out var state))
                        ApplyState(state);
                    break;
                case "prepare":
                    ShowPrep(true);
                    var frac = root.TryGetProperty("fraction", out var f) && f.TryGetSingle(out var fv) ? fv : 0f;
                    var detail = root.TryGetProperty("detail", out var d) ? d.GetString() : null;
                    SetPrepProgress(frac, detail);
                    break;
                case "prepareDone":
                    ShowPrep(false);
                    break;
                case "desktopWarning":
                    ShowDesktopWarning(root);
                    break;
                case "error":
                    ShowError(root);
                    break;
            }
        }
        catch
        {
            // ignore malformed host payloads
        }
    }

    void Emit(object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        MessageReceived?.Invoke(this, new LauncherUiMessageEventArgs(json));
    }

    void ApplyState(JsonElement state)
    {
        if (state.TryGetProperty("version", out var ver) && ver.GetString() is { } v)
            _version = "v" + v;
        if (state.TryGetProperty("status", out var st))
            _status = st.GetString() ?? "";
        if (state.TryGetProperty("statusKind", out var sk))
            _statusKind = sk.GetString() ?? "";
        if (state.TryGetProperty("canStart", out var cs))
        {
            var couldStart = _canStart;
            _canStart = cs.ValueKind == JsonValueKind.True;
            if (_canStart && !couldStart) _startRevealTime = 0f;   // game just became ready
        }
        if (state.TryGetProperty("discPath", out var dp))
            _discPath = (dp.GetString() ?? "").Trim();
        else if (state.TryGetProperty("discName", out var dn))
            _discPath = dn.GetString() ?? "";

        if (state.TryGetProperty("keys", out var keys))
        {
            foreach (var (_, id) in KeyFields)
            {
                if (_keyBoxes.TryGetValue(id, out var box) &&
                    !box.IsDisposed &&
                    keys.TryGetProperty(id, out var kv) &&
                    kv.GetString() is { } s)
                    box.BoundKey = s;
            }
        }

        SetFloat(_vol, state, "masterVolume", 0, 100, x => (int)Math.Round(x * 100));
        SetCheck(_muted, state, "muted");
        SetCheck(_lowLatencyAudio, state, "lowLatencyAudio");
        SetCheck(_fullscreen, state, "fullscreen");
        SetCheck(_widescreen, state, "widescreen");
        SetCheck(_interpolatedFps, state, "interpolatedFps");
        if (state.TryGetProperty("frameRate", out var fr) && fr.TryGetInt32(out var fps))
            SetCombo(_frameRate, fps);
        if (state.TryGetProperty("internalResolution", out var ir) && ir.TryGetInt32(out var scale))
            SetCombo(_internalRes, scale);
        if (state.TryGetProperty("graphicsApi", out var ga) && ga.TryGetInt32(out var api))
            SetCombo(_renderer, api);
        if (state.TryGetProperty("textureFilter", out var tf) && tf.TryGetInt32(out var filter))
        {
            SetCombo(_texFilter, filter);
            SyncFilterStrengthRow();
        }
        if (state.TryGetProperty("textureFilterStrength", out var tfs) && tfs.TryGetSingle(out var strength) &&
            _filterStrength is { IsDisposed: false })
            _filterStrength.Value = Math.Clamp((int)Math.Round(strength * 100), 0, 100);
        SetCheck(_dedither, state, "dedither");
        if (_hiResDither is { IsDisposed: false } && state.TryGetProperty("scaledDither", out var sd))
            _hiResDither.Checked = sd.ValueKind == JsonValueKind.False;
        SetCheck(_dejitter, state, "dejitter");
        SetCheck(_crtFilter, state, "crtFilter");
        SetCheck(_crtCurvature, state, "crtCurvature");
        SetCheck(_autoTune, state, "autoTune");
        SetCheck(_saveLives, state, "saveLives");
        SetCheck(_analogMovement, state, "analogMovement");
        SetCheck(_boxCounter, state, "boxCounter");
        SetCheck(_classicBoxCounter, state, "classicBoxCounter");
        SetCheck(_classicBoxCounterOnBreak, state, "classicBoxCounterOnBreak");
        SetCheck(_gemHints, state, "gemHints");
        SetCheck(_gemSparkle, state, "gemSparkle");
        SetCheck(_singleBoxDrop, state, "singleBoxDrop");
        SetCheck(_newGemOnly, state, "newGemOnly");
        SetCheck(_pityMask, state, "pityMask");
        SetCheck(_introOnNewGame, state, "introOnNewGame");
        SetCheck(_doubleWumpaCrate, state, "doubleWumpaCrate");
        SetCheck(_mapWrapAround, state, "mapWrapAround");
        SetCheck(_cortexPowerFirst, state, "cortexPowerFirst");
        SetCheck(_fixOversights, state, "fixOriginalOversights");
        SetCheck(_startPauseMenu, state, "startPauseMenu");
        SetCheck(_cheatLives, state, "infiniteLives");
        SetCheck(_cheatLevel, state, "levelSelect");
        SetCheck(_cheatGod, state, "godMode");
        SetCheck(_cheatFly, state, "fly");
        SetCheck(_frameRateHotkeys, state, "frameRateHotkeys");
        SetCheck(_saveStates, state, "saveStates");
        SetCheck(_freeCamHotkey, state, "freeCamHotkey");

        if (state.TryGetProperty("discoveredMods", out var dm))
            _pendingDiscoveredMods = dm.Clone();
        ApplyModChecks(state);
        _modsStateChanged?.Invoke();

        LayoutHits();
        EnsureFocusValid();
        _stage.Invalidate();
    }

    void ApplyModChecks(JsonElement state)
    {
        if (_modChecks.Count == 0) return;
        if (!state.TryGetProperty("discoveredMods", out var mods) || mods.ValueKind != JsonValueKind.Array)
            return;
        foreach (var m in mods.EnumerateArray())
        {
            if (!m.TryGetProperty("id", out var idEl) || idEl.GetString() is not { Length: > 0 } id)
                continue;
            if (!_modChecks.TryGetValue(id, out var check) || check.IsDisposed) continue;
            var enabled = true;
            if (m.TryGetProperty("enabled", out var en))
                enabled = en.ValueKind == JsonValueKind.True;
            check.Checked = enabled;
        }
    }

    static void SetCheck(ThemeCheck? box, JsonElement state, string name)
    {
        if (box == null || box.IsDisposed || !state.TryGetProperty(name, out var el)) return;
        box.Checked = el.ValueKind == JsonValueKind.True;
    }

    static void SetFloat(ThemeSlider? bar, JsonElement state, string name, int min, int max, Func<float, int> map)
    {
        if (bar == null || bar.IsDisposed || !state.TryGetProperty(name, out var el) || !el.TryGetSingle(out var v)) return;
        bar.Value = Math.Clamp(map(v), min, max);
    }

    static void SetCombo(ComboBox? cb, int value)
    {
        if (cb == null || cb.IsDisposed || cb.DataSource == null) return;
        for (var i = 0; i < cb.Items.Count; i++)
        {
            if (cb.Items[i] is Kv kv && kv.Value == value)
            {
                cb.SelectedIndex = i;
                return;
            }
        }
    }

    void LayoutHits()
    {
        var w = _stage.ClientSize.Width;
        var h = _stage.ClientSize.Height;
        if (w < 10 || h < 10) return;

        const int footH = 78;
        var contentH = h - footH;

        // Brand top-left
        var brandX = 40;
        var brandY = Math.Max(36, contentH / 2 - 180);
        _brandCrashRect = new Rectangle(brandX, brandY, 420, 70);
        _brandRecompRect = new Rectangle(brandX, brandY + 66, 420, 36);

        // Crate under brand
        const int crate = 220;
        _crateRect = new Rectangle(brandX, brandY + 120, crate, crate);

        // Menu right — larger Bungee needs more width/row height
        _menuHits.Clear();
        var menuLabels = new[] { "START GAME", "CONTROLS", "SETTINGS", "MODS", "CHEAT", "EXIT" };
        var menuX = w - 340;
        var menuY = contentH / 2 - 190;
        const int menuRow = 62;
        for (var i = 0; i < menuLabels.Length; i++)
        {
            _menuHits.Add(new MenuHit(menuLabels[i], new Rectangle(menuX, menuY + i * menuRow, 300, 52), i));
        }

        // Footer
        var footY = h - footH + 16;
        _infoRect = new Rectangle(28, footY, 36, 36);
        _chipRect = new Rectangle(76, footY + 1, 168, 34);
    }

    void OnStageMouseMove(object? sender, MouseEventArgs e)
    {
        // While preparing the menu is locked (it used to sit under a dim overlay).
        if (_preparing)
        {
            _stage.Cursor = Cursors.WaitCursor;
            return;
        }
        var prevMenu = _hoverMenu;
        var prevInfo = _hoverInfo;
        var prevChip = _hoverChip;
        var prevFocus = _focusIndex;
        _hoverMenu = -1;
        for (var i = 0; i < _menuHits.Count; i++)
        {
            if (_menuHits[i].Bounds.Contains(e.Location))
            {
                if (i == 0 && !_canStart) break;
                _hoverMenu = i;
                _focusIndex = i;
                break;
            }
        }
        _hoverInfo = _infoRect.Contains(e.Location);
        _hoverChip = _chipRect.Contains(e.Location);
        if (_hoverInfo) _focusIndex = FocusInfo;
        else if (_hoverChip) _focusIndex = FocusChip;
        _stage.Cursor = (_hoverMenu >= 0 || _hoverInfo || _hoverChip) ? Cursors.Hand : Cursors.Default;
        if (prevFocus != _focusIndex) _startFocusPending = false;
        if (prevMenu != _hoverMenu || prevInfo != _hoverInfo || prevChip != _hoverChip || prevFocus != _focusIndex)
            _stage.Invalidate();
    }

    void OnStageMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_sheetHost is { Visible: true } || _preparing) return;

        if (_infoRect.Contains(e.Location))
        {
            ActivateFocus(FocusInfo);
            return;
        }
        if (_chipRect.Contains(e.Location))
        {
            ActivateFocus(FocusChip);
            return;
        }

        for (var i = 0; i < _menuHits.Count; i++)
        {
            if (!_menuHits[i].Bounds.Contains(e.Location)) continue;
            ActivateFocus(i);
            break;
        }
    }

    void PollController()
    {
        if (_disposed || !Visible || _preparing) return;
        if (!_pad.TryEnsureInit()) return;

        var action = _pad.Poll();
        if (action == LauncherPadAction.None) return;

        if (_sheetHost is { Visible: true })
        {
            if (KeyCaptureBox.AnyListening)
            {
                if (action.HasFlag(LauncherPadAction.Cancel))
                    KeyCaptureBox.CancelActive();
                return;
            }
            HandleSheetPad(action);
            return;
        }

        HandleMenuPad(action);
    }

    void HandleMenuPad(LauncherPadAction action)
    {
        if (action.HasFlag(LauncherPadAction.Up)) MoveFocus(-1);
        if (action.HasFlag(LauncherPadAction.Down)) MoveFocus(1);
        if (action.HasFlag(LauncherPadAction.Left)) MoveFocus(-1);
        if (action.HasFlag(LauncherPadAction.Right)) MoveFocus(1);
        if (action.HasFlag(LauncherPadAction.Confirm)) ActivateFocus(_focusIndex);
        // Cancel on main menu: no-op (nothing to close).
    }

    void HandleSheetPad(LauncherPadAction action)
    {
        if (action.HasFlag(LauncherPadAction.Cancel))
        {
            if (_sheetBack?.Invoke() == true) return;
            CloseSheet();
            _stage.Focus();
            return;
        }

        if (action.HasFlag(LauncherPadAction.PrevTab))
            StepSheetTab(-1);
        if (action.HasFlag(LauncherPadAction.NextTab))
            StepSheetTab(1);

        var onNudge = IsNudgeFocused();

        if (action.HasFlag(LauncherPadAction.Up))
            CycleSheetFocus(forward: false);
        if (action.HasFlag(LauncherPadAction.Down))
            CycleSheetFocus(forward: true);

        if (onNudge)
        {
            if (action.HasFlag(LauncherPadAction.Left))
                NudgeFocused(increase: false);
            if (action.HasFlag(LauncherPadAction.Right))
                NudgeFocused(increase: true);
        }
        else
        {
            if (action.HasFlag(LauncherPadAction.Left))
                CycleSheetFocus(forward: false);
            if (action.HasFlag(LauncherPadAction.Right))
                CycleSheetFocus(forward: true);
        }

        if (action.HasFlag(LauncherPadAction.Confirm))
            ActivateSheetFocused();
    }

    /// <summary>
    /// Innermost focused control. The host Form's ActiveControl is this UserControl itself
    /// (a nested ContainerControl), so sheet focus walks must start from our own ActiveControl.
    /// </summary>
    Control? FocusedLeaf
    {
        get
        {
            Control? c = ActiveControl;
            while (c is ContainerControl { ActiveControl: { } inner })
                c = inner;
            return c;
        }
    }

    /// <summary>Focused control uses Left/Right itself (slider value, tab strip).</summary>
    bool IsNudgeFocused()
    {
        var c = FocusedLeaf;
        while (c != null)
        {
            if (c is ThemeSlider or SheetTabStrip) return true;
            c = c.Parent;
        }
        return false;
    }

    /// <summary>Tab strip of the open sheet, if it has one (Settings).</summary>
    SheetTabStrip? ActiveTabs => _activeSheet?.Controls.OfType<SheetTabStrip>().FirstOrDefault();

    /// <summary>L1/R1 or Ctrl+Tab: previous/next tab. Focus goes to the strip so the hidden page drops it.</summary>
    bool StepSheetTab(int direction)
    {
        if (ActiveTabs is not { } tabs) return false;
        tabs.Focus();
        tabs.Step(direction);
        return true;
    }

    void CycleSheetFocus(bool forward)
    {
        if (_activeSheet == null) return;
        if (FocusedLeaf is ModTextView text && text.Step(forward)) return;   // long text: scroll it first
        var start = _activeSheet.ContainsFocus
            ? FocusedLeaf
            : null;
        // Prefer walking controls inside the sheet card.
        if (!_activeSheet.SelectNextControl(start, forward, tabStopOnly: true, nested: true, wrap: true))
            _activeSheet.SelectNextControl(null, forward, tabStopOnly: true, nested: true, wrap: true);
    }

    void NudgeFocused(bool increase)
    {
        var c = FocusedLeaf;
        while (c != null)
        {
            switch (c)
            {
                case ThemeSlider slider:
                    slider.Value += increase ? slider.Step : -slider.Step;
                    return;
                case SheetTabStrip tabs:
                    tabs.Step(increase ? 1 : -1);
                    return;
            }
            c = c.Parent;
        }
    }

    void ActivateSheetFocused()
    {
        var c = FocusedLeaf;
        while (c != null)
        {
            switch (c)
            {
                case KeyCaptureBox keyBox:
                    keyBox.BeginListen();
                    return;
                case ModTextView text:
                    text.OpenSelected();
                    return;
                case Button btn:
                    btn.PerformClick();
                    return;
                case ThemeCheck check:
                    check.Checked = !check.Checked;
                    return;
                case CheckSquare square:
                    square.Checked = !square.Checked;
                    return;
                case ComboBox combo:
                    combo.DroppedDown = !combo.DroppedDown;
                    return;
                case TextBox:
                    // Store search: Enter/Cross leaves the box for the list.
                    CycleSheetFocus(forward: true);
                    return;
                case SheetTabStrip:
                    // Confirm on the tabs enters the page.
                    CycleSheetFocus(forward: true);
                    return;
            }
            c = c.Parent;
        }
    }

    void MoveFocus(int delta)
    {
        if (delta == 0) return;
        var start = _focusIndex;
        var next = start;
        for (var step = 0; step < FocusCount + 1; step++)
        {
            next = (next + delta + FocusCount) % FocusCount;
            if (IsFocusSelectable(next))
            {
                _startFocusPending = false;
                if (next != _focusIndex)
                {
                    _focusIndex = next;
                    _hoverMenu = next < MenuCount ? next : -1;
                    _hoverInfo = next == FocusInfo;
                    _hoverChip = next == FocusChip;
                    _stage.Invalidate();
                }
                return;
            }
        }
    }

    bool IsFocusSelectable(int index) => index switch
    {
        0 => _canStart,
        >= 1 and < MenuCount => true,
        FocusInfo or FocusChip => true,
        _ => false,
    };

    void EnsureFocusValid()
    {
        if (_startFocusPending && _canStart)
        {
            _startFocusPending = false;
            _focusIndex = 0;
            return;
        }
        if (IsFocusSelectable(_focusIndex)) return;
        for (var i = 0; i < FocusCount; i++)
        {
            if (!IsFocusSelectable(i)) continue;
            _focusIndex = i;
            return;
        }
        _focusIndex = 1;
    }

    void ActivateFocus(int index)
    {
        switch (index)
        {
            case 0:
                if (_canStart) Emit(new { type = "start" });
                break;
            case 1:
                Emit(new { type = "getState" });
                ShowControls();
                break;
            case 2:
                Emit(new { type = "getState" });
                ShowSettings();
                break;
            case 3:
                Emit(new { type = "getState" });
                ShowMods();
                break;
            case 4:
                Emit(new { type = "getState" });
                ShowCheat();
                break;
            case 5:
                Emit(new { type = "exit" });
                break;
            case FocusInfo:
                ShowAbout();
                break;
            case FocusChip:
                Emit(new { type = "pickDisc" });
                break;
        }
    }

    bool IsMenuHot(int i) =>
        (_hoverMenu == i || _focusIndex == i) && !(i == 0 && !_canStart);

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_disposed || !Visible || _preparing)
            return base.ProcessCmdKey(ref msg, keyData);

        if (_sheetHost is { Visible: true } && KeyCaptureBox.Active is { } listening)
            return listening.HandleCmdKey(keyData);

        if (_sheetHost is { Visible: true })
        {
            // Store search box: caret keys and space type text, Enter/Down leaves the box.
            if (FocusedLeaf is TextBox && keyData is Keys.Left or Keys.Right or Keys.Space
                    or Keys.Home or Keys.End)
                return base.ProcessCmdKey(ref msg, keyData);
            switch (keyData)
            {
                case Keys.Escape:
                    if (_sheetBack?.Invoke() == true) return true;
                    CloseSheet();
                    _stage.Focus();
                    return true;
                case Keys.Up:
                    CycleSheetFocus(forward: false);
                    return true;
                case Keys.Down:
                    CycleSheetFocus(forward: true);
                    return true;
                case Keys.Control | Keys.Tab:
                case Keys.Control | Keys.Shift | Keys.Tab:
                    if (StepSheetTab(keyData.HasFlag(Keys.Shift) ? -1 : 1))
                        return true;
                    break;
                case Keys.Left when IsNudgeFocused():
                    NudgeFocused(increase: false);
                    return true;
                case Keys.Right when IsNudgeFocused():
                    NudgeFocused(increase: true);
                    return true;
                case Keys.Left:
                    CycleSheetFocus(forward: false);
                    return true;
                case Keys.Right:
                    CycleSheetFocus(forward: true);
                    return true;
                case Keys.Enter:
                case Keys.Space:
                    ActivateSheetFocused();
                    return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        switch (keyData)
        {
            case Keys.Up:
            case Keys.Left:
                MoveFocus(-1);
                return true;
            case Keys.Down:
            case Keys.Right:
                MoveFocus(1);
                return true;
            case Keys.Enter:
            case Keys.Space:
                ActivateFocus(_focusIndex);
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void OnStagePaint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var w = _stage.ClientSize.Width;
        var h = _stage.ClientSize.Height;
        var bounds = new Rectangle(0, 0, w, h);

        DrawBackground(g, bounds);
        DrawMap(g, bounds);
        DrawBrand(g);
        DrawCrate(g);
        DrawMenu(g);
        DrawFooter(g, bounds);
    }

    static void DrawBackground(Graphics g, Rectangle bounds)
    {
        using (var brush = new LinearGradientBrush(bounds, NativeTheme.JungleTop, NativeTheme.Night, 165f))
        {
            var blend = new ColorBlend
            {
                Colors = [NativeTheme.JungleTop, NativeTheme.Night, NativeTheme.JungleWarm],
                Positions = [0f, 0.45f, 1f],
            };
            brush.InterpolationColors = blend;
            g.FillRectangle(brush, bounds);
        }

        // Warm / green radial glows
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(-bounds.Width / 5, bounds.Height / 2, bounds.Width / 2, bounds.Height);
            using var pgb = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(55, 255, 138, 0),
                SurroundColors = [Color.FromArgb(0, 255, 138, 0)],
            };
            g.FillPath(pgb, path);
        }
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(bounds.Width * 2 / 3, -bounds.Height / 8, bounds.Width / 2, bounds.Height / 2);
            using var pgb = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(70, 40, 120, 70),
                SurroundColors = [Color.FromArgb(0, 40, 120, 70)],
            };
            g.FillPath(pgb, path);
        }

        // Diagonal scanlines
        var w = bounds.Width;
        var h = bounds.Height;
        using var pen = new Pen(Color.FromArgb(8, 255, 180, 40), 1f);
        for (var i = -h; i < w + h; i += 15)
            g.DrawLine(pen, i, 0, i + h, h);
    }

    void DrawMap(Graphics g, Rectangle bounds)
    {
        if (_map == null) return;
        var maxW = Math.Min((int)(bounds.Width * 0.58), 520);
        var maxH = (int)(bounds.Height * 0.70);
        var scale = Math.Min(maxW / (float)_map.Width, maxH / (float)_map.Height);
        var dw = (int)(_map.Width * scale);
        var dh = (int)(_map.Height * scale);
        var x = (bounds.Width - dw) / 2;
        var y = (int)(bounds.Height * 0.46f) - dh / 2 - 20;

        // Soft drop shadow
        var matrix = new ColorMatrix { Matrix33 = 0.35f };
        using var attrs = new ImageAttributes();
        attrs.SetColorMatrix(matrix);
        g.DrawImage(_map, new Rectangle(x + 6, y + 14, dw, dh), 0, 0, _map.Width, _map.Height, GraphicsUnit.Pixel, attrs);
        g.DrawImage(_map, new Rectangle(x, y, dw, dh));
    }

    void DrawBrand(Graphics g)
    {
        if (_fontCrash == null || _fontRecomp == null) return;
        DrawOutlinedText(g, "CRASH", _fontCrash, NativeTheme.Wumpa, Color.FromArgb(58, 21, 0),
            _brandCrashRect.Location, strokeWidth: 3f, shadow: true);
        DrawOutlinedText(g, "RECOMPILED", _fontRecomp, NativeTheme.Danger, Color.FromArgb(58, 0, 0),
            _brandRecompRect.Location, strokeWidth: 2f, shadow: true);
    }

    static void DrawOutlinedText(Graphics g, string text, Font font, Color fill, Color strokeColor,
        Point origin, float strokeWidth, bool shadow)
    {
        using var path = new GraphicsPath();
        path.AddString(text, font.FontFamily, (int)font.Style, font.Size, origin, StringFormat.GenericTypographic);
        if (shadow)
        {
            using var shadowPath = (GraphicsPath)path.Clone();
            var m = new Matrix();
            m.Translate(0, 6);
            shadowPath.Transform(m);
            using var sb = new SolidBrush(Color.FromArgb(120, 0, 0, 0));
            g.FillPath(sb, shadowPath);
            using var deep = new SolidBrush(Color.FromArgb(200, 90, 34, 0));
            var m2 = new Matrix();
            m2.Translate(0, 4);
            using var deepPath = (GraphicsPath)path.Clone();
            deepPath.Transform(m2);
            g.FillPath(deep, deepPath);
        }
        using (var pen = new Pen(strokeColor, strokeWidth) { LineJoin = LineJoin.Round })
            g.DrawPath(pen, path);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
    }

    void DrawCrate(Graphics g)
    {
        if (_fontMark == null) return;
        var bob = MathF.Sin(_cratePhase) * 8f;
        var rot = MathF.Sin(_cratePhase) * 2f;
        var cx = _crateRect.X + _crateRect.Width / 2f;
        var cy = _crateRect.Y + _crateRect.Height / 2f + bob;

        var state = g.Save();
        g.TranslateTransform(cx, cy);
        g.RotateTransform(rot);
        g.TranslateTransform(-_crateRect.Width / 2f, -_crateRect.Height / 2f);

        var r = new Rectangle(0, 0, _crateRect.Width, _crateRect.Height);
        using (var shadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
            g.FillRectangle(shadow, 8, 14, r.Width, r.Height);

        using (var core = new SolidBrush(NativeTheme.CrateCore))
            g.FillRectangle(core, r);

        // Planks
        var inset = Rectangle.Inflate(r, -20, -20);
        var plankH = inset.Height;
        var bands = new[]
        {
            (0.00f, 0.21f, Color.FromArgb(208, 137, 58)),
            (0.21f, 0.24f, Color.FromArgb(122, 64, 16)),
            (0.24f, 0.45f, Color.FromArgb(196, 122, 42)),
            (0.45f, 0.48f, Color.FromArgb(122, 64, 16)),
            (0.48f, 0.69f, Color.FromArgb(208, 142, 63)),
            (0.69f, 0.72f, Color.FromArgb(122, 64, 16)),
            (0.72f, 1.00f, Color.FromArgb(184, 111, 36)),
        };
        foreach (var (a, b, c) in bands)
        {
            var y0 = inset.Y + (int)(plankH * a);
            var y1 = inset.Y + (int)(plankH * b);
            using var br = new SolidBrush(c);
            g.FillRectangle(br, inset.X, y0, inset.Width, Math.Max(1, y1 - y0));
        }

        // X beams
        DrawBeam(g, r, 45f);
        DrawBeam(g, r, -45f);

        // Frame
        using (var frame = new Pen(NativeTheme.WoodFrame, 20))
            g.DrawRectangle(frame, Rectangle.Inflate(r, -10, -10));
        using (var inner = new Pen(NativeTheme.CrateCore, 2))
            g.DrawRectangle(inner, Rectangle.Inflate(r, -21, -21));

        // Bolts
        DrawBolt(g, 13, 13);
        DrawBolt(g, r.Width - 26, 13);
        DrawBolt(g, 13, r.Height - 26);
        DrawBolt(g, r.Width - 26, r.Height - 26);

        // ?
        using var markPath = new GraphicsPath();
        var markOrigin = new Point(r.Width / 2 - 36, r.Height / 2 - 62);
        markPath.AddString("?", _fontMark.FontFamily, (int)_fontMark.Style, _fontMark.Size,
            markOrigin, StringFormat.GenericTypographic);
        using (var stroke = new Pen(NativeTheme.MarkRed, 8f) { LineJoin = LineJoin.Round })
            g.DrawPath(stroke, markPath);
        using (var fill = new SolidBrush(NativeTheme.MarkYellow))
            g.FillPath(fill, markPath);

        g.Restore(state);
    }

    static void DrawBeam(Graphics g, Rectangle crate, float angle)
    {
        var state = g.Save();
        g.TranslateTransform(crate.Width / 2f, crate.Height / 2f);
        g.RotateTransform(angle);
        var beam = new Rectangle(-13, -crate.Height / 2 - 10, 26, crate.Height + 20);
        using var br = new LinearGradientBrush(beam,
            Color.FromArgb(138, 74, 18), Color.FromArgb(224, 160, 80), 0f);
        g.FillRectangle(br, beam);
        using var edge = new Pen(Color.FromArgb(90, 30, 12, 0), 2);
        g.DrawRectangle(edge, beam);
        g.Restore(state);
    }

    static void DrawBolt(Graphics g, int x, int y)
    {
        var r = new Rectangle(x, y, 13, 13);
        using var br = new LinearGradientBrush(r, Color.FromArgb(232, 234, 236), Color.FromArgb(58, 62, 68), 45f);
        g.FillEllipse(br, r);
        using var pen = new Pen(Color.FromArgb(90, 0, 0, 0));
        g.DrawEllipse(pen, r);
    }

    /// <summary>Eases the hot row's icon in and out; repaints the menu column while it moves.</summary>
    void AnimateMenu(float dt)
    {
        var busy = false;
        for (var i = 0; i < MenuCount; i++)
        {
            var hot = IsMenuHot(i) && !(i == 0 && !_canStart);
            var before = _menuT[i];
            MenuIcons.Step(ref _menuT[i], ref _menuPhase[i], hot, dt);
            busy |= _menuT[i] > 0f || before > 0f;
        }
        if (!busy || _menuHits.Count == 0) return;
        var area = _menuHits[0].Bounds;
        foreach (var hit in _menuHits) area = Rectangle.Union(area, hit.Bounds);
        area.Inflate(8, 8);
        area.Width += MenuIconSlide;
        _stage.Invalidate(area);
    }

    float StartRevealDuration =>
        _menuHits.Count == 0 ? 0f
            : RevealLetterTime + Math.Max(0, _menuHits[0].Label.Length - 1) * RevealStagger;

    void AnimateStartReveal(float dt)
    {
        if (_startRevealTime < 0f || _menuHits.Count == 0) return;
        _startRevealTime += dt;
        if (_startRevealTime >= StartRevealDuration || !_canStart) _startRevealTime = -1f;
        var area = _menuHits[0].Bounds;
        area.Inflate(24, 24);                    // room for the letters' overshoot
        area.Width += MenuIconSlide;
        _stage.Invalidate(area);
    }

    /// <summary>
    /// Draws the Start label letter by letter: each glyph drops in from a
    /// little above and pops past full size before settling (ease-out-back).
    /// Glyph i = the points the prefix [0..i] adds over the prefix [0..i-1].
    /// </summary>
    void DrawRevealLabel(Graphics g, GraphicsPath full, string label, Point origin, Color color, float slideX)
    {
        if (_fontMenu == null) return;
        var pts = full.PathPoints;
        var types = full.PathTypes;
        var start = 0;
        for (var i = 0; i < label.Length; i++)
        {
            int end;
            if (i == label.Length - 1)
            {
                end = pts.Length;
            }
            else
            {
                using var prefix = new GraphicsPath();
                prefix.AddString(label[..(i + 1)], _fontMenu.FontFamily, (int)_fontMenu.Style, _fontMenu.Size,
                    origin, StringFormat.GenericTypographic);
                end = Math.Min(prefix.PointCount, pts.Length);
            }
            if (end <= start) continue;             // space: no outline points

            var local = Math.Clamp((_startRevealTime - i * RevealStagger) / RevealLetterTime, 0f, 1f);
            var segPts = pts[start..end];
            var segTypes = types[start..end];
            start = end;
            if (local <= 0f) continue;

            // ease-out-back: 0 → ~1.1 → 1
            const float back = 1.9f;
            var u = local - 1f;
            var scale = 1f + (back + 1f) * u * u * u + back * u * u;
            var drop = (1f - local) * (1f - local) * -14f;
            var alpha = (int)(255 * Math.Min(1f, local * 2.2f));

            using var letter = new GraphicsPath(segPts, segTypes);
            var b = letter.GetBounds();
            using (var m = new Matrix())
            {
                m.Translate(slideX + b.X + b.Width / 2f, b.Y + b.Height / 2f + drop);
                m.Scale(Math.Max(0.01f, scale), Math.Max(0.01f, scale));
                m.Translate(-(b.X + b.Width / 2f), -(b.Y + b.Height / 2f));
                letter.Transform(m);
            }
            using (var shadow = new SolidBrush(Color.FromArgb(alpha * 180 / 255, 0, 0, 0)))
            using (var sp = (GraphicsPath)letter.Clone())
            using (var sm = new Matrix())
            {
                sm.Translate(0, 2);
                sp.Transform(sm);
                g.FillPath(shadow, sp);
            }
            using var brush = new SolidBrush(Color.FromArgb(alpha, color));
            g.FillPath(brush, letter);
        }
    }

    /// <summary>How far the hot label slides right to make room for its icon.</summary>
    const int MenuIconSlide = 46;

    static void PaintIcon(Graphics g, List<MenuIcons.Shape> shapes)
    {
        foreach (var s in shapes)
        {
            var col = Color.FromArgb(s.Color.A, s.Color.R, s.Color.G, s.Color.B);
            switch (s.Type)
            {
                case MenuIcons.ShapeType.Poly:
                {
                    using var br = new SolidBrush(col);
                    g.FillPolygon(br, s.Points.Select(p => new PointF(p.X, p.Y)).ToArray());
                    break;
                }
                case MenuIcons.ShapeType.Line:
                {
                    using var pen = new Pen(col, s.Width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawLine(pen, s.Points[0].X, s.Points[0].Y, s.Points[1].X, s.Points[1].Y);
                    break;
                }
                case MenuIcons.ShapeType.Circle:
                {
                    using var br = new SolidBrush(col);
                    var c = s.Points[0];
                    g.FillEllipse(br, c.X - s.Radius, c.Y - s.Radius, s.Radius * 2, s.Radius * 2);
                    break;
                }
                case MenuIcons.ShapeType.Ring:
                {
                    using var pen = new Pen(col, s.Width);
                    var c = s.Points[0];
                    g.DrawEllipse(pen, c.X - s.Radius, c.Y - s.Radius, s.Radius * 2, s.Radius * 2);
                    break;
                }
            }
        }
    }

    void DrawMenu(Graphics g)
    {
        if (_fontMenu == null) return;
        for (var i = 0; i < _menuHits.Count; i++)
        {
            var hit = _menuHits[i];
            var disabled = i == 0 && !_canStart;
            var hot = IsMenuHot(i) && !disabled;
            Color color;
            if (disabled) color = Color.FromArgb(128, 122, 117, 104);
            else if (hot && i == MenuCount - 1) color = NativeTheme.Danger;
            else if (i == 0) color = hot ? NativeTheme.WumpaHot : NativeTheme.Wumpa;
            else if (hot) color = NativeTheme.WumpaHot;
            else color = NativeTheme.Sand;

            float t = disabled ? 0f : _menuT[i];
            using var path = new GraphicsPath();
            path.AddString(hit.Label, _fontMenu.FontFamily, (int)_fontMenu.Style, _fontMenu.Size,
                hit.Bounds.Location, StringFormat.GenericTypographic);
            var textBox = path.GetBounds();
            if (i == 0 && !disabled && _startRevealTime >= 0f)
            {
                if (t > 0f)
                {
                    var revealIcon = MenuIcons.Build(MenuIcons.MainMenu[i],
                        new System.Numerics.Vector2(hit.Bounds.X + 18, textBox.Y + textBox.Height / 2f), 16f, t, _menuPhase[i]);
                    PaintIcon(g, revealIcon);
                }
                DrawRevealLabel(g, path, hit.Label, hit.Bounds.Location, color, MenuIconSlide * t);
                continue;
            }
            if (t > 0f)
            {
                using var slide = new Matrix();
                slide.Translate(MenuIconSlide * t, 0);
                path.Transform(slide);
                var icon = MenuIcons.Build(MenuIcons.MainMenu[i],
                    new System.Numerics.Vector2(hit.Bounds.X + 18, textBox.Y + textBox.Height / 2f), 16f, t, _menuPhase[i]);
                PaintIcon(g, icon);
            }
            using (var shadow = new SolidBrush(Color.FromArgb(180, 0, 0, 0)))
            {
                using var sp = (GraphicsPath)path.Clone();
                var m = new Matrix();
                m.Translate(0, 2);
                sp.Transform(m);
                g.FillPath(shadow, sp);
            }
            using var brush = new SolidBrush(color);
            g.FillPath(brush, path);
        }
    }

    void DrawFooter(Graphics g, Rectangle bounds)
    {
        if (_fontChip == null || _fontFooter == null || _fontVer == null || _fontInfo == null) return;

        var footTop = bounds.Height - 78;
        using (var br = new LinearGradientBrush(
                   new Rectangle(0, footTop, bounds.Width, 78),
                   Color.FromArgb(0, 0, 0, 0),
                   Color.FromArgb(90, 0, 0, 0),
                   90f))
            g.FillRectangle(br, 0, footTop, bounds.Width, 78);
        using (var pen = new Pen(Color.FromArgb(30, 255, 200, 120)))
            g.DrawLine(pen, 0, footTop, bounds.Width, footTop);

        // Info button — center glyph via path bounds (Bungee metrics are off with TextRenderer)
        var infoHot = _hoverInfo || _focusIndex == FocusInfo;
        var infoBack = infoHot
            ? Color.FromArgb(90, 255, 138, 0)
            : Color.FromArgb(45, 255, 138, 0);
        using (var br = new SolidBrush(infoBack))
            g.FillEllipse(br, _infoRect);
        using (var pen = new Pen(Color.FromArgb(140, 255, 180, 60), 2f))
            g.DrawEllipse(pen, _infoRect);
        using (var infoPath = new GraphicsPath())
        {
            infoPath.AddString("i", _fontInfo.FontFamily, (int)_fontInfo.Style, _fontInfo.Size,
                Point.Empty, StringFormat.GenericTypographic);
            var gb = infoPath.GetBounds();
            var dx = _infoRect.X + _infoRect.Width / 2f - (gb.X + gb.Width / 2f);
            var dy = _infoRect.Y + _infoRect.Height / 2f - (gb.Y + gb.Height / 2f);
            using var mx = new Matrix();
            mx.Translate(dx, dy);
            infoPath.Transform(mx);
            using var fill = new SolidBrush(NativeTheme.WumpaHot);
            g.FillPath(fill, infoPath);
        }

        if (_preparing) DrawPrepBar(g, bounds);
        else DrawDiscRow(g, bounds, footTop);

        TextRenderer.DrawText(g, _version, _fontVer,
            new Rectangle(bounds.Width - 110, bounds.Height - 44, 96, 32),
            Color.FromArgb(115, NativeTheme.Sand),
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    /// <summary>Select disc chip, status line and disc path.</summary>
    void DrawDiscRow(Graphics g, Rectangle bounds, int footTop)
    {
        if (_fontChip == null || _fontFooter == null) return;
        // Chip
        var chipHot = _hoverChip || _focusIndex == FocusChip;
        var chipFill = chipHot
            ? Color.FromArgb(70, 255, 138, 0)
            : Color.FromArgb(30, 255, 138, 0);
        var chipLine = Color.FromArgb(90, 255, 180, 60);
        var chipText = NativeTheme.Sand;

        // No playable disc yet: soft green breathing (0 → 1 → 0 every
        // ChipPulsePeriod s) so the first-time user sees where to click.
        if (ChipNeedsAttention)
        {
            var pulse = 0.5f - 0.5f * MathF.Cos(_chipPulseTime / ChipPulsePeriod * MathF.PI * 2f);
            var green = NativeTheme.Ok;
            chipFill = LerpColor(chipFill, Color.FromArgb(chipHot ? 90 : 55, green), pulse);
            chipLine = LerpColor(chipLine, Color.FromArgb(210, green), pulse);
            chipText = LerpColor(chipText, Color.FromArgb(205, 255, 215), pulse * 0.7f);
            if (pulse > 0.02f)
            {
                var glowRect = _chipRect.InflateCopy(2 + (int)(3 * pulse), 2 + (int)(3 * pulse));
                using var glowPath = RoundRect(glowRect, glowRect.Height / 2);
                using var glowPen = new Pen(Color.FromArgb((int)(70 * pulse), green), 2f);
                g.DrawPath(glowPen, glowPath);
            }
        }

        using (var path = RoundRect(_chipRect, 17))
        using (var br = new SolidBrush(chipFill))
        using (var pen = new Pen(chipLine))
        {
            g.FillPath(br, path);
            g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, "Select disc", _fontChip, _chipRect, chipText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // Status + path
        var textX = _chipRect.Right + 14;
        var textW = bounds.Width - textX - 100;
        if (!string.IsNullOrEmpty(_status))
        {
            var sc = _statusKind == "error" ? Color.FromArgb(255, 143, 143)
                : _statusKind == "ok" ? NativeTheme.Ok
                : Color.FromArgb(200, NativeTheme.Sand);
            TextRenderer.DrawText(g, _status, _fontFooter,
                new Rectangle(textX, footTop + 6, textW, 22), sc,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        var pathText = string.IsNullOrEmpty(_discPath) ? "(none)" : _discPath;
        TextRenderer.DrawText(g, pathText, _fontFooter,
            new Rectangle(textX, _chipRect.Y + 5, textW, 24),
            Color.FromArgb(160, NativeTheme.Sand),
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    /// <summary>
    /// Prepare progress in the footer, where Select disc + path normally sit:
    /// detail text and percent on top, rounded wumpa bar below.
    /// </summary>
    void DrawPrepBar(Graphics g, Rectangle bounds)
    {
        if (_fontFooter == null) return;
        var x = _chipRect.X;
        var right = bounds.Width - 130;          // keep clear of the version label
        var w = Math.Max(60, right - x);
        var textTop = _chipRect.Y - 4;
        var barTop = _chipRect.Y + 22;
        const int barH = 10;

        var pct = $"{(int)MathF.Round(_prepFraction * 100f)}%";
        TextRenderer.DrawText(g, pct, _fontFooter,
            new Rectangle(right - 70, textTop, 70, 22), NativeTheme.WumpaHot,
            TextFormatFlags.Right | TextFormatFlags.NoPadding);
        var detail = string.IsNullOrEmpty(_prepDetail) ? "Preparing game…" : "Preparing game · " + _prepDetail;
        TextRenderer.DrawText(g, detail, _fontFooter,
            new Rectangle(x, textTop, w - 80, 22), Color.FromArgb(210, NativeTheme.Sand),
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        var track = new Rectangle(x, barTop, w, barH);
        using (var path = RoundRect(track, barH / 2))
        using (var br = new SolidBrush(Color.FromArgb(28, 255, 255, 255)))
        using (var pen = new Pen(Color.FromArgb(70, 255, 180, 60)))
        {
            g.FillPath(br, path);
            g.DrawPath(pen, path);
        }
        var fillW = (int)(Math.Clamp(_prepFraction, 0f, 1f) * w);
        if (fillW >= barH)
        {
            var fill = new Rectangle(x, barTop, fillW, barH);
            using var path = RoundRect(fill, barH / 2);
            using var br = new LinearGradientBrush(fill, NativeTheme.WumpaHot, NativeTheme.Wumpa, 90f);
            g.FillPath(br, path);
        }
    }

    static Color LerpColor(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
            (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ── Overlays / sheets ──────────────────────────────────────────────

    void BuildOverlays()
    {
        _sheetHost = MakeDimHost();
        Controls.Add(_sheetHost);
        _sheetHost.BringToFront();
    }

    Panel MakeDimHost()
    {
        var p = new Panel
        {
            Dock = DockStyle.Fill,
            Visible = false,
            BackColor = Color.FromArgb(200, 4, 10, 12),
        };
        return p;
    }

    Panel MakeCard(int width, int height)
    {
        // ~15% larger than the old HTML sheet footprint
        width = (int)(width * 1.15f);
        height = (int)(height * 1.15f);
        var card = new DoubleBufferedPanel
        {
            Size = new Size(width, height),
            BackColor = NativeTheme.CardBottom,
        };
        card.Paint += (_, e) =>
        {
            var g = e.Graphics;
            using var br = new LinearGradientBrush(card.ClientRectangle, NativeTheme.CardTop, NativeTheme.CardBottom, 160f);
            g.FillRectangle(br, card.ClientRectangle);
            using var pen = new Pen(Color.FromArgb(90, 255, 160, 40), 1.5f);
            g.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };
        return card;
    }

    Label MakeTitle(string text, Point? loc = null) => new()
    {
        Text = text,
        Font = NativeTheme.MakeBungee(31),
        ForeColor = NativeTheme.Wumpa,
        Location = loc ?? new Point(36, 28),
        AutoSize = true,
        BackColor = Color.Transparent,
    };

    Button MakePrimaryBtn(string text) => ThemedButton(text, primary: true);
    Button MakeGhostBtn(string text) => ThemedButton(text, primary: false);

    Button ThemedButton(string text, bool primary)
    {
        var btn = new Button
        {
            Text = text,
            Font = NativeTheme.MakeNunito(17, extraBold: true),
            FlatStyle = FlatStyle.Flat,
            Size = new Size(160, 42),
            Cursor = Cursors.Hand,
            ForeColor = primary ? Color.FromArgb(42, 18, 0) : NativeTheme.Sand,
            BackColor = primary ? NativeTheme.Wumpa : Color.FromArgb(28, 18, 12),
            UseVisualStyleBackColor = false,
        };
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.BorderColor = primary
            ? Color.FromArgb(220, 255, 180, 60)
            : Color.FromArgb(140, 255, 200, 120);
        if (primary)
        {
            btn.FlatAppearance.MouseOverBackColor = NativeTheme.WumpaHot;
            btn.FlatAppearance.MouseDownBackColor = Color.FromArgb(230, 120, 0);
        }
        else
        {
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(48, 32, 20);
            btn.FlatAppearance.MouseDownBackColor = Color.FromArgb(60, 40, 24);
        }
        return btn;
    }

    ThemeCheck MakeCheck(string text) => new(text)
    {
        Font = NativeTheme.MakeNunito(17),
    };

    static void CenterChild(Control host, Control child)
    {
        child.Location = new Point(
            Math.Max(8, (host.ClientSize.Width - child.Width) / 2),
            Math.Max(8, (host.ClientSize.Height - child.Height) / 2));
    }

    void ShowPrep(bool show)
    {
        if (_preparing == show) return;
        _preparing = show;
        if (show)
        {
            _prepFraction = 0f;
            _prepDetail = "";
            _hoverChip = false;
            _hoverMenu = -1;
            _hoverInfo = false;
            _stage.Cursor = Cursors.WaitCursor;
            _stage.Invalidate();
        }
        else
        {
            _stage.Cursor = Cursors.Default;
        }
        InvalidateFooter();
    }

    void SetPrepProgress(float fraction, string? detail)
    {
        _prepFraction = Math.Clamp(fraction, 0f, 1f);
        if (detail != null) _prepDetail = detail;
        InvalidateFooter();
    }

    void InvalidateFooter()
    {
        var size = _stage.ClientSize;
        _stage.Invalidate(new Rectangle(0, size.Height - 80, size.Width, 80));
    }

    void CloseSheet()
    {
        KeyCaptureBox.CancelActive();
        _sheetBack = null;
        _modsStateChanged = null;
        if (_sheetHost == null) return;
        _sheetHost.Controls.Clear();
        _sheetHost.Visible = false;
        _activeSheet = null;
        _sheetFill = false;
        if (Visible) _stage.Focus();
    }

    void OpenSheet(Panel card)
    {
        if (_sheetHost == null) return;
        _sheetFill = false;
        _sheetHost.Controls.Clear();
        _sheetHost.Controls.Add(card);
        CenterChild(_sheetHost, card);
        _sheetHost.Resize -= SheetResize;
        _sheetHost.Resize += SheetResize;
        _activeSheet = card;
        _sheetHost.Visible = true;
        _sheetHost.BringToFront();
        BeginInvoke(() =>
        {
            if (_activeSheet == null) return;
            if (!_activeSheet.SelectNextControl(null, forward: true, tabStopOnly: true, nested: true, wrap: true))
                _activeSheet.Focus();
        });
    }

    /// <summary>Open a sheet that fills the launcher window (small margin).</summary>
    void OpenSheetFill(Panel card)
    {
        if (_sheetHost == null) return;
        _sheetFill = true;
        _sheetHost.Controls.Clear();
        _sheetHost.Controls.Add(card);
        FitSheetFill(card);
        _sheetHost.Resize -= SheetResize;
        _sheetHost.Resize += SheetResize;
        _activeSheet = card;
        _sheetHost.Visible = true;
        _sheetHost.BringToFront();
        BeginInvoke(() =>
        {
            if (_activeSheet == null) return;
            if (!_activeSheet.SelectNextControl(null, forward: true, tabStopOnly: true, nested: true, wrap: true))
                _activeSheet.Focus();
        });
    }

    void FitSheetFill(Panel card)
    {
        if (_sheetHost == null) return;
        const int m = 10;
        card.Location = new Point(m, m);
        card.Size = new Size(
            Math.Max(480, _sheetHost.ClientSize.Width - m * 2),
            Math.Max(360, _sheetHost.ClientSize.Height - m * 2));
    }

    void SheetResize(object? sender, EventArgs e)
    {
        if (_sheetHost == null || _activeSheet == null) return;
        if (_sheetFill) FitSheetFill(_activeSheet);
        else CenterChild(_sheetHost, _activeSheet);
    }

    void ShowAbout()
    {
        var card = MakeCard(520, 360);
        card.Controls.Add(MakeTitle("About"));
        card.Controls.Add(BodyLabel(
            "Unofficial fan project — not affiliated with Sony, Activision, or Naughty Dog.\n\n" +
            "Unofficial tools for a disc you own. First prepare writes a game folder next to the exe — later Starts reuse that.\n\n" +
            "Prepared files never replace your dump: you still need a valid NTSC-U .chd or .cue + .bin (SCUS-94900) every time you play.",
            new Point(36, 110), 520, 170));
        var back = MakeGhostBtn("Back");
        back.Location = new Point(36, 295);
        back.Click += (_, _) => CloseSheet();
        card.Controls.Add(back);
        OpenSheet(card);
    }

    void ShowControls()
    {
        var card = MakeCard(560, 520);
        card.Controls.Add(MakeTitle("Controls", new Point(36, 12)));
        card.Controls.Add(BodyLabel(
            "Click a binding, then press a key or a mouse button over it. Backspace, Shift, and Enter work. Escape cancels.",
            new Point(36, 88), 520, 40));

        _keyBoxes.Clear();
        var y = 136;
        foreach (var (label, id) in KeyFields)
        {
            card.Controls.Add(new Label
            {
                Text = label,
                ForeColor = NativeTheme.Sand,
                Font = NativeTheme.MakeNunito(17),
                Location = new Point(36, y + 4),
                Size = new Size(160, 28),
                BackColor = Color.Transparent,
            });
            var box = new KeyCaptureBox
            {
                Location = new Point(210, y),
                Size = new Size(340, 30),
                Font = NativeTheme.MakeNunito(16),
                AllowMouse = id != "cheatMenu",
            };
            _keyBoxes[id] = box;
            card.Controls.Add(box);
            y += 38;
        }

        y += 8;
        _frameRateHotkeys = MakeCheck("FPS mode keys 1–5");
        _frameRateHotkeys.Location = new Point(36, y);
        _frameRateHotkeys.Checked = true;
        card.Controls.Add(_frameRateHotkeys);
        _saveStates = MakeCheck("Quick save F5–F8");
        _saveStates.Location = new Point(300, y);
        _saveStates.Checked = true;
        card.Controls.Add(_saveStates);
        y += 32;
        _freeCamHotkey = MakeCheck("Free camera F4");
        _freeCamHotkey.Location = new Point(36, y);
        _freeCamHotkey.Checked = true;
        card.Controls.Add(_freeCamHotkey);
        y += 32;
        card.Controls.Add(BodyLabel(
            "1 original, 2 60, 3 120, 4 240, 5 uncapped. F5 save state, F8 load, F6/F7 slot. Uncheck to free those keys.",
            new Point(36, y), 500, 44));
        y += 48;

        var save = MakePrimaryBtn("Save");
        save.Location = new Point(36, y + 10);
        save.Click += (_, _) =>
        {
            var keys = new Dictionary<string, string>();
            foreach (var (_, id) in KeyFields)
                keys[id] = _keyBoxes.TryGetValue(id, out var b) ? b.BoundKey : "";
            Emit(new
            {
                type = "saveControls",
                keys,
                frameRateHotkeys = _frameRateHotkeys?.Checked ?? true,
                saveStates = _saveStates?.Checked ?? true,
                freeCamHotkey = _freeCamHotkey?.Checked ?? true,
            });
            CloseSheet();
        };
        var back = MakeGhostBtn("Back");
        back.Location = new Point(210, y + 10);
        back.Click += (_, _) => CloseSheet();
        // Fills the boxes only: Save keeps it. A second click goes back to the default keys.
        var preset = MakeGhostBtn("WASD + mouse");
        preset.Location = new Point(384, y + 10);
        preset.Click += (_, _) =>
        {
            KeyCaptureBox.CancelActive();
            bool wasd = KeyPresets.Matches(id => _keyBoxes[id].BoundKey);
            foreach (var (id, key) in KeyPresets.Fields(wasd ? new RecompOne.Runtime.Config.KeyBindings() : RecompOne.Runtime.Config.KeyBindings.WasdMouse()))
                _keyBoxes[id].BoundKey = key;
            preset.Text = wasd ? "WASD + mouse" : "Default keys";
        };
        card.Controls.Add(save);
        card.Controls.Add(back);
        card.Controls.Add(preset);
        card.Height = y + 70;
        OpenSheet(card);
        Emit(new { type = "getState" });
        preset.Text = KeyPresets.Matches(id => _keyBoxes[id].BoundKey) ? "Default keys" : "WASD + mouse";
    }

    void ShowSettings()
    {
        var card = MakeCard(560, 560);
        card.AutoScroll = false;

        var title = MakeTitle("Settings");
        card.Controls.Add(title);

        // One scrollable page per tab. Save writes every page, not only the visible one.
        var tabs = new SheetTabStrip(SettingsTabNames);
        card.Controls.Add(tabs);
        // Title behind the tabs in z-order (tab order is unchanged).
        title.SendToBack();
        var pages = new DoubleBufferedPanel[SettingsTabNames.Length];
        for (var i = 0; i < pages.Length; i++)
        {
            pages[i] = new DoubleBufferedPanel
            {
                AutoScroll = true,
                BackColor = Color.Transparent,
            };
            pages[i].HorizontalScroll.Maximum = 0;
            card.Controls.Add(pages[i]);
        }

        var page = pages[0];
        var y = 12;
        const int labelW = 200;
        const int controlX = 214;
        const int checkGap = 58;
        const int rowGap = 62;
        const int hintGap = 66;

        void BeginPage(int index)
        {
            page = pages[index];
            y = 12;
        }

        void AddLabel(string t)
        {
            page.Controls.Add(new Label
            {
                Text = t,
                ForeColor = NativeTheme.Sand,
                Font = NativeTheme.MakeNunito(17),
                Location = new Point(12, y + 2),
                Size = new Size(labelW, 28),
                BackColor = Color.Transparent,
            });
        }

        void AddHint(string t)
        {
            const int hintW = 520;
            const int hintMinH = 44;
            var hint = new Label
            {
                Text = t,
                ForeColor = Color.FromArgb(160, NativeTheme.Sand),
                Font = NativeTheme.MakeNunito(14),
                Location = new Point(12, y),
                BackColor = Color.Transparent,
            };
            // #201: long hints wrap to 3-4 lines; a fixed 2-line box clipped them.
            var h = Math.Max(hintMinH, hint.GetPreferredSize(new Size(hintW, 0)).Height);
            hint.Size = new Size(hintW, h);
            page.Controls.Add(hint);
            y += h + (hintGap - hintMinH);
        }

        // ── Display ──
        BeginPage(0);
        _fullscreen = MakeCheck("Fullscreen");
        _fullscreen.Location = new Point(12, y);
        page.Controls.Add(_fullscreen);
        y += checkGap;

        _widescreen = MakeCheck("Native widescreen (16:9)");
        _widescreen.Location = new Point(12, y);
        page.Controls.Add(_widescreen);
        y += 52;
        AddHint("Native 16:9 gameplay with a wider view. Crates and other objects stay visible in the extra view. Menus, map, and cutscenes stay 4:3.");

        AddLabel("Frame rate");
        _frameRate = MakeCombo(new Point(controlX, y), [
            (0, "Original (30 FPS)"), (60, "60 FPS"), (120, "120 FPS"), (240, "240 FPS"), (-1, "Uncapped"),
            (25, "25 FPS (PAL speed)"),
        ]);
        page.Controls.Add(_frameRate);
        y += rowGap;
        AddHint("Gameplay, bonus, level end and map; title and menus stay 30. 60–240: same speed as 30, unique frames. PAL speed: 25 FPS, 17% slower, like a PAL TV. Keys 1–5 switch modes.");

        _interpolatedFps = MakeCheck("Exact 30 FPS logic, interpolated picture");
        _interpolatedFps.Location = new Point(12, y);
        page.Controls.Add(_interpolatedFps);
        y += 52;
        AddHint("With 60–240 FPS: the game logic runs at 30 like the original (tested identical to the PS1), only the picture is interpolated. About 33 ms more input lag.");

        AddLabel("Internal resolution");
        _internalRes = MakeCombo(new Point(controlX, y), [
            (1, "Native (1x)"), (2, "2x"), (4, "4x"), (8, "8x (4K)"),
        ]);
        page.Controls.Add(_internalRes);
        y += rowGap;
        AddHint("Applies on next game start. Use 8x on 4K monitors.");

        // ── Graphics ──
        BeginPage(1);
        AddLabel("Texture filter");
        _texFilter = MakeCombo(new Point(controlX, y), [
            (0, "Off"), (1, "Bilinear"), (2, "Sharp bilinear"), (3, "Soft smooth"),
        ]);
        _texFilter.SelectedIndexChanged += (_, _) => SyncFilterStrengthRow();
        page.Controls.Add(_texFilter);
        y += rowGap;

        _filterStrengthLabel = new Label
        {
            Text = "Filter strength",
            ForeColor = NativeTheme.Sand,
            Font = NativeTheme.MakeNunito(17),
            Location = new Point(12, y + 2),
            Size = new Size(labelW, 28),
            BackColor = Color.Transparent,
        };
        page.Controls.Add(_filterStrengthLabel);
        _filterStrength = new ThemeSlider
        {
            Minimum = 0,
            Maximum = 100,
            Step = 5,
            Value = 50,
            Location = new Point(controlX, y + 2),
            Size = new Size(340, 28),
        };
        page.Controls.Add(_filterStrength);
        y += rowGap;

        _dedither = MakeCheck("Dedither");
        _dedither.Location = new Point(12, y);
        page.Controls.Add(_dedither);
        _dejitter = MakeCheck("Dejitter");
        _dejitter.Location = new Point(controlX, y);
        page.Controls.Add(_dejitter);
        y += 52;
        AddHint("Texture filters auto-off on menus & cutscenes. Dedither and dejitter apply everywhere.");

        _hiResDither = MakeCheck("High-res dither");
        _hiResDither.Location = new Point(12, y);
        page.Controls.Add(_hiResDither);
        y += 52;
        AddHint("Finer dither dots above 1x internal resolution. Off: dots keep the PS1 pixel size, like the original. No effect with Dedither.");

        _crtFilter = MakeCheck("CRT filter (MattiasCRT)");
        _crtFilter.Location = new Point(12, y);
        page.Controls.Add(_crtFilter);
        y += 52;
        AddHint("Curved CRT TV look by Mattias Gustavsson: scanlines, glow, and a shadow mask.");

        _crtCurvature = MakeCheck("CRT screen curvature");
        _crtCurvature.Location = new Point(12, y);
        page.Controls.Add(_crtCurvature);
        y += 52;
        AddHint("Off: the CRT filter draws a flat picture, same scanlines and glow.");

        _autoTune = MakeCheck("Automatic graphics setup");
        _autoTune.Location = new Point(12, y);
        page.Controls.Add(_autoTune);
        y += 52;
        AddHint("Measures the first minutes of play and picks widescreen, frame rate and resolution for this PC. Turns itself off when you change one of those.");

        AddLabel("Renderer");
        _renderer = MakeCombo(new Point(controlX, y), [
            (0, "Auto (recommended)"), (3, "Vulkan"), (4, "OpenGL"), (1, "OpenGL 3.3"), (2, "OpenGL ES 3"),
        ]);
        page.Controls.Add(_renderer);
        y += rowGap;
        AddHint("Auto: Vulkan, or OpenGL 4.3 / 3.3 / ES 3 when the graphics driver cannot run it. Pick OpenGL if Vulkan misbehaves on your PC. Applies on next game start.");

        // ── Audio ──
        BeginPage(2);
        AddLabel("Master volume");
        _vol = new ThemeSlider
        {
            Minimum = 0,
            Maximum = 100,
            Step = 5,
            Value = 100,
            Location = new Point(controlX, y + 2),
            Size = new Size(340, 28),
        };
        page.Controls.Add(_vol);
        y += rowGap;

        _muted = MakeCheck("Muted");
        _muted.Location = new Point(12, y);
        page.Controls.Add(_muted);
        y += 52;

        _lowLatencyAudio = MakeCheck("Low-latency audio");
        _lowLatencyAudio.Location = new Point(12, y);
        _lowLatencyAudio.Checked = true;
        page.Controls.Add(_lowLatencyAudio);
        y += 52;
        AddHint("Sounds play about 0.15 s sooner after the button. Turn off if the sound crackles on this PC. Applies on next game start.");

        // ── Gameplay ──
        BeginPage(3);
        _startPauseMenu = MakeCheck("Pause menu on Start");
        _startPauseMenu.Location = new Point(12, y);
        _startPauseMenu.Checked = true;
        page.Controls.Add(_startPauseMenu);
        y += 52;
        AddHint("Start opens this port's pause menu in levels and on the map, instead of the original pause screen. Gamepad: Cross picks, Circle goes back, L2/R2 volume. Off: original pause; Esc still opens the menu.");

        _saveLives = MakeCheck("Save lives to memory card");
        _saveLives.Location = new Point(12, y);
        _saveLives.Checked = true;
        page.Controls.Add(_saveLives);
        y += 52;
        AddHint("Load Game restores the lives you had when you saved, like Crash 2 and 3. Off: every load starts with 4 lives, as in the original.");

        _analogMovement = MakeCheck("Analog movement (left stick)");
        _analogMovement.Location = new Point(12, y);
        page.Controls.Add(_analogMovement);
        y += 52;
        AddHint("The gamepad left stick steers Crash in any direction, not only the 8 of the D-pad. D-pad and keyboard are unchanged.");

        _classicBoxCounter = MakeCheck("Classic box counter");
        _classicBoxCounter.Location = new Point(12, y);
        page.Controls.Add(_classicBoxCounter);
        y += 52;
        AddHint("Crash 2 style: a spinning crate and boxes broken / boxes needed at the top of the screen, in the game's own digits. It shows with the fruit and lives counters (hold Triangle).");

        _classicBoxCounterOnBreak = MakeCheck("Show box counter when a box breaks");
        _classicBoxCounterOnBreak.Location = new Point(12, y);
        page.Controls.Add(_classicBoxCounterOnBreak);
        y += 52;
        AddHint("Also shows the classic box counter for a moment every time a box breaks. Off: only with the fruit and lives counters (Triangle), like Crash 2 and 3.");

        _boxCounter = MakeCheck("Corner box counter");
        _boxCounter.Location = new Point(12, y);
        page.Controls.Add(_boxCounter);
        y += 52;
        AddHint("Always shows boxes broken / boxes needed for the gem in the corner during levels. Turns gray when a death loses the gem: Crash 1 forgets the boxes broken before the last checkpoint.");

        _gemHints = MakeCheck("Gem hints");
        _gemHints.Location = new Point(12, y);
        page.Controls.Add(_gemHints);
        y += 52;
        AddHint("On the map, a card shows what each level's gem needs: all boxes without dying, and which colored gem opens its gem path. In levels: a reminder at the start, which gem an inactive gem platform needs, and a notice when a death loses the gem.");

        _gemSparkle = MakeCheck("Gem sparkle");
        _gemSparkle.Location = new Point(12, y);
        page.Controls.Add(_gemSparkle);
        y += 52;
        AddHint("Gems glow and twinkle like the Crash 2 and 3 crystals: the gems at the level end and on the map get a soft colored glow and little stars; owned gem platforms only the stars.");

        _singleBoxDrop = MakeCheck("Japanese box drop (one box)");
        _singleBoxDrop.Location = new Point(12, y);
        page.Controls.Add(_singleBoxDrop);
        y += 52;
        AddHint("At the level end, after a run without deaths, only one box drops on Crash for the boxes you missed, like the Japanese version. The number still shows how many you missed. Off: one box per missed box, as in the original.");

        _newGemOnly = MakeCheck("New gem only");
        _newGemOnly.Location = new Point(12, y);
        page.Controls.Add(_newGemOnly);
        y += 52;
        AddHint("When you earn a gem, the level end shows only the new gem and skips the parade of every gem you already have. The gem is still saved. Off: all your gems fly by first, as in the original.");

        _pityMask = MakeCheck("Pity mask");
        _pityMask.Location = new Point(12, y);
        page.Controls.Add(_pityMask);
        y += 52;
        AddHint("After 3 deaths in a row without reaching a new checkpoint, Crash respawns with an Aku Aku mask, and again after every later death there, like Crash 2 and 3. Not in boss fights or on the hog.");

        _introOnNewGame = MakeCheck("Story intro on New Game");
        _introOnNewGame.Location = new Point(12, y);
        page.Controls.Add(_introOnNewGame);
        y += 52;
        AddHint("New Game plays the story cutscene before the map, like Crash 2 and 3. Start skips it. Off: the intro only plays when you wait on the title screen, as in the original.");

        _doubleWumpaCrate = MakeCheck("Double wumpa crate");
        _doubleWumpaCrate.Location = new Point(12, y);
        page.Controls.Add(_doubleWumpaCrate);
        y += 52;
        AddHint("A wumpa crate gives 2 wumpa for each bounce instead of 1, like Crash 3. Off: 1 wumpa per bounce, as in the original.");
        _mapWrapAround = MakeCheck("Island map wrap-around");
        _mapWrapAround.Location = new Point(12, y);
        page.Controls.Add(_mapWrapAround);
        y += 52;
        AddHint("On the island map, once the Cortex level is unlocked: push forward on the Cortex level to go to N. Sanity Beach, and back on N. Sanity Beach to go to the Cortex level. The map fades out and in. Off: both ends stop, as in the original.");
        _cortexPowerFirst = MakeCheck("Cortex Power before Heavy Machinery");
        _cortexPowerFirst.Location = new Point(12, y);
        page.Controls.Add(_cortexPowerFirst);
        y += 52;
        AddHint("On the third island, the first level (where Crash stands at the power plant) is Cortex Power and the second is Heavy Machinery, so the map and the level order match. Progress and gems stay with the map spot: turned off with only one of the two finished, the other one counts as finished.");
        _fixOversights = MakeCheck("Fix original oversights");
        _fixOversights.Location = new Point(12, y);
        page.Controls.Add(_fixOversights);
        y += 52;
        AddHint("Fixes small mistakes left in the original game: the river fish in Upstream and Up the Creek and Ripper Roo now show their shadow, and the night sky at the top of the Lights Out tower is no longer hidden by the level's darkness. Off: as in the original.");

        // Scroll extent = last control + a small margin (no empty hint gap at the end).
        foreach (var p in pages)
            p.AutoScrollMinSize = new Size(0, p.Controls.Cast<Control>().Max(c => c.Bottom) + 12);

        var save = MakePrimaryBtn("Save");
        save.Click += (_, _) =>
        {
            Emit(new
            {
                type = "saveSettings",
                masterVolume = (_vol?.Value ?? 100) / 100.0,
                muted = _muted?.Checked ?? false,
                lowLatencyAudio = _lowLatencyAudio?.Checked ?? true,
                fullscreen = _fullscreen?.Checked ?? false,
                widescreen = _widescreen?.Checked ?? false,
                interpolatedFps = _interpolatedFps?.Checked ?? false,
                frameRate = _frameRate?.SelectedItem is Kv frKv ? frKv.Value : 0,
                internalResolution = _internalRes?.SelectedItem is Kv irKv ? irKv.Value : 4,
                textureFilter = _texFilter?.SelectedItem is Kv tfKv ? tfKv.Value : 0,
                textureFilterStrength = (_filterStrength?.Value ?? 50) / 100.0,
                dedither = _dedither?.Checked ?? false,
                scaledDither = !(_hiResDither?.Checked ?? false),
                dejitter = _dejitter?.Checked ?? false,
                crtFilter = _crtFilter?.Checked ?? false,
                crtCurvature = _crtCurvature?.Checked ?? true,
                autoTune = _autoTune?.Checked ?? true,
                graphicsApi = _renderer?.SelectedItem is Kv gaKv ? gaKv.Value : 0,
                saveLives = _saveLives?.Checked ?? true,
                analogMovement = _analogMovement?.Checked ?? false,
                boxCounter = _boxCounter?.Checked ?? false,
                classicBoxCounter = _classicBoxCounter?.Checked ?? true,
                classicBoxCounterOnBreak = _classicBoxCounterOnBreak?.Checked ?? false,
                gemHints = _gemHints?.Checked ?? false,
                gemSparkle = _gemSparkle?.Checked ?? false,
                singleBoxDrop = _singleBoxDrop?.Checked ?? false,
                newGemOnly = _newGemOnly?.Checked ?? false,
                pityMask = _pityMask?.Checked ?? false,
                introOnNewGame = _introOnNewGame?.Checked ?? false,
                doubleWumpaCrate = _doubleWumpaCrate?.Checked ?? false,
                mapWrapAround = _mapWrapAround?.Checked ?? false,
                cortexPowerFirst = _cortexPowerFirst?.Checked ?? false,
                fixOriginalOversights = _fixOversights?.Checked ?? false,
                startPauseMenu = _startPauseMenu?.Checked ?? true,
            });
            CloseSheet();
        };
        var back = MakeGhostBtn("Back");
        back.Click += (_, _) => CloseSheet();
        card.Controls.Add(save);
        card.Controls.Add(back);

        void ShowTab(int index)
        {
            for (var i = 0; i < pages.Length; i++)
                pages[i].Visible = i == index;
            _settingsTab = index;
        }

        void LayoutSettingsSheet()
        {
            const int popupPad = 16;
            const int marginX = 36;
            const int footerH = 66;
            if (_sheetHost != null)
            {
                var hostH = _sheetHost.ClientSize.Height > 100
                    ? _sheetHost.ClientSize.Height
                    : ClientSize.Height;
                var h = Math.Max(480, hostH - popupPad * 2);
                if (card.Height != h)
                    card.Height = h;
                CenterChild(_sheetHost, card);
            }

            title.Location = new Point(marginX, 22);
            // Bungee's tall line box makes the AutoSize label end well below the glyphs:
            // start the tabs under the label, never inside it.
            tabs.Location = new Point(28, Math.Max(80, title.Bottom + 4));
            tabs.Size = new Size(Math.Max(280, card.ClientSize.Width - 56), 40);
            var listTop = tabs.Bottom + 12;
            foreach (var p in pages)
            {
                p.Location = new Point(16, listTop);
                p.Size = new Size(
                    Math.Max(280, card.ClientSize.Width - 32),
                    Math.Max(140, card.ClientSize.Height - listTop - footerH - 4));
            }
            var by = card.ClientSize.Height - footerH + 10;
            save.Location = new Point(marginX, by);
            back.Location = new Point(marginX + 174, by);
        }

        // Pick the page and size the card before it is shown: building all pages
        // visible and hiding/resizing afterwards flashed black/white boxes on open.
        // Hidden pages create their controls the first time their tab is shown.
        tabs.SelectedIndex = _settingsTab;
        tabs.SelectedIndexChanged += (_, _) => ShowTab(tabs.SelectedIndex);
        ShowTab(tabs.SelectedIndex);
        LayoutSettingsSheet();
        card.Resize += (_, _) => LayoutSettingsSheet();
        OpenSheet(card);
        LayoutSettingsSheet();
        BeginInvoke(() =>
        {
            if (_activeSheet == card && !_disposed)
                LayoutSettingsSheet();
        });
        SyncFilterStrengthRow();
        Emit(new { type = "getState" });
    }

    void ShowMods()
    {
        var card = MakeCard(960, 640);
        card.AutoScroll = false;

        var title = MakeTitle("Mods");
        card.Controls.Add(title);

        // 3.0 (#131): Installed | Store | Create tabs. No Store tab when the store is turned off.
        var storeOn = RecompOne.Runtime.Modding.Store.ModStore.StoreEnabled;
        int[] pages = storeOn ? [ModsPageInstalled, ModsPageStore, ModsPageCreate] : [ModsPageInstalled, ModsPageCreate];
        var tabs = new SheetTabStrip(storeOn ? ["Installed", "Store", "Create"] : ["Installed", "Create"]);
        card.Controls.Add(tabs);

        var hint = new Label
        {
            Text = "Drop mods into the mods folder next to the exe. Enable/disable here; restart the game to apply hooks. Asset packs can hot-reload in-game.",
            ForeColor = Color.FromArgb(160, NativeTheme.Sand),
            Font = NativeTheme.MakeNunito(14),
            Location = new Point(36, 88),
            Size = new Size(880, 36),
            BackColor = Color.Transparent,
        };
        card.Controls.Add(hint);

        var list = new DoubleBufferedPanel
        {
            Location = new Point(28, 132),
            Size = new Size(900, 420),
            AutoScroll = true,
            BackColor = Color.Transparent,
        };
        // Prefer vertical scroll only — width is clamped below so H-bar never appears.
        list.HorizontalScroll.Maximum = 0;
        card.Controls.Add(list);

        _modChecks.Clear();

        var expanded = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        StoreView? store = null;
        CreateView? create = null;
        HowToPage? howTo = null;
        var page = ModsPageInstalled;   // Control.Visible reads false until the sheet is shown

        void RebuildList()
        {
            if (page != ModsPageInstalled) return;
            var preserved = _modChecks
                .Where(kv => kv.Value is { IsDisposed: false })
                .ToDictionary(kv => kv.Key, kv => kv.Value.Checked, StringComparer.OrdinalIgnoreCase);
            _modChecks.Clear();
            list.Controls.Clear();
            list.AutoScrollPosition = Point.Empty;

            // Parsed on each rebuild: host state arrives again after a store install.
            var groups = BuildModGroups(ParseModEntries());
            var readmes = RecompOne.Runtime.Modding.Store.ModDetails.Installed();
            foreach (var g in groups)
                expanded.TryAdd(g.Key, g.Key != "stub" || _modsStubExpanded);

            // Pad + always reserve the vertical scrollbar gutter so when V-scroll
            // appears ClientSize shrinks but children still fit (no H-scroll).
            const int pad = 10;
            int gutter = SystemInformation.VerticalScrollBarWidth + 2;
            int innerW = Math.Max(200, list.Width - pad * 2 - gutter);
            int y = 4;

            if (groups.Count == 0)
            {
                list.Controls.Add(new Label
                {
                    Text = storeOn
                        ? "(no mods found — get one from the Store tab, or make your own in Create)"
                        : "(no mods found — open the folder and add one, or make your own in Create)",
                    ForeColor = Color.FromArgb(160, NativeTheme.Sand),
                    Font = NativeTheme.MakeNunito(16),
                    Location = new Point(pad, y + 8),
                    Size = new Size(innerW, 48),
                    BackColor = Color.Transparent,
                });
                SuppressHorizontalScroll(list);
                return;
            }

            var tools = RecompOne.Runtime.Modding.StoreFront.StoreUi.OpenableTools();
            foreach (var g in groups)
            {
                bool open = expanded.TryGetValue(g.Key, out var isOpen) && isOpen;
                var header = MakeModCategoryHeader(g.Title, g.Entries.Count, open, innerW);
                header.Location = new Point(pad, y);
                string key = g.Key;
                void Toggle()
                {
                    expanded[key] = !expanded[key];
                    if (key == "stub")
                        _modsStubExpanded = expanded[key];
                    RebuildList();
                }
                header.Click += (_, _) => Toggle();
                foreach (Control child in header.Controls)
                    child.Click += (_, _) => Toggle();
                list.Controls.Add(header);
                y += header.Height + 10;

                if (!open)
                {
                    y += 14;
                    continue;
                }

                foreach (var mod in g.Entries)
                {
                    bool enabled = preserved.TryGetValue(mod.Id, out var c) ? c : mod.Enabled;
                    var row = MakeModRow(mod, innerW, enabled, id => store?.OpenById(id), tools.Contains(mod.Id));
                    row.Location = new Point(pad, y);
                    list.Controls.Add(row);
                    y += row.Height + 14;
                    if (readmes.TryGetValue(mod.Id, out var readme)) AddHowToButton(row, mod.Id, () => OpenHowTo(mod, readme));
                }

                y += 18;
            }

            list.Controls.Add(new Panel
            {
                Location = new Point(0, y),
                Size = new Size(1, 8),
                BackColor = Color.Transparent,
            });
            SuppressHorizontalScroll(list);
        }

        string? howToId = null;
        void OpenHowTo(ModListEntry mod, string text)
        {
            howToId = mod.Id;
            hint.Visible = list.Visible = false;
            howTo!.Open(mod.Name, text);
        }
        howTo = new HowToPage(this, () =>
        {
            hint.Visible = list.Visible = page == ModsPageInstalled;
            // Back on the button that opened it.
            if (page == ModsPageInstalled)
                list.Controls.Cast<Control>().SelectMany(row => row.Controls.Cast<Control>())
                    .FirstOrDefault(b => b.Tag as string == "howto:" + howToId)?.Focus();
        });
        card.Controls.Add(howTo.Root);

        var openBtn = MakePrimaryBtn("Open mods folder");
        openBtn.Size = new Size(200, 42);
        openBtn.Click += (_, _) => Emit(new { type = "openMods" });

        var save = MakePrimaryBtn("Save");
        save.Click += (_, _) =>
        {
            var enabled = _modChecks
                .Where(kv => kv.Value is { IsDisposed: false, Checked: true })
                .Select(kv => kv.Key)
                .ToArray();
            Emit(new { type = "saveMods", mods = enabled });
            CloseSheet();
        };
        var back = MakeGhostBtn("Back");
        back.Click += (_, _) => CloseSheet();
        card.Controls.Add(openBtn);
        card.Controls.Add(save);
        card.Controls.Add(back);

        void ShowModsTab(int newPage)
        {
            page = pages.Contains(newPage) ? newPage : ModsPageInstalled;
            howTo.Close();
            hint.Visible = list.Visible = openBtn.Visible = save.Visible = page == ModsPageInstalled;
            if (store != null) store.Root.Visible = page == ModsPageStore;
            create!.Root.Visible = page == ModsPageCreate;
            var index = Array.IndexOf(pages, page);
            if (tabs.SelectedIndex != index) tabs.SelectedIndex = index;
            _modsTab = page;
            if (page == ModsPageInstalled) RebuildList();
            if (page == ModsPageStore) _ = store!.LoadAsync(refresh: false);
            if (page == ModsPageCreate) create.Open();
        }

        if (storeOn)
        {
            store = new StoreView(this, RebuildList, ShowModsTab);
            card.Controls.Add(store.Root);
        }
        create = new CreateView(this, () => Emit(new { type = "getState" }));
        card.Controls.Add(create.Root);
        // Pad/keyboard order: tabs, page content, then the footer buttons.
        var order = 0;
        foreach (var c in new Control?[] { tabs, list, howTo.Root, store?.Root, create.Root, openBtn, save, back })
            if (c != null) c.TabIndex = order++;

        void LayoutModsSheet()
        {
            const int marginX = 36;
            const int footerH = 64;
            title.Location = new Point(marginX, 22);
            tabs.Location = new Point(28, Math.Max(80, title.Bottom + 4));
            tabs.Size = new Size(Math.Min(210 * pages.Length, Math.Max(280, card.ClientSize.Width - 56)), 40);
            var contentTop = tabs.Bottom + 10;
            hint.Location = new Point(marginX, contentTop);
            hint.Width = Math.Max(280, card.ClientSize.Width - marginX * 2);
            // #233: hint wraps on narrow windows; grow it and push the list down.
            hint.Height = Math.Max(36, TextRenderer.MeasureText(hint.Text, hint.Font, new Size(hint.Width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 4);

            int listTop = Math.Max(contentTop + 44, hint.Bottom + 8);
            list.Location = new Point(28, listTop);
            list.Size = new Size(
                Math.Max(320, card.ClientSize.Width - 56),
                Math.Max(160, card.ClientSize.Height - listTop - footerH - 16));

            create.Root.Bounds = new Rectangle(28, contentTop,
                Math.Max(320, card.ClientSize.Width - 56),
                Math.Max(160, card.ClientSize.Height - contentTop - footerH - 16));
            if (store != null) store.Root.Bounds = create.Root.Bounds;
            howTo.Root.Bounds = create.Root.Bounds;

            int by = card.ClientSize.Height - footerH + 8;
            openBtn.Location = new Point(marginX, by);
            save.Location = new Point(card.ClientSize.Width - marginX - 160 - 12 - 160, by);
            back.Location = new Point(card.ClientSize.Width - marginX - 160, by);

            RebuildList();
        }

        _sheetBack = () => howTo.Close() || page == ModsPageStore && store!.Back();
        _modsStateChanged = () =>
        {
            if (_activeSheet == card) RebuildList();
        };

        // #233: the AutoSize title box reaches past y 88 and painted over the hint; send it behind everything.
        title.SendToBack();
        card.Resize += (_, _) => LayoutModsSheet();
        tabs.SelectedIndexChanged += (_, _) => ShowModsTab(pages[tabs.SelectedIndex]);
        ShowModsTab(_modsTab);
        OpenSheetFill(card);
        LayoutModsSheet();
        Emit(new { type = "getState" });
        // Update badges on Installed: one quiet list fetch (cached by the backend).
        if (store != null) _ = store.LoadAsync(refresh: false);
    }

    const int ModsPageInstalled = 0, ModsPageStore = 1, ModsPageCreate = 2;

    /// <summary>Last Mods page (ModsPage…) for this launcher session.</summary>
    int _modsTab;

    List<ModListEntry> ParseModEntries()
    {
        var entries = new List<ModListEntry>();
        if (_pendingDiscoveredMods.ValueKind != JsonValueKind.Array) return entries;
        foreach (var m in _pendingDiscoveredMods.EnumerateArray())
        {
            var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(id)) continue;
            var name = m.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? id : id;
            var version = m.TryGetProperty("version", out var verEl) ? verEl.GetString() ?? "" : "";
            var author = m.TryGetProperty("author", out var authEl) ? authEl.GetString() ?? "" : "";
            var category = m.TryGetProperty("category", out var catEl) ? catEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(category))
                category = InferModCategory(id, name);
            var enabled = !m.TryGetProperty("enabled", out var en) || en.ValueKind == JsonValueKind.True;
            entries.Add(new ModListEntry(id, name, version, author, category.Trim().ToLowerInvariant(), enabled));
        }
        return entries;
    }

    sealed record ModListEntry(string Id, string Name, string Version, string Author, string Category, bool Enabled);

    sealed record ModGroup(string Key, string Title, List<ModListEntry> Entries);

    static string InferModCategory(string id, string name)
    {
        if (id.Equals("auto-spin", StringComparison.OrdinalIgnoreCase))
            return "gameplay";
        if (id.EndsWith("-stub", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Stub", StringComparison.OrdinalIgnoreCase))
            return "stub";
        return "installed";
    }

    static string CategoryTitle(string key) => key switch
    {
        "gameplay" => "Gameplay",
        "assets" => "Assets",
        "installed" => "Installed",
        "stub" => "Samples & stubs",
        _ => string.IsNullOrWhiteSpace(key)
            ? "Installed"
            : char.ToUpperInvariant(key[0]) + key[1..],
    };

    static List<ModGroup> BuildModGroups(List<ModListEntry> entries)
    {
        static int Rank(string key) => key switch
        {
            "gameplay" => 0,
            "assets" => 1,
            "installed" => 2,
            "stub" => 100,
            _ => 50,
        };

        return entries
            .GroupBy(e => e.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => Rank(g.Key.ToLowerInvariant()))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ModGroup(
                g.Key.ToLowerInvariant(),
                CategoryTitle(g.Key.ToLowerInvariant()),
                g.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();
    }

    static void SuppressHorizontalScroll(ScrollableControl panel)
    {
        // Children are width-clamped; force the virtual canvas not to grow sideways.
        panel.HorizontalScroll.Value = 0;
        panel.HorizontalScroll.Visible = false;
        panel.HorizontalScroll.Enabled = false;
        var min = panel.AutoScrollMinSize;
        if (min.Width != 0)
            panel.AutoScrollMinSize = new Size(0, min.Height);
    }

    Panel MakeModCategoryHeader(string title, int count, bool expanded, int width)
    {
        var p = new DoubleBufferedPanel
        {
            Size = new Size(width, 40),
            Cursor = Cursors.Hand,
            BackColor = Color.FromArgb(36, NativeTheme.CardTop),
            TabStop = true,
        };
        var arrow = expanded ? "▼" : "▶";
        p.Controls.Add(new Label
        {
            Text = $"{arrow}  {title.ToUpperInvariant()}",
            Font = NativeTheme.MakeNunito(16, extraBold: true),
            ForeColor = NativeTheme.Wumpa,
            Location = new Point(14, 8),
            AutoSize = true,
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
        });
        p.Controls.Add(new Label
        {
            Text = count == 1 ? "1 mod" : $"{count} mods",
            Font = NativeTheme.MakeNunito(13),
            ForeColor = Color.FromArgb(150, NativeTheme.Sand),
            Location = new Point(Math.Max(80, width - 96), 10),
            Size = new Size(84, 22),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
        });
        p.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(70, 255, 160, 40), 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
        };
        return p;
    }

    Panel MakeModRow(ModListEntry mod, int width, bool enabled, Action<string>? openUpdate = null, bool tool = false)
    {
        var row = new DoubleBufferedPanel
        {
            Size = new Size(width, 64),
            BackColor = Color.FromArgb(28, 18, 14),
        };
        row.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(55, 255, 180, 80), 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, row.Width - 1, row.Height - 1);
        };

        var label = string.IsNullOrWhiteSpace(mod.Version) ? mod.Name : $"{mod.Name}  v{mod.Version}";
        if (!string.IsNullOrWhiteSpace(mod.Author))
            label += $"  —  {mod.Author}";

        var check = MakeCheck(label);
        check.Font = NativeTheme.MakeNunito(17);
        check.AutoSize = false;
        check.Location = new Point(16, 10);
        check.Size = new Size(Math.Max(120, width - 32 - 230), 28);
        var blocked = RecompOne.Runtime.Modding.StoreFront.StoreUi.BlockedReason(mod.Id);
        check.Checked = enabled && blocked == null;
        check.Enabled = blocked == null;
        _modChecks[mod.Id] = check;
        row.Controls.Add(check);

        // 3.0: where the mod came from, plus an Update button when the store has a newer version.
        var source = RecompOne.Runtime.Modding.StoreFront.StoreUi.SourceOf(mod.Id, mod.Author);
        var tag = new BadgeLabel(blocked != null ? "WITHDRAWN" : RecompOne.Runtime.Modding.StoreFront.StoreUi.SourceLabel(source).ToUpperInvariant(),
            blocked != null ? Color.FromArgb(150, 40, 20) : source == RecompOne.Runtime.Modding.StoreFront.ModSource.Store ? Color.FromArgb(40, 70, 90) : Color.FromArgb(52, 40, 30),
            Color.FromArgb(220, NativeTheme.Sand));
        row.Controls.Add(tag);
        tag.Location = new Point(width - 14 - tag.PreferredWidth, 12);
        var right = tag.Left;
        if (tool)
        {
            var openTool = MakePrimaryBtn("Open");
            openTool.Font = NativeTheme.MakeNunito(13, extraBold: true);
            openTool.Size = new Size(96, 30);
            openTool.Location = new Point(right - 10 - openTool.Width, 8);
            openTool.Click += (_, _) => OpenTool(openTool, mod.Id);
            row.Controls.Add(openTool);
            right = openTool.Left;
        }
        if (openUpdate != null && RecompOne.Runtime.Modding.StoreFront.StoreUi.HasUpdate(mod.Id))
        {
            var upd = MakePrimaryBtn("Update");
            upd.Font = NativeTheme.MakeNunito(13, extraBold: true);
            upd.Size = new Size(96, 30);
            upd.Location = new Point(right - 10 - upd.Width, 8);
            upd.Click += (_, _) => openUpdate(mod.Id);
            row.Controls.Add(upd);
        }

        row.Controls.Add(new Label
        {
            Text = blocked != null ? $"{mod.Id}  ·  {blocked}" : mod.Id,
            UseMnemonic = false,
            ForeColor = Color.FromArgb(130, NativeTheme.Sand),
            Font = NativeTheme.MakeNunito(12),
            Location = new Point(50, 38),
            Size = new Size(Math.Max(80, width - 66), 18),
            BackColor = Color.Transparent,
            AutoEllipsis = true,
        });

        return row;
    }

    /// <summary>Open button of a mod with its own window (IModTool). Off while the window comes up.</summary>
    async void OpenTool(Button button, string id)
    {
        var text = button.Text;
        button.Text = "Opening…";
        button.Enabled = false;
        RecompOne.Runtime.Modding.StoreFront.StoreUi.OpenTool(id,
            a => { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); }, ShowToolFailed);
        await Task.Delay(RecompOne.Runtime.Modding.StoreFront.StoreUi.ToolStartMs);
        if (button.IsDisposed) return;
        button.Text = text;
        button.Enabled = true;
    }

    void ShowToolFailed(string text) =>
        ShowNotice(RecompOne.Runtime.Modding.StoreFront.StoreUi.ToolFailedTitle, text,
            RecompOne.Runtime.Modding.StoreFront.StoreUi.ToolFailedHelp);

    void ShowCheat()
    {
        var card = MakeCard(520, 460);
        card.Controls.Add(MakeTitle("Cheat"));
        var y = 110;
        card.Controls.Add(Hint("Cheat toggles for NTSC-U. Applied while the game is running (also open in-game Developer Menu with the hotkey).", ref y));
        _cheatLives = MakeCheck("Infinite Lives");
        _cheatLives.Location = new Point(36, y);
        card.Controls.Add(_cheatLives);
        y += 40;
        _cheatLevel = MakeCheck("Level Select");
        _cheatLevel.Location = new Point(36, y);
        card.Controls.Add(_cheatLevel);
        y += 40;
        _cheatGod = MakeCheck("God Mode");
        _cheatGod.Location = new Point(36, y);
        card.Controls.Add(_cheatGod);
        y += 40;
        _cheatFly = MakeCheck("Fly  (D-pad/stick, Cross/R1 up, Triangle/L2 down)");
        _cheatFly.Location = new Point(36, y);
        card.Controls.Add(_cheatFly);
        y += 40;
        card.Controls.Add(Hint("99 Lives (map) and Instant Save Menu are one-shots available in the in-game Developer Menu.", ref y));

        var save = MakePrimaryBtn("Save");
        save.Location = new Point(36, y + 12);
        save.Click += (_, _) =>
        {
            Emit(new
            {
                type = "saveCheats",
                infiniteLives = _cheatLives?.Checked ?? false,
                levelSelect = _cheatLevel?.Checked ?? false,
                godMode = _cheatGod?.Checked ?? false,
                fly = _cheatFly?.Checked ?? false,
            });
            CloseSheet();
        };
        var back = MakeGhostBtn("Back");
        back.Location = new Point(210, y + 12);
        back.Click += (_, _) => CloseSheet();
        card.Controls.Add(save);
        card.Controls.Add(back);
        card.Height = Math.Max(card.Height, y + 80);
        OpenSheet(card);
        Emit(new { type = "getState" });
    }

    void ShowError(JsonElement data)
    {
        ShowPrep(false);
        _canStart = false;
        _status = "";
        _stage.Invalidate();

        var title = data.TryGetProperty("title", out var t) ? t.GetString() ?? "Disc problem" : "Disc problem";
        var problem = data.TryGetProperty("message", out var m) ? m.GetString()
            : data.TryGetProperty("problem", out var p) ? p.GetString() : "Something went wrong.";
        var fix = data.TryGetProperty("fix", out var f) ? f.GetString()
            : "Select a valid Crash Bandicoot .chd or a .cue next to its .bin.";
        var focus = data.TryGetProperty("focus", out var fo) ? fo.GetString() ?? "other" : "other";
        FocusLabels.TryGetValue(focus, out var focusLabel);
        focusLabel ??= FocusLabels["other"];

        var card = MakeCard(560, 380);
        card.Controls.Add(MakeTitle(title));
        card.Controls.Add(new Label
        {
            Text = focusLabel,
            ForeColor = NativeTheme.Wumpa,
            Font = NativeTheme.MakeNunito(13, extraBold: true),
            Location = new Point(36, 108),
            AutoSize = true,
            BackColor = Color.FromArgb(40, 255, 138, 0),
            Padding = new Padding(10, 4, 10, 4),
        });
        // #233: stack top-down; the path label used to sit under "How to fix it".
        var wrong = Section("What went wrong", problem ?? "", new Point(36, 148), 540);
        card.Controls.Add(wrong);
        var howTo = Section("How to fix it", fix ?? "", new Point(36, wrong.Bottom + 12), 540);
        card.Controls.Add(howTo);
        int y = howTo.Bottom + 8;

        var paths = new List<string>();
        if (data.TryGetProperty("cuePath", out var cp) && cp.GetString() is { Length: > 0 } cue)
            paths.Add(Path.GetExtension(cue) + "  " + cue);
        if (data.TryGetProperty("binPath", out var bp) && bp.GetString() is { Length: > 0 } bin)
            paths.Add(".bin  " + bin);
        if (paths.Count > 0)
        {
            card.Controls.Add(new Label
            {
                Text = string.Join("\n", paths),
                ForeColor = Color.FromArgb(180, NativeTheme.Sand),
                Font = NativeTheme.MakeNunito(11),
                Location = new Point(36, y),
                Size = new Size(540, 40),
                UseMnemonic = false,
                BackColor = Color.Transparent,
            });
            y += 40 + 8;
        }
        int btnY = Math.Max(310, y + 4);

        var pick = MakePrimaryBtn("Select disc");
        pick.Size = new Size(180, 42);
        pick.Location = new Point(36, btnY);
        pick.Click += (_, _) =>
        {
            CloseSheet();
            Emit(new { type = "pickDisc" });
        };
        var close = MakeGhostBtn("Close");
        close.Location = new Point(230, btnY);
        close.Click += (_, _) => CloseSheet();
        card.Controls.Add(pick);
        card.Controls.Add(close);
        card.Height = Math.Max(card.Height, pick.Bottom + 40);
        OpenSheet(card);
    }

    void ShowDesktopWarning(JsonElement data)
    {
        var title = data.TryGetProperty("title", out var t) ? t.GetString() ?? "Running from the Desktop" : "Running from the Desktop";
        var message = data.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        var fix = data.TryGetProperty("fix", out var f) ? f.GetString() ?? "" : "";
        var path = data.TryGetProperty("path", out var p) ? p.GetString() : null;

        var card = MakeCard(560, 340);
        card.Controls.Add(MakeTitle(title));
        // #233: stack top-down so wrapped sections push the rest down (the path label sat under "What to do").
        var why = Section("Why this matters", message, new Point(36, 110), 540);
        card.Controls.Add(why);
        var what = Section("What to do", fix, new Point(36, why.Bottom + 17), 540);
        card.Controls.Add(what);
        int y = what.Bottom + 10;
        if (!string.IsNullOrEmpty(path))
        {
            var pathText = "Current folder  " + path;
            var pathFont = NativeTheme.MakeNunito(13);
            int pathH = TextRenderer.MeasureText(pathText, pathFont, new Size(540, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 4;
            card.Controls.Add(new Label
            {
                Text = pathText,
                ForeColor = Color.FromArgb(180, NativeTheme.Sand),
                Font = pathFont,
                Location = new Point(36, y),
                Size = new Size(540, pathH),
                UseMnemonic = false,
                BackColor = Color.Transparent,
            });
            y += pathH + 6;
        }
        var got = MakePrimaryBtn("Got it");
        got.Location = new Point(36, Math.Max(285, y));
        got.Click += (_, _) => CloseSheet();
        card.Controls.Add(got);
        card.Height = Math.Max(card.Height, got.Bottom + 40);
        OpenSheet(card);
    }

    void ShowBlockedMods(string text)
    {
        Emit(new { type = "getState" });
        if (_sheetHost.Visible) return; // the Mods page shows it too
        ShowNotice(RecompOne.Runtime.Modding.StoreFront.StoreUi.BlockedTitle, text,
            RecompOne.Runtime.Modding.StoreFront.StoreUi.BlockedHelp);
    }

    void ShowNotice(string title, string text, string help)
    {
        var card = MakeCard(560, 340);
        card.Controls.Add(MakeTitle(title));
        var why = Section("What happened", text, new Point(36, 110), 540);
        card.Controls.Add(why);
        var what = Section("What to do", help,
            new Point(36, why.Bottom + 17), 540);
        card.Controls.Add(what);
        var got = MakePrimaryBtn("Got it");
        got.Location = new Point(36, Math.Max(285, what.Bottom + 16));
        got.Click += (_, _) => CloseSheet();
        card.Controls.Add(got);
        card.Height = Math.Max(card.Height, got.Bottom + 40);
        OpenSheet(card);
    }

    Label BodyLabel(string text, Point loc, int w, int h) => new()
    {
        Text = text,
        ForeColor = Color.FromArgb(210, NativeTheme.Sand),
        Font = NativeTheme.MakeNunito(16),
        Location = loc,
        Size = new Size(w, h),
        BackColor = Color.Transparent,
    };

    Label Hint(string text, ref int y)
    {
        var lbl = new Label
        {
            Text = text,
            ForeColor = Color.FromArgb(160, NativeTheme.Sand),
            Font = NativeTheme.MakeNunito(14),
            Location = new Point(36, y),
            Size = new Size(540, 40),
            BackColor = Color.Transparent,
        };
        y += 44;
        return lbl;
    }

    Panel Section(string heading, string body, Point loc, int width)
    {
        // #233: messages wrap to 3+ lines; a fixed 2-line body clipped them.
        var bodyFont = NativeTheme.MakeNunito(13);
        int bodyH = Math.Max(36, TextRenderer.MeasureText(body, bodyFont, new Size(width - 24, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 4);
        var p = new Panel
        {
            Location = loc,
            Size = new Size(width, 28 + bodyH + 4),
            BackColor = Color.FromArgb(70, 0, 0, 0),
        };
        p.Controls.Add(new Label
        {
            Text = heading.ToUpperInvariant(),
            ForeColor = Color.FromArgb(120, NativeTheme.Sand),
            Font = NativeTheme.MakeNunito(11, extraBold: true),
            Location = new Point(12, 8),
            AutoSize = true,
            BackColor = Color.Transparent,
        });
        p.Controls.Add(new Label
        {
            Text = body,
            ForeColor = Color.FromArgb(230, NativeTheme.Sand),
            Font = bodyFont,
            Location = new Point(12, 28),
            Size = new Size(width - 24, bodyH),
            UseMnemonic = false,
            BackColor = Color.Transparent,
        });
        return p;
    }

    ComboBox MakeCombo(Point loc, (int Value, string Text)[] items)
    {
        var cb = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = loc,
            Size = new Size(310, 32),
            Font = NativeTheme.MakeNunito(16),
            BackColor = Color.FromArgb(30, 20, 12),
            ForeColor = NativeTheme.Sand,
            FlatStyle = FlatStyle.Flat,
            DisplayMember = "Text",
            ValueMember = "Value",
            DataSource = items.Select(i => new Kv(i.Value, i.Text)).ToList(),
        };
        return cb;
    }

    void SyncFilterStrengthRow()
    {
        var on = _texFilter?.SelectedValue is int v && v != 0;
        if (_filterStrength != null) _filterStrength.Visible = on;
        if (_filterStrengthLabel != null) _filterStrengthLabel.Visible = on;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _anim.Stop();
            _anim.Dispose();
            _pad.Dispose();
            _map?.Dispose();
            _fontCrash?.Dispose();
            _fontRecomp?.Dispose();
            _fontMenu?.Dispose();
            _fontMenuHot?.Dispose();
            _fontChip?.Dispose();
            _fontFooter?.Dispose();
            _fontVer?.Dispose();
            _fontInfo?.Dispose();
            _fontMark?.Dispose();
            NativeTheme.DisposeFonts();
        }
        base.Dispose(disposing);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    readonly record struct MenuHit(string Label, Rectangle Bounds, int Index);
    sealed record Kv(int Value, string Text);

    /// <summary>Checkbox row: small square + transparent label (no black slab behind text).</summary>
    sealed class ThemeCheck : Panel
    {
        readonly CheckSquare _square;
        readonly Label _label;

        public ThemeCheck(string text)
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
            AutoSize = true;
            Cursor = Cursors.Hand;
            TabStop = true;

            _square = new CheckSquare
            {
                Location = new Point(0, 2),
                Size = new Size(26, 26),
            };
            _label = new Label
            {
                Text = text,
                AutoSize = true,
                BackColor = Color.Transparent,
                ForeColor = NativeTheme.Sand,
                Location = new Point(34, 3),
                Cursor = Cursors.Hand,
            };
            _label.Click += (_, _) => Checked = !Checked;
            Controls.Add(_square);
            Controls.Add(_label);
            Height = 30;
            Width = 34 + _label.PreferredWidth + 4;
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            _label.Font = Font;
            Width = 34 + _label.PreferredWidth + 4;
            Height = Math.Max(30, _label.PreferredHeight + 6);
            _square.Top = Math.Max(0, (Height - _square.Height) / 2);
            _label.Top = Math.Max(0, (Height - _label.PreferredHeight) / 2);
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Checked
        {
            get => _square.Checked;
            set => _square.Checked = value;
        }

        public event EventHandler? CheckedChanged
        {
            add => _square.CheckedChanged += value;
            remove => _square.CheckedChanged -= value;
        }

        protected override void OnEnter(EventArgs e)
        {
            _square.SetHot(true);
            base.OnEnter(e);
        }

        protected override void OnLeave(EventArgs e)
        {
            _square.SetHot(false);
            base.OnLeave(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode is Keys.Space or Keys.Enter)
            {
                Checked = !Checked;
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !_square.Bounds.Contains(e.Location))
                Checked = !Checked;
            base.OnMouseDown(e);
        }
    }

    sealed class CheckSquare : Control
    {
        bool _checked;
        bool _hot;

        public CheckSquare()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable | ControlStyles.UserMouse, true);
            BackColor = NativeTheme.CardTop;
            Cursor = Cursors.Hand;
            TabStop = false;
            Size = new Size(26, 26);
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? CheckedChanged;

        public void SetHot(bool hot)
        {
            if (_hot == hot) return;
            _hot = hot;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            var box = new Rectangle(1, 1, Width - 3, Height - 3);
            var inner = Rectangle.Inflate(box, -3, -3);

            using (var fill = new SolidBrush(_checked ? Color.FromArgb(255, 70, 200, 90) : Color.Black))
                g.FillRectangle(fill, inner);

            using var border = new Pen(_hot ? NativeTheme.WumpaHot : Color.FromArgb(220, 255, 200, 120), 2f);
            g.DrawRectangle(border, box);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hot = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hot = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Checked = !Checked;
                Focus();
            }
            base.OnMouseDown(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode is Keys.Space or Keys.Enter)
            {
                Checked = !Checked;
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }
    }

    sealed class ThemeSlider : Control
    {
        const int PercentCol = 52;
        int _min;
        int _max = 100;
        int _value;
        int _step = 5;
        bool _dragging;
        Font? _pctFont;

        public ThemeSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserMouse | ControlStyles.Selectable, true);
            BackColor = NativeTheme.CardTop;
            Cursor = Cursors.Hand;
            TabStop = true;
            Height = 28;
            _pctFont = NativeTheme.MakeNunito(14, extraBold: true);
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int Minimum
        {
            get => _min;
            set { _min = value; Value = _value; }
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int Maximum
        {
            get => _max;
            set { _max = Math.Max(value, _min + 1); Value = _value; }
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int Step
        {
            get => _step;
            set { _step = Math.Max(1, value); Value = _value; }
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int Value
        {
            get => _value;
            set
            {
                var v = Snap(Math.Clamp(value, _min, _max));
                if (v == _value) return;
                _value = v;
                Invalidate();
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? ValueChanged;

        int Snap(int v)
        {
            if (_step <= 1) return v;
            var snapped = (int)Math.Round(v / (double)_step) * _step;
            return Math.Clamp(snapped, _min, _max);
        }

        Rectangle TrackRect
        {
            get
            {
                var trackY = Height / 2 - 3;
                return new Rectangle(6, trackY, Math.Max(1, Width - PercentCol - 12), 6);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Paint the same card gradient under our bounds so there is no black slab.
            var g = e.Graphics;
            if (Parent != null)
            {
                var state = g.Save();
                g.TranslateTransform(-Left, -Top);
                using var br = new LinearGradientBrush(
                    Parent.ClientRectangle,
                    NativeTheme.CardTop,
                    NativeTheme.CardBottom,
                    160f);
                g.FillRectangle(br, new Rectangle(Left, Top, Width, Height));
                g.Restore(state);
            }
            else
            {
                using var br = new SolidBrush(NativeTheme.CardTop);
                g.FillRectangle(br, ClientRectangle);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var track = TrackRect;
            using (var bg = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
            using (var path = RoundRectPath(track, 3))
                g.FillPath(bg, path);

            if (Focused)
            {
                using var focusPen = new Pen(NativeTheme.WumpaHot, 1.5f);
                g.DrawRectangle(focusPen, 0, 0, Width - 1, Height - 1);
            }

            var t = _max == _min ? 0f : (_value - _min) / (float)(_max - _min);
            var fillW = (int)(track.Width * t);
            if (fillW > 0)
            {
                var fill = new Rectangle(track.X, track.Y, Math.Max(fillW, 1), track.Height);
                using var orange = new LinearGradientBrush(fill, NativeTheme.Wumpa, NativeTheme.WumpaHot, 0f);
                if (fillW < 8)
                    g.FillRectangle(orange, fill);
                else
                {
                    using var path = RoundRectPath(fill, 3);
                    g.FillPath(orange, path);
                }
            }

            var thumbX = track.X + fillW;
            var thumb = new Rectangle(thumbX - 8, Height / 2 - 8, 16, 16);
            using (var thumbBr = new SolidBrush(NativeTheme.Sand))
                g.FillEllipse(thumbBr, thumb);
            using (var ring = new Pen(NativeTheme.Wumpa, 2f))
                g.DrawEllipse(ring, thumb);

            var pctRect = new Rectangle(Width - PercentCol, 0, PercentCol - 2, Height);
            TextRenderer.DrawText(g, $"{_value}%", _pctFont ?? Font, pctRect, NativeTheme.Sand,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            Invalidate();
            base.OnLostFocus(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode is Keys.Left or Keys.Down)
            {
                Value -= Step;
                e.Handled = true;
            }
            else if (e.KeyCode is Keys.Right or Keys.Up)
            {
                Value += Step;
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.X >= Width - PercentCol) return;
            Focus();
            _dragging = true;
            Capture = true;
            SetFromMouse(e.X);
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging) SetFromMouse(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _dragging = false;
            Capture = false;
            base.OnMouseUp(e);
        }

        void SetFromMouse(int x)
        {
            var track = TrackRect;
            var t = Math.Clamp((x - track.X) / (float)Math.Max(1, track.Width), 0f, 1f);
            Value = _min + (int)Math.Round(t * (_max - _min));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pctFont?.Dispose();
                _pctFont = null;
            }
            base.Dispose(disposing);
        }

        static GraphicsPath RoundRectPath(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            var d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    /// <summary>
    /// Row of tabs on top of a sheet (Settings): selected tab = orange like the Save button,
    /// others = dark like Back. Mouse, Left/Right when focused, L1/R1 or Ctrl+Tab switch tabs.
    /// </summary>
    sealed class SheetTabStrip : Control
    {
        const int Gap = 8;
        readonly string[] _tabs;
        int _selected;
        int _hover = -1;
        Font? _tabFont;

        public SheetTabStrip(string[] tabs)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserMouse | ControlStyles.Selectable, true);
            _tabs = tabs;
            BackColor = NativeTheme.CardTop;
            Cursor = Cursors.Hand;
            TabStop = true;
            Height = 40;
            _tabFont = NativeTheme.MakeBungee(16);
        }

        public event EventHandler? SelectedIndexChanged;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int SelectedIndex
        {
            get => _selected;
            set
            {
                var v = Math.Clamp(value, 0, _tabs.Length - 1);
                if (v == _selected) return;
                _selected = v;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>Previous/next tab, wrapping around.</summary>
        public void Step(int direction) =>
            SelectedIndex = (_selected + direction + _tabs.Length) % _tabs.Length;

        Rectangle TabRect(int i)
        {
            var w = (Width - Gap * (_tabs.Length - 1)) / _tabs.Length;
            return new Rectangle(i * (w + Gap), 0, w, Height);
        }

        int HitTest(Point p)
        {
            for (var i = 0; i < _tabs.Length; i++)
                if (TabRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Same card gradient under our bounds (see ThemeSlider), so the gaps blend in.
            var g = e.Graphics;
            if (Parent != null)
            {
                var state = g.Save();
                g.TranslateTransform(-Left, -Top);
                using var br = new LinearGradientBrush(
                    Parent.ClientRectangle,
                    NativeTheme.CardTop,
                    NativeTheme.CardBottom,
                    160f);
                g.FillRectangle(br, new Rectangle(Left, Top, Width, Height));
                g.Restore(state);
            }
            else
            {
                using var br = new SolidBrush(NativeTheme.CardTop);
                g.FillRectangle(br, ClientRectangle);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            for (var i = 0; i < _tabs.Length; i++)
            {
                var r = TabRect(i);
                var selected = i == _selected;
                var back = selected
                    ? (i == _hover ? NativeTheme.WumpaHot : NativeTheme.Wumpa)
                    : (i == _hover ? Color.FromArgb(48, 32, 20) : Color.FromArgb(28, 18, 12));
                using (var fill = new SolidBrush(back))
                    g.FillRectangle(fill, r);

                if (selected && Focused)
                {
                    using var focus = new Pen(NativeTheme.Sand, 2f);
                    g.DrawRectangle(focus, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
                }
                else
                {
                    using var border = new Pen(selected
                        ? Color.FromArgb(220, 255, 180, 60)
                        : Color.FromArgb(140, 255, 200, 120), 1f);
                    g.DrawRectangle(border, r.X, r.Y, r.Width - 1, r.Height - 1);
                }

                TextRenderer.DrawText(g, _tabs[i].ToUpperInvariant(), _tabFont ?? Font, r,
                    selected ? Color.FromArgb(42, 18, 0) : NativeTheme.Sand,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            Invalidate();
            base.OnLostFocus(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            var hit = HitTest(e.Location);
            if (e.Button == MouseButtons.Left && hit >= 0)
            {
                Focus();
                SelectedIndex = hit;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var hit = HitTest(e.Location);
            if (hit != _hover)
            {
                _hover = hit;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = -1;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tabFont?.Dispose();
                _tabFont = null;
            }
            base.Dispose(disposing);
        }
    }

    class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
        }
    }
}

static class NativeUiExtensions
{
    public static void SetStylePublic(this Panel panel)
    {
        typeof(Control).GetMethod("SetStyle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(panel, [ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true]);
        typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(panel, true);
    }

    public static Rectangle InflateCopy(this Rectangle r, int x, int y)
    {
        var c = r;
        c.Inflate(x, y);
        return c;
    }
}

/// <summary>Modal notice card; the second button unlocks after a short delay.</summary>
sealed class GlyphToast : Form
{
    readonly Button _go;
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    readonly List<IDisposable> _owned = [];
    int _left = 10;

    GlyphToast(int k)
    {
        Text = RecompOne.Runtime.Host.Window.TextShaper.Run(4);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(36, 10, 10);
        ForeColor = NativeTheme.Sand;
        AutoScaleMode = AutoScaleMode.None;
        Padding = new Padding(3);

        const int pad = 34, width = 660;
        var inner = width - pad * 2;

        var title = MakeLabel(RecompOne.Runtime.Host.Window.TextShaper.Run(4), NativeTheme.MakeBungee(30), NativeTheme.Danger, inner);
        var body = MakeLabel(RecompOne.Runtime.Host.Window.TextShaper.Run(k), NativeTheme.MakeNunito(17), NativeTheme.Sand, inner);
        var link = MakeLabel(RecompOne.Runtime.Host.Window.TextShaper.Run(9), NativeTheme.MakeNunito(18, extraBold: true), NativeTheme.WumpaHot, inner);

        var open = MakeButton(RecompOne.Runtime.Host.Window.TextShaper.Run(7), primary: true, 200);
        open.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    RecompOne.Runtime.Host.Window.TextShaper.Run(2)) { UseShellExecute = true })?.Dispose();
            }
            catch
            {
                // no browser
            }
        };
        _go = MakeButton(Caption(), primary: false, 250);
        _go.Enabled = false;
        _go.Click += (_, _) => Close();

        var y = pad - 6;
        foreach (var c in new Control[] { title, body, link })
        {
            c.Location = new Point(pad, y);
            Controls.Add(c);
            y += c.Height + 16;
        }
        y += 6;
        open.Location = new Point(pad, y);
        _go.Location = new Point(pad + open.Width + 14, y);
        Controls.Add(open);
        Controls.Add(_go);
        ClientSize = new Size(width, y + open.Height + pad);

        _tick.Tick += (_, _) => Step();
        Shown += (_, _) =>
        {
            _tick.Start();
            open.Focus();
        };
        FormClosing += (_, e) =>
        {
            if (_left > 0 && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        };
    }

    Label MakeLabel(string text, Font font, Color color, int width)
    {
        _owned.Add(font);
        var l = new Label
        {
            Text = text,
            Font = font,
            ForeColor = color,
            BackColor = Color.Transparent,
            UseMnemonic = false,
            AutoSize = false,
            Width = width,
        };
        l.Height = TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 4;
        return l;
    }

    Button MakeButton(string text, bool primary, int width)
    {
        var font = NativeTheme.MakeNunito(17, extraBold: true);
        _owned.Add(font);
        var b = new Button
        {
            Text = text,
            Font = font,
            Size = new Size(width, 42),
            FlatStyle = FlatStyle.Flat,
            UseMnemonic = false,
            BackColor = primary ? NativeTheme.Wumpa : Color.FromArgb(28, 18, 12),
            ForeColor = primary ? Color.FromArgb(42, 18, 0) : NativeTheme.Sand,
            Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderColor = primary ? NativeTheme.WumpaHot : Color.FromArgb(140, 110, 70);
        b.FlatAppearance.MouseOverBackColor = primary ? NativeTheme.WumpaHot : Color.FromArgb(48, 32, 20);
        return b;
    }

    string Caption()
    {
        var t = RecompOne.Runtime.Host.Window.TextShaper.Run(8);
        return _left > 0 ? $"{t} ({_left})" : t;
    }

    void Step()
    {
        if (_left > 0) _left--;
        _go.Text = Caption();
        if (_left > 0) return;
        _tick.Stop();
        _go.Enabled = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(NativeTheme.Danger, 3);
        e.Graphics.DrawRectangle(pen, 1, 1, ClientSize.Width - 3, ClientSize.Height - 3);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Dispose();
            foreach (var d in _owned) d.Dispose();
            _owned.Clear();
        }
        base.Dispose(disposing);
    }

    public static void Pop(Control host, int k)
    {
        try
        {
            using var w = new GlyphToast(k);
            var owner = host.FindForm();
            if (owner is { Visible: true })
                w.ShowDialog(owner);
            else
                w.ShowDialog();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Launcher] notice failed: {ex.Message}");
        }
    }
}
