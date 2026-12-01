using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using RecompOne.Runtime.Config;

namespace CrashBandicoot.AndroidRuntime;

/// <summary>Android counterpart of the desktop launcher's Settings sheet.</summary>
static class SettingsDialog
{
    static readonly Color Night = Color.Rgb(6, 16, 24);
    static readonly Color Card = Color.Rgb(11, 35, 27);
    static readonly Color Wumpa = Color.Rgb(255, 138, 0);
    static readonly Color Sand = Color.Rgb(244, 228, 188);
    static readonly Color Muted = Color.Rgb(177, 188, 188);

    static readonly int[] ResolutionValues = [1, 2, 4, 8];
    static readonly string[] ResolutionLabels = ["Native (1x)", "2x", "4x", "8x (4K)"];
    static readonly string[] FilterLabels = ["Off", "Bilinear", "Sharp bilinear", "Soft smooth"];

    public static void Show(Activity activity, Action? settingsApplied = null, Action? gpuLabRequested = null)
    {
        var game = ConfigManager.Game;
        var view = ConfigManager.View;
        var displayFont = LoadTypeface(activity, "Fonts/Bungee-Regular.ttf", Typeface.DefaultBold!);
        var bodyFont = LoadTypeface(activity, "Fonts/Nunito-SemiBold.ttf", Typeface.Default!);
        var bodyBold = LoadTypeface(activity, "Fonts/Nunito-ExtraBold.ttf", Typeface.DefaultBold!);

        var dialog = new Dialog(activity);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        dialog.SetCanceledOnTouchOutside(false);

        var root = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(activity, 22), Dp(activity, 15), Dp(activity, 22), Dp(activity, 15));
        root.Background = RoundedBackground(Card, Color.Argb(170, 255, 176, 32),
            Dp(activity, 1), Dp(activity, 3));

        var card = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        card.AddView(Text(activity, "SETTINGS", 19, Wumpa, displayFont));
        card.AddView(Text(activity,
            "The same options as the Windows launcher, saved in the Android runtime profile.",
            10.5f, Muted, bodyFont), Margin(activity, top: 5, bottom: 8));

        var volume = AddSlider(activity, card, "Master volume", 0, 100,
            (int)MathF.Round(game.MasterVolume * 100f), bodyFont, bodyBold);
        card.AddView(Hint(activity,
            "Applied when the game session starts and stays saved in the Android profile.", bodyFont));

        var muted = AddSwitch(activity, card, "Muted", game.Muted, bodyBold);
        var fullscreen = AddSwitch(activity, card, "Fullscreen", view.Fullscreen, bodyBold);
        card.AddView(Hint(activity,
            "Hides the status and navigation bars completely during gameplay.", bodyFont));

        var widescreen = AddSwitch(activity, card, "Native widescreen (16:9)", view.Widescreen, bodyBold);
        card.AddView(Hint(activity,
            "Native 16:9 gameplay with a wider view. Crates and other objects stay visible in the extra view. Menus, map, and cutscenes stay 4:3.", bodyFont));

        var frameRate = AddChoice(activity, card, "Frame rate",
            ViewConfig.FrameRateLabels, ViewConfig.FrameRateToIndex(view.FrameRate), bodyFont, bodyBold);
        card.AddView(Hint(activity,
            "Gameplay levels only — menus stay at 60 present / 30 game. Original and 60 dt both show ~60 fps; 60 dt has unique frames. 120/240 need a high-refresh phone. PAL speed: original game at 25 FPS, 17% slower, like a 50 Hz PAL TV.",
            bodyFont));

        var resolution = AddChoice(activity, card, "Internal resolution",
            ResolutionLabels, IndexOf(ResolutionValues, view.InternalResolution), bodyFont, bodyBold);
        card.AddView(Hint(activity,
            "Applies on the next game start. Use 8x on 4K displays.", bodyFont));

        var autoTune = AddSwitch(activity, card, "Automatic graphics setup", view.AutoTune, bodyBold);
        card.AddView(Hint(activity,
            "Measures the first minutes of play and picks widescreen, frame rate and resolution for this phone. Turns itself off when you change one of those.",
            bodyFont));

