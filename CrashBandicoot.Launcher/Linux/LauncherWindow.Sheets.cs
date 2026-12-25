using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrashBandicoot.Launcher.Recomp;
using RecompOne.Runtime;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Host.Cheats;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.Modding.StoreFront;
using static CrashBandicoot.Launcher.Linux.LinuxTheme;

namespace CrashBandicoot.Launcher.Linux;

/// <summary>Sheets (Controls, Settings, Mods, Cheat, About, errors). Same content as <c>NativeLauncherUi</c>.</summary>
sealed partial class LauncherWindow
{
    static readonly (string Label, string Id)[] KeyFields =
    [
        ("Cross", "cross"), ("Circle", "circle"), ("Square", "square"), ("Triangle", "triangle"),
        ("Start", "start"), ("Select", "select"),
        ("Up", "up"), ("Down", "down"), ("Left", "left"), ("Right", "right"),
        ("Cheat menu", "cheatMenu"),
    ];

    static readonly Dictionary<string, string> FocusLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cue"] = "Problem with the .cue",
        ["chd"] = "Problem with the .chd",
        ["bin"] = "Problem with the .bin",
        ["pair"] = ".cue + .bin pair",
        ["game"] = "Wrong game / region",
        ["other"] = "Launcher error",
    };

    static readonly string[] SettingsTabNames = ["Display", "Graphics", "Audio", "Gameplay"];

    /// <summary>Whether the Samples &amp; stubs group is expanded in the Mods sheet.</summary>
    bool _modsStubExpanded;

    /// <summary>Settings tab shown when the sheet opens again (kept while the launcher runs).</summary>
    int _settingsTab;

    // ── Building blocks ───────────────────────────────────────────────

    static TextBlock Label(string text, double width = 200) => new()
    {
        Text = text,
        FontSize = 17,
        Foreground = Brush(Sand),
        Width = width,
        VerticalAlignment = VerticalAlignment.Center,
    };

    static TextBlock Hint(string text, double bottom = 20) =>
        WithMargin(BodyText(text, 14, 160), new Thickness(0, 0, 0, bottom));

    static T WithMargin<T>(T control, Thickness margin) where T : Control
    {
        control.Margin = margin;
        return control;
    }

    static StackPanel Row(Control label, Control control, double bottom) => new()
    {
        Orientation = Orientation.Horizontal,
        Margin = new Thickness(0, 0, 0, bottom),
        Children = { label, control },
    };

    static StackPanel ButtonRow(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    static ComboBox MakeCombo((int Value, string Text)[] items, int current)
    {
        var index = Array.FindIndex(items, i => i.Value == current);
        return new ComboBox
        {
            Width = 310,
            MinHeight = 32,
            FontSize = 16,
            ItemsSource = items.Select(i => i.Text).ToArray(),
            SelectedIndex = index < 0 ? 0 : index,
            Tag = items,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    static int ComboValue(ComboBox cb, int fallback) =>
        cb.Tag is (int Value, string Text)[] items && cb.SelectedIndex >= 0 && cb.SelectedIndex < items.Length
            ? items[cb.SelectedIndex].Value
            : fallback;

    static Border Section(string heading, string body) => new()
    {
        Background = Brush(70, 0, 0, 0),
        Padding = new Thickness(12, 8, 12, 10),
        Margin = new Thickness(0, 0, 0, 12),
        Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                BodyText(heading.ToUpperInvariant(), 11, 120, bold: true),
                BodyText(body, 13, 230),
            },
        },
    };

    /// <summary>Title on top (then <paramref name="header"/>, not scrolled), buttons at the bottom, body in between.</summary>
    static Border SheetLayout(double width, string title, Control body, Control buttons, bool scroll,
        Control? header = null)
    {
        var dock = new DockPanel { LastChildFill = true };
        var titleBlock = SheetTitle(title);
        DockPanel.SetDock(titleBlock, Dock.Top);
        dock.Children.Add(titleBlock);
        if (header != null)
        {
            header.Margin = new Thickness(36, 0, 36, 16);
            DockPanel.SetDock(header, Dock.Top);
            dock.Children.Add(header);
        }
        var footer = WithMargin(buttons, new Thickness(36, 14, 36, 24));
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        if (scroll)
        {
            body.Margin = new Thickness(36, 0, 28, 0);
            dock.Children.Add(new ScrollViewer
            {
                Content = body,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            });
        }
        else
        {
            body.Margin = new Thickness(36, 0, 36, 0);
            dock.Children.Add(body);
        }
        var card = MakeCard(width, dock);
        card.Margin = new Thickness(8);
        return card;
    }

    // ── Sheets ────────────────────────────────────────────────────────

    void ShowAbout()
    {
        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                BodyText("Unofficial fan project — not affiliated with Sony, Activision, or Naughty Dog.", 16, 210),
                BodyText("Unofficial tools for a disc you own. First prepare writes a game folder next to the program — later Starts reuse that.", 16, 210),
                BodyText("Prepared files never replace your dump: you still need a valid NTSC-U .chd or .cue + .bin (SCUS-94900) every time you play.", 16, 210),
            },
        };
        var status = BodyText("", 14, 160);
        body.Children.Add(status);

        var back = new ThemeButton("Back", primary: false);
        back.Click += (_, _) => CloseSheet();
        var menu = new ThemeButton("Add to app menu", primary: false, width: 200);
        menu.Click += (_, _) => status.Text = DesktopEntry.Install(out var detail)
            ? "Added to your applications menu as \"Crash Bandicoot: Recompiled\". Steam can add it from there (Add a Non-Steam Game)."
            : "Could not add the menu entry: " + detail;

        // macOS (#14) has no freedesktop app menu: the .app itself goes in Applications.
        if (OperatingSystem.IsMacOS())
            OpenSheet(SheetLayout(598, "About", body, ButtonRow(back), scroll: false), [back]);
        else
            OpenSheet(SheetLayout(598, "About", body, ButtonRow(back, menu), scroll: false), [back, menu]);
    }

    void ShowControls()
    {
        var keys = ConfigManager.Game.Keys;
        var current = new Dictionary<string, string>
        {
            ["cross"] = keys.Cross,
            ["circle"] = keys.Circle,
            ["square"] = keys.Square,
            ["triangle"] = keys.Triangle,
            ["start"] = keys.Start,
            ["select"] = keys.Select,
            ["up"] = keys.Up,
            ["down"] = keys.Down,
            ["left"] = keys.Left,
            ["right"] = keys.Right,
            ["cheatMenu"] = ConfigManager.View.CheatMenuKey,
        };

        var nav = new List<Control>();
        var boxes = new Dictionary<string, KeyCaptureBox>();
        var body = new StackPanel
        {
            Children =
            {
                WithMargin(BodyText("Click a binding, then press a key or a mouse button over it. Backspace, Shift, and Enter work. Escape cancels.", 16, 210),
                    new Thickness(0, 0, 0, 16)),
            },
        };
        foreach (var (label, id) in KeyFields)
        {
            var box = new KeyCaptureBox { BoundKey = current[id], AllowMouse = id != "cheatMenu" };
            boxes[id] = box;
            nav.Add(box);
            body.Children.Add(Row(Label(label, 174), box, 8));
        }

        var fpsKeys = new ThemeCheck("FPS mode keys 1–5") { Checked = ConfigManager.View.FrameRateHotkeys };
        nav.Add(fpsKeys);
        body.Children.Add(WithMargin(fpsKeys, new Thickness(0, 8, 0, 4)));
        body.Children.Add(Hint("1 original, 2 60, 3 120, 4 240, 5 uncapped. Uncheck to free those keys.", 0));

        var stateKeys = new ThemeCheck("Quick save F5–F8") { Checked = ConfigManager.View.SaveStates };
        nav.Add(stateKeys);
        body.Children.Add(WithMargin(stateKeys, new Thickness(0, 8, 0, 4)));
        body.Children.Add(Hint("F5 save state, F8 load, F6/F7 slot. Also in the Esc pause menu.", 0));

        var camKey = new ThemeCheck("Free camera F4") { Checked = ConfigManager.View.FreeCamHotkey };
        nav.Add(camKey);
        body.Children.Add(WithMargin(camKey, new Thickness(0, 8, 0, 4)));
        body.Children.Add(Hint("Fly around the level with the game stopped. The controls show on screen.", 0));

        var save = new ThemeButton("Save", primary: true);
        save.Click += (_, _) =>
        {
            string Get(string id) => KeyBindingNames.Canonical(boxes[id].BoundKey);
            keys.Cross = Get("cross");
            keys.Circle = Get("circle");
            keys.Square = Get("square");
            keys.Triangle = Get("triangle");
            keys.Start = Get("start");
            keys.Select = Get("select");
            keys.Up = Get("up");
            keys.Down = Get("down");
            keys.Left = Get("left");
            keys.Right = Get("right");
            var cheatKey = Get("cheatMenu");
            if (!string.IsNullOrWhiteSpace(cheatKey))
                ConfigManager.View.CheatMenuKey = cheatKey;
            ConfigManager.View.FrameRateHotkeys = fpsKeys.Checked;
            ConfigManager.View.SaveStates = stateKeys.Checked;
            ConfigManager.View.FreeCamHotkey = camKey.Checked;
            ConfigManager.SaveGame();
            SaveView();
            CloseSheet();
        };
        var back = new ThemeButton("Back", primary: false);
        back.Click += (_, _) => CloseSheet();
        // Fills the boxes only: Save keeps it.
        var wasd = new ThemeButton("WASD + mouse", primary: false);
        wasd.Click += (_, _) => FillKeys(RecompOne.Runtime.Config.KeyBindings.WasdMouse());
        var defaults = new ThemeButton("Default keys", primary: false);
        defaults.Click += (_, _) => FillKeys(new RecompOne.Runtime.Config.KeyBindings());
        void FillKeys(RecompOne.Runtime.Config.KeyBindings preset)
        {
            KeyCaptureBox.CancelActive();
            foreach (var (id, key) in KeyPresets.Fields(preset)) boxes[id].BoundKey = key;
        }
        nav.Insert(0, wasd);
        nav.Insert(1, defaults);
        body.Children.Insert(1, WithMargin(ButtonRow(wasd, defaults), new Thickness(0, 0, 0, 12)));
        nav.Add(save);
        nav.Add(back);

        OpenSheet(SheetLayout(644, "Controls", body, ButtonRow(save, back), scroll: true), nav);
    }

    void ShowSettings()
    {
        var view = ConfigManager.View;
        var game = ConfigManager.Game;
        var nav = new List<Control>();
        T Nav<T>(T c) where T : Control
        {
            nav.Add(c);
            return c;
        }

        // Tabs first in the focus order; hidden pages are skipped by MoveSheetFocus.
        var tabs = Nav(new SheetTabs(SettingsTabNames, _settingsTab));

        var fullscreen = Nav(new ThemeCheck("Fullscreen") { Checked = view.Fullscreen });
        var widescreen = Nav(new ThemeCheck("Native widescreen (16:9)") { Checked = view.Widescreen });
        var frameRate = Nav(MakeCombo(
            [(0, "Original (30 FPS)"), (60, "60 FPS"), (120, "120 FPS"), (240, "240 FPS"), (-1, "Uncapped"),
                (25, "25 FPS (PAL speed)")],
            view.FrameRate));
        var interpolatedFps = Nav(new ThemeCheck("Exact 30 FPS logic, interpolated picture") { Checked = view.InterpolatedFps });
        var internalRes = Nav(MakeCombo([(1, "Native (1x)"), (2, "2x"), (4, "4x"), (8, "8x (4K)")],
            view.InternalResolution));

        var texFilter = Nav(MakeCombo([(0, "Off"), (1, "Bilinear"), (2, "Sharp bilinear"), (3, "Soft smooth")],
            view.TextureFilter));
        var strength = Nav(new ThemeSlider { Value = (int)Math.Round(view.TextureFilterStrength * 100) });
        var dedither = Nav(new ThemeCheck("Dedither") { Checked = view.Dedither });
        var dejitter = Nav(new ThemeCheck("Dejitter") { Checked = view.Dejitter });
        var hiResDither = Nav(new ThemeCheck("High-res dither") { Checked = !view.ScaledDither });
        var crtFilter = Nav(new ThemeCheck("CRT filter (MattiasCRT)") { Checked = view.CrtFilter });
        var crtCurvature = Nav(new ThemeCheck("CRT screen curvature") { Checked = view.CrtCurvature });
        var autoTune = Nav(new ThemeCheck("Automatic graphics setup") { Checked = view.AutoTune });
        var renderer = Nav(MakeCombo([(0, "Auto (recommended)"), (3, "Vulkan"), (4, "OpenGL"), (1, "OpenGL 3.3"), (2, "OpenGL ES 3")],
            view.GraphicsApi));

        var vol = Nav(new ThemeSlider { Value = (int)Math.Round(game.MasterVolume * 100) });
        var muted = Nav(new ThemeCheck("Muted") { Checked = game.Muted });
        var lowLatencyAudio = Nav(new ThemeCheck("Low-latency audio") { Checked = game.LowLatencyAudio });

        var startPauseMenu = Nav(new ThemeCheck("Pause menu on Start") { Checked = view.StartPauseMenu });
        var saveLives = Nav(new ThemeCheck("Save lives to memory card") { Checked = view.SaveLives });
        var analogMovement = Nav(new ThemeCheck("Analog movement (left stick)") { Checked = view.AnalogMovement });
        var classicBoxCounter = Nav(new ThemeCheck("Classic box counter") { Checked = view.ClassicBoxCounter });
        var classicBoxCounterOnBreak = Nav(new ThemeCheck("Show box counter when a box breaks") { Checked = view.ClassicBoxCounterOnBreak });
        var boxCounter = Nav(new ThemeCheck("Corner box counter") { Checked = view.BoxCounter });
        var gemHints = Nav(new ThemeCheck("Gem hints") { Checked = view.GemHints });
        var gemSparkle = Nav(new ThemeCheck("Gem sparkle") { Checked = view.GemSparkle });
        var singleBoxDrop = Nav(new ThemeCheck("Japanese box drop (one box)") { Checked = view.SingleBoxDrop });
        var newGemOnly = Nav(new ThemeCheck("New gem only") { Checked = view.NewGemOnly });
        var pityMask = Nav(new ThemeCheck("Pity mask") { Checked = view.PityMask });
        var introOnNewGame = Nav(new ThemeCheck("Story intro on New Game") { Checked = view.IntroOnNewGame });
        var doubleWumpaCrate = Nav(new ThemeCheck("Double wumpa crate") { Checked = view.DoubleWumpaCrate });
        var mapWrapAround = Nav(new ThemeCheck("Island map wrap-around") { Checked = view.MapWrapAround });
        var cortexPowerFirst = Nav(new ThemeCheck("Cortex Power before Heavy Machinery") { Checked = view.CortexPowerFirst });
        var fixOversights = Nav(new ThemeCheck("Fix original oversights") { Checked = view.FixOriginalOversights });

        var strengthRow = Row(Label("Filter strength", 202), strength, 30);
        void SyncStrength() => strengthRow.IsVisible = ComboValue(texFilter, 0) != 0;
        texFilter.SelectionChanged += (_, _) => SyncStrength();
        SyncStrength();

        // One page per tab; Save writes every page, not only the visible one.
        StackPanel[] pages =
        [
            new()
            {
                Children =
                {
                    WithMargin(fullscreen, new Thickness(0, 0, 0, 22)),
                    WithMargin(widescreen, new Thickness(0, 0, 0, 14)),
                    Hint("Native 16:9 gameplay with a wider view. Crates and other objects stay visible in the extra view. Menus, map, and cutscenes stay 4:3."),
                    Row(Label("Frame rate", 202), frameRate, 14),
                    Hint("Gameplay, bonus, level end and map; title and menus stay 30. 60–240: same speed as 30, unique frames. PAL speed: 25 FPS, 17% slower, like a PAL TV. Keys 1–5 switch modes."),
                    WithMargin(interpolatedFps, new Thickness(0, 0, 0, 14)),
                    Hint("With 60–240 FPS: the game logic runs at 30 like the original (tested identical to the PS1), only the picture is interpolated. About 33 ms more input lag."),
                    Row(Label("Internal resolution", 202), internalRes, 14),
                    Hint("Applies on next game start. Use 8x on 4K monitors.", 8),
                },
            },
            new()
            {
                Children =
                {
                    Row(Label("Texture filter", 202), texFilter, 30),
                    strengthRow,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(0, 0, 0, 14),
                        Children = { new Border { Width = 202, Child = dedither }, dejitter },
                    },
                    Hint("Texture filters auto-off on menus & cutscenes. Dedither and dejitter apply everywhere."),
                    WithMargin(hiResDither, new Thickness(0, 0, 0, 14)),
                    Hint("Finer dither dots above 1x internal resolution. Off: dots keep the PS1 pixel size, like the original. No effect with Dedither."),
                    WithMargin(crtFilter, new Thickness(0, 0, 0, 14)),
                    Hint("Curved CRT TV look by Mattias Gustavsson: scanlines, glow, and a shadow mask."),
                    WithMargin(crtCurvature, new Thickness(0, 0, 0, 14)),
                    Hint("Off: the CRT filter draws a flat picture, same scanlines and glow."),
                    WithMargin(autoTune, new Thickness(0, 0, 0, 14)),
                    Hint("Measures the first minutes of play and picks widescreen, frame rate and resolution for this PC. Turns itself off when you change one of those."),
                    Row(Label("Renderer", 202), renderer, 14),
                    Hint("Auto: Vulkan, or OpenGL 4.3 / 3.3 / ES 3 when the graphics driver cannot run it. Pick OpenGL if Vulkan misbehaves on your PC. Applies on next game start.", 8),
                },
            },
            new()
            {
                Children =
                {
                    Row(Label("Master volume", 202), vol, 30),
                    WithMargin(muted, new Thickness(0, 0, 0, 14)),
                    WithMargin(lowLatencyAudio, new Thickness(0, 0, 0, 14)),
                    Hint("Sounds play about 0.15 s sooner after the button. Turn off if the sound crackles on this PC. Applies on next game start.", 8),
                },
            },
            new()
            {
                Children =
                {
                    WithMargin(startPauseMenu, new Thickness(0, 0, 0, 14)),
                    Hint("Start opens this port's pause menu in levels and on the map, instead of the original pause screen. Gamepad: Cross picks, Circle goes back, L2/R2 volume. Off: original pause; Esc still opens the menu."),
                    WithMargin(saveLives, new Thickness(0, 0, 0, 14)),
                    Hint("Load Game restores the lives you had when you saved, like Crash 2 and 3. Off: every load starts with 4 lives, as in the original."),
                    WithMargin(analogMovement, new Thickness(0, 0, 0, 14)),
                    Hint("The gamepad left stick steers Crash in any direction, not only the 8 of the D-pad. D-pad and keyboard are unchanged."),
                    WithMargin(classicBoxCounter, new Thickness(0, 0, 0, 14)),
                    Hint("Crash 2 style: a spinning crate and boxes broken / boxes needed at the top of the screen, in the game's own digits. It shows with the fruit and lives counters (hold Triangle)."),
                    WithMargin(classicBoxCounterOnBreak, new Thickness(0, 0, 0, 14)),
                    Hint("Also shows the classic box counter for a moment every time a box breaks. Off: only with the fruit and lives counters (Triangle), like Crash 2 and 3."),
                    WithMargin(boxCounter, new Thickness(0, 0, 0, 14)),
                    Hint("Always shows boxes broken / boxes needed for the gem in the corner during levels. Turns gray when a death loses the gem: Crash 1 forgets the boxes broken before the last checkpoint."),
                    WithMargin(gemHints, new Thickness(0, 0, 0, 14)),
                    Hint("On the map, a card shows what each level's gem needs: all boxes without dying, and which colored gem opens its gem path. In levels: a reminder at the start, which gem an inactive gem platform needs, and a notice when a death loses the gem."),
                    WithMargin(gemSparkle, new Thickness(0, 0, 0, 14)),
                    Hint("Gems glow and twinkle like the Crash 2 and 3 crystals: the gems at the level end and on the map get a soft colored glow and little stars; owned gem platforms only the stars."),
                    WithMargin(singleBoxDrop, new Thickness(0, 0, 0, 14)),
                    Hint("At the level end, after a run without deaths, only one box drops on Crash for the boxes you missed, like the Japanese version. The number still shows how many you missed. Off: one box per missed box, as in the original."),
                    WithMargin(newGemOnly, new Thickness(0, 0, 0, 14)),
                    Hint("When you earn a gem, the level end shows only the new gem and skips the parade of every gem you already have. The gem is still saved. Off: all your gems fly by first, as in the original."),
                    WithMargin(pityMask, new Thickness(0, 0, 0, 14)),
                    Hint("After 3 deaths in a row without reaching a new checkpoint, Crash respawns with an Aku Aku mask, and again after every later death there, like Crash 2 and 3. Not in boss fights or on the hog."),
                    WithMargin(introOnNewGame, new Thickness(0, 0, 0, 14)),
                    Hint("New Game plays the story cutscene before the map, like Crash 2 and 3. Start skips it. Off: the intro only plays when you wait on the title screen, as in the original."),
                    WithMargin(doubleWumpaCrate, new Thickness(0, 0, 0, 14)),
                    Hint("A wumpa crate gives 2 wumpa for each bounce instead of 1, like Crash 3. Off: 1 wumpa per bounce, as in the original."),
                    WithMargin(mapWrapAround, new Thickness(0, 0, 0, 14)),
                    Hint("On the island map, once the Cortex level is unlocked: push forward on the Cortex level to go to N. Sanity Beach, and back on N. Sanity Beach to go to the Cortex level. The map fades out and in. Off: both ends stop, as in the original."),
                    WithMargin(cortexPowerFirst, new Thickness(0, 0, 0, 14)),
                    Hint("On the third island, the first level (where Crash stands at the power plant) is Cortex Power and the second is Heavy Machinery, so the map and the level order match. Progress and gems stay with the map spot: turned off with only one of the two finished, the other one counts as finished."),
                    WithMargin(fixOversights, new Thickness(0, 0, 0, 14)),
                    Hint("Fixes small mistakes left in the original game: the river fish in Upstream and Up the Creek and Ripper Roo now show their shadow, and the night sky at the top of the Lights Out tower is no longer hidden by the level's darkness. Off: as in the original.", 8),
                },
            },
        ];
        var body = new Panel();
        foreach (var page in pages)
            body.Children.Add(page);

        void ShowTab(int index)
        {
            for (var i = 0; i < pages.Length; i++)
                pages[i].IsVisible = i == index;
            _settingsTab = index;
            (body.Parent as ScrollViewer)?.ScrollToHome();
        }
        tabs.SelectedIndexChanged += (_, _) => ShowTab(tabs.SelectedIndex);
        ShowTab(tabs.SelectedIndex);

        var save = Nav(new ThemeButton("Save", primary: true));
        save.Click += (_, _) =>
        {
            game.MasterVolume = Math.Clamp(vol.Value / 100f, 0f, 1f);
            game.Muted = muted.Checked;
            game.LowLatencyAudio = lowLatencyAudio.Checked;
            view.Fullscreen = fullscreen.Checked;
            view.Widescreen = widescreen.Checked;
            view.FrameRate = ComboValue(frameRate, 0);
            view.InterpolatedFps = interpolatedFps.Checked;
            view.InternalResolution = ComboValue(internalRes, 4);
            view.TextureFilter = ComboValue(texFilter, 0);
            view.TextureFilterStrength = strength.Value / 100f;
            view.Dedither = dedither.Checked;
            view.Dejitter = dejitter.Checked;
            view.ScaledDither = !hiResDither.Checked;
            view.CrtFilter = crtFilter.Checked;
            view.CrtCurvature = crtCurvature.Checked;
            view.AutoTune = autoTune.Checked;
            view.GraphicsApi = ComboValue(renderer, 0);
            view.SaveLives = saveLives.Checked;
            view.AnalogMovement = analogMovement.Checked;
            view.BoxCounter = boxCounter.Checked;
            view.ClassicBoxCounter = classicBoxCounter.Checked;
            view.ClassicBoxCounterOnBreak = classicBoxCounterOnBreak.Checked;
            view.GemHints = gemHints.Checked;
            view.GemSparkle = gemSparkle.Checked;
            view.SingleBoxDrop = singleBoxDrop.Checked;
            view.NewGemOnly = newGemOnly.Checked;
            view.PityMask = pityMask.Checked;
            view.IntroOnNewGame = introOnNewGame.Checked;
            view.DoubleWumpaCrate = doubleWumpaCrate.Checked;
            view.MapWrapAround = mapWrapAround.Checked;
            view.CortexPowerFirst = cortexPowerFirst.Checked;
            view.FixOriginalOversights = fixOversights.Checked;
            view.StartPauseMenu = startPauseMenu.Checked;
            ConfigManager.SaveGame();
            SaveView();
            CloseSheet();
        };
        var back = Nav(new ThemeButton("Back", primary: false));
        back.Click += (_, _) => CloseSheet();

        var card = SheetLayout(644, "Settings", body, ButtonRow(save, back), scroll: true, header: tabs);
        card.VerticalAlignment = VerticalAlignment.Stretch;
        card.Margin = new Thickness(0, 16);
        OpenSheet(card, nav);
    }

    void ShowCheat()
    {
        var lives = new ThemeCheck("Infinite Lives") { Checked = CheatConfig.InfiniteLives };
        var level = new ThemeCheck("Level Select") { Checked = CheatConfig.LevelSelect };
        var god = new ThemeCheck("God Mode") { Checked = CheatConfig.GodMode };
        var fly = new ThemeCheck("Fly  (D-pad/stick, Cross/R1 up, Triangle/L2 down)") { Checked = CheatConfig.Fly };

        var body = new StackPanel
        {
            Children =
            {
                Hint("Cheat toggles for NTSC-U. Applied while the game is running (also open in-game Developer Menu with the hotkey)."),
                WithMargin(lives, new Thickness(0, 0, 0, 10)),
                WithMargin(level, new Thickness(0, 0, 0, 10)),
                WithMargin(god, new Thickness(0, 0, 0, 10)),
                WithMargin(fly, new Thickness(0, 0, 0, 18)),
                Hint("99 Lives (map) and Instant Save Menu are one-shots available in the in-game Developer Menu.", 0),
            },
        };

        var save = new ThemeButton("Save", primary: true);
        save.Click += (_, _) =>
        {
            CheatConfig.InfiniteLives = lives.Checked;
            CheatConfig.LevelSelect = level.Checked;
            CheatConfig.GodMode = god.Checked;
            CheatConfig.Fly = fly.Checked;
            SaveView();
            CloseSheet();
        };
        var back = new ThemeButton("Back", primary: false);
        back.Click += (_, _) => CloseSheet();

        OpenSheet(SheetLayout(598, "Cheat", body, ButtonRow(save, back), scroll: false),
            [lives, level, god, fly, save, back]);
    }

    sealed record ModEntry(string Id, string Name, string Version, string Author, string Category);

    List<ModEntry> DiscoverModEntries()
    {
        try
        {
            return ModLoader.DiscoverInfos()
                .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .Select(m => new ModEntry(m.Id, string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name, m.Version,
                    m.Author, m.ResolvedCategory))
                .ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Launcher] mod discovery failed: {ex.Message}");
            return [];
        }
    }

    void ShowMods()
    {
        var game = ConfigManager.Game;
        var active = new HashSet<string>(game.ActiveMods ?? [], StringComparer.OrdinalIgnoreCase);
        // Same rule as the runtime: until Mods is saved once, nothing is enabled.
        var enabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var expanded = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // 3.0 (#131): Installed | Store | Create tabs; no Store tab when the store is turned off.
        var storeOn = RecompOne.Runtime.Modding.Store.ModStore.StoreEnabled;
        int[] pages = storeOn ? [ModsPageInstalled, ModsPageStore, ModsPageCreate] : [ModsPageInstalled, ModsPageCreate];
        var tabs = new SheetTabs(storeOn ? ["Installed", "Store", "Create"] : ["Installed", "Create"],
            Math.Max(0, Array.IndexOf(pages, _modsTab)));
        CreatePage? create = null;
        StorePage? store = null;
        HowToPage? howTo = null;
        var installedPage = new DockPanel();

        var list = new StackPanel { Margin = new Thickness(0, 0, 14, 8) };
        var scroll = new ScrollViewer
        {
            Content = list,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Margin = new Thickness(28, 0, 28, 0),
        };

        var openBtn = new ThemeButton("Open mods folder", primary: true, width: 200);
        openBtn.Click += (_, _) => OpenFolder(AppPaths.ModsDir);
        var save = new ThemeButton("Save", primary: true);
        save.Click += (_, _) =>
        {
            game.ModsConfigured = true;
            game.ActiveMods = enabled.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
            ConfigManager.SaveGame();
            CloseSheet();
        };
        var back = new ThemeButton("Back", primary: false);
        back.Click += (_, _) => CloseSheet();

        var listNav = new List<Control>();
        var howToButtons = new Dictionary<string, Control>(StringComparer.OrdinalIgnoreCase);
        var howToId = "";

        List<Control> AllNav()
        {
            var nav = new List<Control>();
            nav.Add(tabs);
            nav.AddRange(howTo is { Root.IsVisible: true } ? howTo.Nav : listNav);
            if (store != null) nav.AddRange(store.Nav);
            if (create != null) nav.AddRange(create.Nav);
            nav.AddRange([openBtn, save, back]);
            return nav;
        }

        void UpdateNav()
        {
            if (_sheetHost.IsVisible) SetNav(AllNav());
        }

        void OpenHowTo(ModEntry mod, string text)
        {
            howToId = mod.Id;
            installedPage.IsVisible = false;
            howTo!.Open(mod.Name, text);
        }

        void Rebuild(string? focusGroup)
        {
            // Re-read each time: a store install or "Enable now" changes the folder and settings.
            var entries = DiscoverModEntries();
            active = new HashSet<string>(game.ActiveMods ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
                if (!enabled.ContainsKey(e.Id))
                    enabled[e.Id] = game.ModsConfigured && active.Contains(e.Id);
            var groups = entries
                .GroupBy(e => e.Category, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => CategoryRank(g.Key.ToLowerInvariant()))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Key: g.Key.ToLowerInvariant(),
                    Title: CategoryTitle(g.Key.ToLowerInvariant()),
                    Entries: g.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList()))
                .ToList();
            foreach (var g in groups)
                expanded.TryAdd(g.Key, g.Key != "stub" || _modsStubExpanded);

            var readmes = RecompOne.Runtime.Modding.Store.ModDetails.Installed();
            howToButtons.Clear();
            list.Children.Clear();
            listNav.Clear();
            Control? focus = null;
            if (groups.Count == 0)
            {
                list.Children.Add(WithMargin(
                    BodyText(storeOn
                        ? "(no mods found — get one from the Store tab, or make your own in Create)"
                        : "(no mods found — open the folder and add one, or make your own in Create)", 16, 160),
                    new Thickness(10, 12, 10, 0)));
            }

            var tools = StoreUi.OpenableTools();
            foreach (var g in groups)
            {
                var open = expanded[g.Key];
                var header = new ModGroupHeader(g.Title, g.Entries.Count, open) { Margin = new Thickness(0, 0, 0, 10) };
                var key = g.Key;
                header.Toggled += (_, _) =>
                {
                    expanded[key] = !expanded[key];
                    if (key == "stub") _modsStubExpanded = expanded[key];
                    Rebuild(key);
                };
                list.Children.Add(header);
                listNav.Add(header);
                if (key == focusGroup) focus = header;

                if (!open)
                {
                    header.Margin = new Thickness(0, 0, 0, 24);
                    continue;
                }

                foreach (var mod in g.Entries)
                {
                    var label = string.IsNullOrWhiteSpace(mod.Version) ? mod.Name : $"{mod.Name}  v{mod.Version}";
                    if (!string.IsNullOrWhiteSpace(mod.Author))
                        label += $"  —  {mod.Author}";
                    var blocked = StoreUi.BlockedReason(mod.Id);
                    if (blocked != null) enabled[mod.Id] = false;
                    var check = new ThemeCheck(label) { Checked = enabled[mod.Id], IsEnabled = blocked == null };
                    var id = mod.Id;
                    check.CheckedChanged += (_, _) => enabled[id] = check.Checked;
                    if (blocked == null) listNav.Add(check);

                    // 3.0: where the mod came from, plus Update when the store has a newer version.
                    var source = StoreUi.SourceOf(mod.Id, mod.Author);
                    var right = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 12, 14, 0),
                    };
                    if (readmes.TryGetValue(mod.Id, out var readme))
                    {
                        var how = new ThemeButton(ModText.Title, primary: false, width: 120) { Height = 30, Margin = new Thickness(0, -4, 0, 0) };
                        how.Click += (_, _) => OpenHowTo(mod, readme);
                        right.Children.Add(how);
                        listNav.Add(how);
                        howToButtons[mod.Id] = how;
                    }
                    if (store != null && StoreUi.HasUpdate(mod.Id))
                    {
                        var upd = new ThemeButton("Update", primary: true, width: 96) { Height = 30, Margin = new Thickness(0, -4, 0, 0) };
                        upd.Click += (_, _) =>
                        {
                            tabs.SelectedIndex = Array.IndexOf(pages, ModsPageStore);
                            store.OpenById(id);
                        };
                        right.Children.Add(upd);
                        listNav.Add(upd);
                    }
                    if (tools.Contains(id))
                    {
                        var openTool = new ThemeButton("Open", primary: true, width: 96) { Height = 30, Margin = new Thickness(0, -4, 0, 0) };
                        openTool.Click += (_, _) => OpenTool(openTool, id);
                        right.Children.Add(openTool);
                        listNav.Add(openTool);
                    }
                    right.Children.Add(Badge(blocked != null ? "WITHDRAWN" : StoreUi.SourceLabel(source).ToUpperInvariant(),
                        blocked != null ? Color.FromRgb(150, 40, 20) : source == ModSource.Store ? Color.FromRgb(40, 70, 90) : Color.FromRgb(52, 40, 30)));

                    list.Children.Add(new Border
                    {
                        Background = Brush(Color.FromRgb(28, 18, 14)),
                        BorderBrush = Brush(55, 255, 180, 80),
                        BorderThickness = new Thickness(1),
                        Height = 64,
                        Margin = new Thickness(0, 0, 0, 14),
                        Child = new Panel
                        {
                            Children =
                            {
                                WithMargin(check, new Thickness(16, 6, Math.Max(230, 104 + 130 * (right.Children.Count - 1)), 0)),
                                WithMargin(new TextBlock
                                {
                                    Text = blocked != null ? $"{mod.Id}  ·  {blocked}" : mod.Id,
                                    FontSize = 12,
                                    Foreground = Brush(130, Sand),
                                    TextTrimming = TextTrimming.CharacterEllipsis,
                                }, new Thickness(50, 38, 16, 0)),
                                right,
                            },
                        },
                    });
                    check.VerticalAlignment = VerticalAlignment.Top;
                }
                list.Children[^1].Margin = new Thickness(0, 0, 0, 32);
            }

            UpdateNav();
            if (focus != null) FocusNav(focus);
        }

        var dock = new DockPanel();
        var title = SheetTitle("Mods");
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);
        tabs.Margin = new Thickness(28, -6, 28, 12);
        tabs.Width = 210 * pages.Length;
        tabs.HorizontalAlignment = HorizontalAlignment.Left;
        DockPanel.SetDock(tabs, Dock.Top);
        dock.Children.Add(tabs);
        var hint = Hint("Drop mods into the mods folder next to the program. Enable/disable here; restart the game to apply hooks. Asset packs can hot-reload in-game.", 14);
        hint.Margin = new Thickness(36, 0, 36, 14);
        DockPanel.SetDock(hint, Dock.Top);
        installedPage.Children.Add(hint);
        installedPage.Children.Add(scroll);
        var footer = new DockPanel
        {
            Margin = new Thickness(36, 14, 36, 22),
            Children = { openBtn, ButtonRow(save, back) },
        };
        DockPanel.SetDock(openBtn, Dock.Left);
        footer.Children[1].HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        var body = new Panel { Children = { installedPage } };
        dock.Children.Add(body);

        howTo = new HowToPage(UpdateNav, () =>
        {
            installedPage.IsVisible = _modsTab == ModsPageInstalled;
            UpdateNav();
            // Back on the button that opened it.
            if (installedPage.IsVisible && howToButtons.TryGetValue(howToId, out var button))
                Dispatcher.UIThread.Post(() => FocusNav(button), DispatcherPriority.Loaded);
        });
        body.Children.Add(howTo.Root);

        if (storeOn)
        {
            store = new StorePage(this, UpdateNav, () => Rebuild(null));
            body.Children.Add(store.Root);
        }

        create = new CreatePage(this, () => Rebuild(null));
        body.Children.Add(create.Root);

        void ShowModsTab(int index)
        {
            var page = pages[index];
            _modsTab = page;
            howTo.Close();
            installedPage.IsVisible = openBtn.IsVisible = save.IsVisible = page == ModsPageInstalled;
            if (store != null) store.Root.IsVisible = page == ModsPageStore;
            create.Root.IsVisible = page == ModsPageCreate;
            if (page == ModsPageStore) _ = store!.LoadAsync(refresh: false);
            if (page == ModsPageCreate) create.Open();
        }

        tabs.SelectedIndexChanged += (_, _) => ShowModsTab(tabs.SelectedIndex);
        ShowModsTab(tabs.SelectedIndex);
        Rebuild(null);

        var card = MakeCard(double.NaN, dock);
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        card.VerticalAlignment = VerticalAlignment.Stretch;
        card.Margin = new Thickness(10);
        OpenSheet(card, AllNav());
        _sheetBack = () => howTo.Close() || store is { Root.IsVisible: true } && store.Back();
        // Update badges on Installed: one quiet list fetch (cached by the backend).
        if (store != null) _ = store.LoadAsync(refresh: false);
    }

    static int CategoryRank(string key) => key switch
    {
        "gameplay" => 0,
        "assets" => 1,
        "installed" => 2,
        "stub" => 100,
        _ => 50,
    };

    static string CategoryTitle(string key) => key switch
    {
        "gameplay" => "Gameplay",
        "assets" => "Assets",
        "installed" => "Installed",
        "stub" => "Samples & stubs",
        _ => string.IsNullOrWhiteSpace(key) ? "Installed" : char.ToUpperInvariant(key[0]) + key[1..],
    };

    void ShowDiscError(DiscValidation v, string? clearedPrevious = null)
    {
        var fix = v.Fix;
        if (!string.IsNullOrWhiteSpace(clearedPrevious))
            fix += " Your previous disc selection was cleared so Start cannot silently use the old dump.";
        ShowErrorSheet(
            string.IsNullOrWhiteSpace(v.Title) ? "Disc problem" : v.Title,
            string.IsNullOrWhiteSpace(v.Problem) ? v.Message : v.Problem,
            fix,
            string.IsNullOrWhiteSpace(v.Focus) ? "other" : v.Focus,
            v.CuePath,
            v.BinPath);
    }

    /// <summary>Error card: what went wrong / how to fix it, with Select disc (or Open logs) and Close.</summary>
    void ShowErrorSheet(string title, string problem, string fix, string focus,
        string? cuePath = null, string? binPath = null, bool logsButton = false)
    {
        HidePrep();
        FocusLabels.TryGetValue(focus, out var focusLabel);
        focusLabel ??= FocusLabels["other"];

        var body = new StackPanel
        {
            Children =
            {
                new Border
                {
                    Background = Brush(40, 255, 138, 0),
                    Padding = new Thickness(10, 4),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 14),
                    Child = new TextBlock
                    {
                        Text = focusLabel,
                        FontSize = 13,
                        FontWeight = FontWeight.ExtraBold,
                        Foreground = Brush(Wumpa),
                    },
                },
                Section("What went wrong", problem),
                Section("How to fix it", fix),
            },
        };

        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(cuePath))
            paths.Add(Path.GetExtension(cuePath) + "  " + cuePath);
        if (!string.IsNullOrWhiteSpace(binPath))
            paths.Add(".bin  " + binPath);
        if (paths.Count > 0)
            body.Children.Add(BodyText(string.Join("\n", paths), 11, 180));

        ThemeButton primary;
        if (logsButton)
        {
            primary = new ThemeButton("Open logs", primary: true, width: 180);
            primary.Click += (_, _) => OpenFolder(AppPaths.LogsDir);
        }
        else
        {
            primary = new ThemeButton("Select disc", primary: true, width: 180);
            primary.Click += (_, _) =>
            {
                CloseSheet();
                _ = PickDiscAsync();
            };
        }
        var close = new ThemeButton("Close", primary: false);
        close.Click += (_, _) => CloseSheet();

        OpenSheet(SheetLayout(644, title, body, ButtonRow(primary, close), scroll: true), [primary, close]);
    }

    void ShowDesktopWarning()
    {
        var body = new StackPanel
        {
            Children =
            {
                Section("Why this matters",
                    "This launcher creates folders next to the program (save, game, logs, mods) and a settings file. On the Desktop that clutters your workspace."),
                Section("What to do",
                    "Move the program into its own folder (for example ~/Games/CrashBandicoot) and run it from there."),
                BodyText("Current folder  " + AppPaths.Root, 13, 180),
            },
        };
        var got = new ThemeButton("Got it", primary: true);
        got.Click += (_, _) => CloseSheet();
        OpenSheet(SheetLayout(644, "Running from the Desktop", body, ButtonRow(got), scroll: false), [got]);
    }

    void ShowBlockedMods(string text)
    {
        if (_sheetHost.IsVisible) return; // the Mods page shows it too
        ShowNotice(StoreUi.BlockedTitle, text, StoreUi.BlockedHelp);
    }

    /// <summary>Open button of a mod with its own window (IModTool). Off while the window comes up.</summary>
    async void OpenTool(ThemeButton button, string id)
    {
        button.Caption = "Opening…";
        button.IsEnabled = false;
        StoreUi.OpenTool(id, a => Dispatcher.UIThread.Post(a),
            text => ShowNotice(StoreUi.ToolFailedTitle, text, StoreUi.ToolFailedHelp));
        await Task.Delay(StoreUi.ToolStartMs);
        button.Caption = "Open";
        button.IsEnabled = true;
    }

    void ShowNotice(string title, string text, string help)
    {
        var body = new StackPanel
        {
            Children = { Section("What happened", text), Section("What to do", help) },
        };
        var got = new ThemeButton("Got it", primary: true);
        got.Click += (_, _) => CloseSheet();
        OpenSheet(SheetLayout(644, title, body, ButtonRow(got), scroll: true), [got]);
    }

    /// <summary>Persist ViewConfig (fullscreen, cheats, keys) without an ImGui layout, like LauncherHost.</summary>
    static void SaveView() =>
        ConfigManager.SaveView(Array.Empty<RecompOne.Runtime.Host.Window.IPanel>());
}