        var vulkanRenderer = AddSwitch(activity, card, "Vulkan renderer", view.VulkanRenderer, bodyBold);
        card.AddView(Hint(activity,
            "Draws the game with Vulkan instead of OpenGL ES: less driver work per frame and no shader stutter after the first run. Helps most on phones with weak OpenGL ES drivers. Applies on the next game start. If the phone cannot run it, the game falls back to OpenGL ES.",
            bodyFont));

        var filter = AddChoice(activity, card, "Texture filter",
            FilterLabels, Math.Clamp(view.TextureFilter, 0, FilterLabels.Length - 1), bodyFont, bodyBold);
        var filterStrength = AddSlider(activity, card, "Filter strength", 0, 100,
            (int)MathF.Round(view.TextureFilterStrength * 100f), bodyFont, bodyBold);

        void SyncFilterStrength()
        {
            var active = filter.SelectedItemPosition > 0;
            filterStrength.Enabled = active;
            filterStrength.Alpha = active ? 1f : 0.38f;
        }
        filter.ItemSelected += (_, _) => SyncFilterStrength();
        SyncFilterStrength();

        var dedither = AddSwitch(activity, card, "Dedither", view.Dedither, bodyBold);
        var dejitter = AddSwitch(activity, card, "Dejitter", view.Dejitter, bodyBold);
        card.AddView(Hint(activity,
            "Texture filters auto-off on menus and cutscenes. Dedither and dejitter apply everywhere.",
            bodyFont));

        var hiResDither = AddSwitch(activity, card, "High-res dither", !view.ScaledDither, bodyBold);
        card.AddView(Hint(activity,
            "Finer dither dots above 1x internal resolution. Off: dots keep the PS1 pixel size, like the original. No effect with Dedither.",
            bodyFont));

        var crtFilter = AddSwitch(activity, card, "CRT filter (MattiasCRT)", view.CrtFilter, bodyBold);
        card.AddView(Hint(activity,
            "Curved CRT TV look by Mattias Gustavsson: scanlines, glow, and a shadow mask.",
            bodyFont));

        var crtCurvature = AddSwitch(activity, card, "CRT screen curvature", view.CrtCurvature, bodyBold);
        card.AddView(Hint(activity,
            "Off: the CRT filter draws a flat picture, same scanlines and glow.",
            bodyFont));

        var saveLives = AddSwitch(activity, card, "Save lives to memory card", view.SaveLives, bodyBold);
        card.AddView(Hint(activity,
            "Load Game restores the lives you had when you saved, like Crash 2 and 3. Off: every load starts with 4 lives, as in the original.",
            bodyFont));

        var analogMovement = AddSwitch(activity, card, "Analog movement (left stick)", view.AnalogMovement, bodyBold);
        card.AddView(Hint(activity,
            "A gamepad left stick steers Crash in any direction, not only the 8 of the D-pad. Touch controls and D-pad are unchanged.",
            bodyFont));

        var classicBoxCounter = AddSwitch(activity, card, "Classic box counter", view.ClassicBoxCounter, bodyBold);
        card.AddView(Hint(activity,
            "Crash 2 style: a spinning crate and boxes broken / boxes needed at the top of the screen, in the game's own digits. It shows with the fruit and lives counters.",
            bodyFont));

        var classicBoxCounterOnBreak = AddSwitch(activity, card, "Show box counter when a box breaks", view.ClassicBoxCounterOnBreak, bodyBold);
        card.AddView(Hint(activity,
            "Also shows the classic box counter for a moment every time a box breaks. Off: only with the fruit and lives counters (Triangle), like Crash 2 and 3.",
            bodyFont));

        var boxCounter = AddSwitch(activity, card, "Corner box counter", view.BoxCounter, bodyBold);
        card.AddView(Hint(activity,
            "Always shows boxes broken / boxes needed for the gem in the corner during levels. Turns gray when a death loses the gem: Crash 1 forgets the boxes broken before the last checkpoint.",
            bodyFont));

        var gemHints = AddSwitch(activity, card, "Gem hints", view.GemHints, bodyBold);
        card.AddView(Hint(activity,
            "On the map, a card shows what each level's gem needs: all boxes without dying, and which colored gem opens its gem path. In levels: a reminder at the start, which gem an inactive gem platform needs, and a notice when a death loses the gem.",
            bodyFont));

        var gemSparkle = AddSwitch(activity, card, "Gem sparkle", view.GemSparkle, bodyBold);
        card.AddView(Hint(activity,
            "Gems glow and twinkle like the Crash 2 and 3 crystals: the gems at the level end and on the map get a soft colored glow and little stars; owned gem platforms only the stars.",
            bodyFont));

        var singleBoxDrop = AddSwitch(activity, card, "Japanese box drop (one box)", view.SingleBoxDrop, bodyBold);
        card.AddView(Hint(activity,
            "At the level end, after a run without deaths, only one box drops on Crash for the boxes you missed, like the Japanese version. The number still shows how many you missed. Off: one box per missed box, as in the original.",
            bodyFont));

        var newGemOnly = AddSwitch(activity, card, "New gem only", view.NewGemOnly, bodyBold);
        card.AddView(Hint(activity,
            "When you earn a gem, the level end shows only the new gem and skips the parade of every gem you already have. The gem is still saved. Off: all your gems fly by first, as in the original.",
            bodyFont));

        var pityMask = AddSwitch(activity, card, "Pity mask", view.PityMask, bodyBold);
        card.AddView(Hint(activity,
            "After 3 deaths in a row without reaching a new checkpoint, Crash respawns with an Aku Aku mask, and again after every later death there, like Crash 2 and 3. Not in boss fights or on the hog.",
            bodyFont));

        var introOnNewGame = AddSwitch(activity, card, "Story intro on New Game", view.IntroOnNewGame, bodyBold);
        card.AddView(Hint(activity,
            "New Game plays the story cutscene before the map, like Crash 2 and 3. Start skips it. Off: the intro only plays when you wait on the title screen, as in the original.",
            bodyFont));

        var doubleWumpaCrate = AddSwitch(activity, card, "Double wumpa crate", view.DoubleWumpaCrate, bodyBold);
        card.AddView(Hint(activity,
            "A wumpa crate gives 2 wumpa for each bounce instead of 1, like Crash 3. Off: 1 wumpa per bounce, as in the original.",
            bodyFont));

        var mapWrapAround = AddSwitch(activity, card, "Island map wrap-around", view.MapWrapAround, bodyBold);
        card.AddView(Hint(activity,
            "On the island map, once the Cortex level is unlocked: push forward on the Cortex level to go to N. Sanity Beach, and back on N. Sanity Beach to go to the Cortex level. The map fades out and in. Off: both ends stop, as in the original.",
            bodyFont));

        var cortexPowerFirst = AddSwitch(activity, card, "Cortex Power before Heavy Machinery", view.CortexPowerFirst, bodyBold);
        card.AddView(Hint(activity,
            "On the third island, the first level (where Crash stands at the power plant) is Cortex Power and the second is Heavy Machinery, so the map and the level order match. Progress and gems stay with the map spot: turned off with only one of the two finished, the other one counts as finished.",
            bodyFont));

        var fixOversights = AddSwitch(activity, card, "Fix original oversights", view.FixOriginalOversights, bodyBold);
        card.AddView(Hint(activity,
            "Fixes small mistakes left in the original game: the river fish in Upstream and Up the Creek and Ripper Roo now show their shadow, and the night sky at the top of the Lights Out tower is no longer hidden by the level's darkness. Off: as in the original.",
            bodyFont));

        if (gpuLabRequested != null)
        {
            card.AddView(Hint(activity, "Diagnostics", bodyBold), Margin(activity, top: 10, bottom: 2));
            var gpuLab = Button(activity, "GPU LAB", bodyBold, primary: false);
            gpuLab.Click += (_, _) =>
            {
                dialog.Dismiss();
                gpuLabRequested();
            };
            card.AddView(gpuLab, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, Dp(activity, 40))
            {
                TopMargin = Dp(activity, 4),
                BottomMargin = Dp(activity, 2),
            });
            card.AddView(Hint(activity,
                "OpenGL ES driver test and synthetic benchmark. Does not use the disc. The JSON report also records the last game session, with Vulkan or OpenGL ES.", bodyFont));
        }

        var scroll = new ScrollView(activity)
        {
            FillViewport = true,
            VerticalScrollBarEnabled = true,
        };
        scroll.AddView(card);
        root.AddView(scroll, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, 0, 1f));

        var actions = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        actions.SetGravity(GravityFlags.Center);
        var save = Button(activity, "SAVE", bodyBold, primary: true);
        var back = Button(activity, "BACK", bodyBold, primary: false);
        actions.AddView(save, WeightedButtonLayout(activity));
        actions.AddView(back, WeightedButtonLayout(activity));
        root.AddView(actions, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(activity, 40))
        {
            TopMargin = Dp(activity, 7),
        });

        save.Click += (_, _) =>
        {
            game.MasterVolume = volume.Progress / 100f;
            game.Muted = muted.Checked;
            view.Fullscreen = fullscreen.Checked;
            view.Widescreen = widescreen.Checked;
            view.FrameRate = ViewConfig.FrameRateOptionValues[Math.Clamp(
                frameRate.SelectedItemPosition, 0, ViewConfig.FrameRateOptionValues.Length - 1)];
            view.InternalResolution = ResolutionValues[Math.Clamp(
                resolution.SelectedItemPosition, 0, ResolutionValues.Length - 1)];
            view.TextureFilter = Math.Clamp(filter.SelectedItemPosition, 0, FilterLabels.Length - 1);
            view.TextureFilterStrength = filterStrength.Progress / 100f;
            view.Dedither = dedither.Checked;
            view.ScaledDither = !hiResDither.Checked;
            view.Dejitter = dejitter.Checked;
            view.CrtFilter = crtFilter.Checked;
            view.CrtCurvature = crtCurvature.Checked;
            view.VulkanRenderer = vulkanRenderer.Checked;
            view.AutoTune = autoTune.Checked;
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

            ConfigManager.SaveGame();
            ConfigManager.SaveView(Array.Empty<RecompOne.Runtime.Host.Window.IPanel>());
            settingsApplied?.Invoke();
            dialog.Dismiss();
        };
        back.Click += (_, _) => dialog.Dismiss();

        dialog.SetContentView(root);
        dialog.DismissEvent += (_, _) => dialog.Dispose();
        AndroidGamepad.BindDialog(dialog);
        dialog.Show();
        ConfigureWindow(dialog, activity, 0.76f,
            (int)((activity.Resources?.DisplayMetrics?.HeightPixels ?? 900) * 0.89f), 0.78f);
    }

    static Switch AddSwitch(Activity activity, LinearLayout parent, string label, bool value, Typeface font)
    {
        var toggle = new Switch(activity)
        {
            Text = label,
            TextSize = 12,
            Checked = value,
        };
        toggle.SetTypeface(font, TypefaceStyle.Normal);
        toggle.SetTextColor(Sand);
        parent.AddView(toggle, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(activity, 34)));
        return toggle;
    }

    static SeekBar AddSlider(Activity activity, LinearLayout parent, string name,
        int minimum, int maximum, int current, Typeface bodyFont, Typeface bodyBold)
    {
        var header = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        var label = Text(activity, name, 12, Sand, bodyBold);
        var value = Text(activity, $"{current}%", 11, Muted, bodyFont);
        value.Gravity = GravityFlags.Right | GravityFlags.CenterVertical;
        header.AddView(label, new LinearLayout.LayoutParams(0,
            ViewGroup.LayoutParams.WrapContent, 1f));
        header.AddView(value, new LinearLayout.LayoutParams(Dp(activity, 62),
            ViewGroup.LayoutParams.WrapContent));
        parent.AddView(header, Margin(activity, top: 3));

        var slider = new SeekBar(activity)
        {
            Max = maximum - minimum,
            Progress = Math.Clamp(current - minimum, 0, maximum - minimum),
        };
        slider.ProgressChanged += (_, e) => value.Text = $"{minimum + e.Progress}%";
        parent.AddView(slider, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(activity, 29)));
        return slider;
    }

    static Spinner AddChoice(Activity activity, LinearLayout parent, string name,
        string[] choices, int selected, Typeface bodyFont, Typeface bodyBold)
    {
        var row = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.AddView(Text(activity, name, 12, Sand, bodyBold), new LinearLayout.LayoutParams(
            0, ViewGroup.LayoutParams.WrapContent, 1f));

        var spinner = new Spinner(activity, SpinnerMode.Dropdown);
        var adapter = new ArrayAdapter<string>(activity,
            Android.Resource.Layout.SimpleSpinnerItem, choices);
        adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        spinner.Adapter = adapter;
        spinner.SetSelection(Math.Clamp(selected, 0, choices.Length - 1));
        row.AddView(spinner, new LinearLayout.LayoutParams(Dp(activity, 190), Dp(activity, 42)));
        parent.AddView(row);
        return spinner;
    }

    static TextView Hint(Activity activity, string value, Typeface font)
    {
        var hint = Text(activity, value, 9.5f, Muted, font);
        hint.SetLineSpacing(0, 1.05f);
        return hint;
    }

    static TextView Text(Activity activity, string value, float size, Color color, Typeface font)
    {
        var text = new TextView(activity)
        {
            Text = value,
            TextSize = size,
            Gravity = GravityFlags.Left | GravityFlags.CenterVertical,
        };
        text.SetTypeface(font, TypefaceStyle.Normal);
        text.SetTextColor(color);
        text.SetIncludeFontPadding(false);
        return text;
    }

    static Button Button(Activity activity, string value, Typeface font, bool primary)
    {
        var button = new Button(activity)
        {
            Text = value,
            TextSize = 10,
            Gravity = GravityFlags.Center,
            StateListAnimator = null,
        };
        button.SetTypeface(font, TypefaceStyle.Normal);
        button.SetTextColor(primary ? Night : Sand);
        button.SetMinHeight(0);
        button.SetMinWidth(0);
        button.Background = RoundedBackground(
            primary ? Wumpa : Color.Rgb(31, 19, 13),
            Color.Argb(210, 255, 176, 32), Dp(activity, 1), Dp(activity, 2));
        return button;
    }

    static LinearLayout.LayoutParams WeightedButtonLayout(Activity activity) =>
        new(0, ViewGroup.LayoutParams.MatchParent, 1f)
        {
            LeftMargin = Dp(activity, 4),
            RightMargin = Dp(activity, 4),
        };

    static LinearLayout.LayoutParams Margin(Activity activity, int top = 0, int bottom = 0) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(activity, top),
            BottomMargin = Dp(activity, bottom),
        };

    static void ConfigureWindow(Dialog dialog, Activity activity, float widthFraction, int height, float dim)
    {
        if (dialog.Window == null) return;
        dialog.Window.SetBackgroundDrawable(new ColorDrawable(Color.Transparent));
        dialog.Window.AddFlags(WindowManagerFlags.DimBehind);
        dialog.Window.SetDimAmount(dim);
        var displayWidth = activity.Resources?.DisplayMetrics?.WidthPixels ?? 1200;
        dialog.Window.SetLayout((int)(displayWidth * widthFraction), height);
        dialog.Window.SetGravity(GravityFlags.Center);
    }

    static GradientDrawable RoundedBackground(Color fill, Color stroke, int strokeWidth, float radius)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(fill);
        drawable.SetCornerRadius(radius);
        drawable.SetStroke(strokeWidth, stroke);
        return drawable;
    }

    static int IndexOf(int[] values, int value)
    {
        var index = Array.IndexOf(values, value);
        return index < 0 ? 0 : index;
    }

    static int Dp(Activity activity, float value) =>
        (int)(value * (activity.Resources?.DisplayMetrics?.Density ?? 1f) + 0.5f);

    static Typeface LoadTypeface(Activity activity, string assetPath, Typeface fallback)
    {
        try { return Typeface.CreateFromAsset(activity.Assets, assetPath) ?? fallback; }
        catch { return fallback; }
    }
}
