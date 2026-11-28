using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Host.Cheats;

namespace CrashBandicoot.AndroidRuntime;

/// <summary>
/// Android counterpart of the desktop Start pause menu (<see cref="StartPauseMenu"/>):
/// Start opens it where retail Crash would pause, the game thread is held at the
/// frame clock while it is up, and it is driven by touch or pad (D-pad / stick
/// up-down, Cross picks, Circle or Start resumes, Select exits like the retail pause).
/// </summary>
sealed class AndroidPauseMenu : FrameLayout
{
    // Desktop pause card colors (CrashUi): green-to-night gradient, Wumpa border.
    static readonly Color CardTop = Color.Argb(235, 22, 51, 37);
    static readonly Color CardBottom = Color.Argb(235, 12, 22, 24);
    static readonly Color Wumpa = Color.Rgb(255, 138, 0);
    static readonly Color TitleFill = Color.Rgb(255, 176, 32);
    static readonly Color MarkRed = Color.Rgb(224, 24, 24);

    readonly Activity _activity;
    readonly Action _freeze;
    readonly Action _unfreeze;
    readonly Action _openDevMenu;
    readonly Action _returnToLauncher;
    readonly LinearLayout _list;
    readonly TextView _hint;
    readonly Typeface _titleFont;
    readonly Typeface _rowFont;
    readonly List<(PauseRowView view, Action pick, bool enabled)> _rows = new();
    int _selected;
    int _exitRow = -1;
    volatile bool _open;

    /// <summary>Open or opening; safe to read from the game thread.</summary>
    public bool IsOpen => _open;

    public AndroidPauseMenu(Activity activity, Action freeze, Action unfreeze, Action openDevMenu,
        Action returnToLauncher)
        : base(activity)
    {
        _activity = activity;
        _freeze = freeze;
        _unfreeze = unfreeze;
        _openDevMenu = openDevMenu;
        _returnToLauncher = returnToLauncher;
        _titleFont = Load("Fonts/Bungee-Regular.ttf", Typeface.DefaultBold!);
        _rowFont = Load("Fonts/Nunito-ExtraBold.ttf", Typeface.DefaultBold!);

        Visibility = ViewStates.Gone;
        Clickable = true;
        SetBackgroundColor(Color.Argb(140, 0, 0, 0));

        var card = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(18), Dp(10), Dp(18), Dp(8));
        var bg = new GradientDrawable(GradientDrawable.Orientation.TopBottom!, new int[] { CardTop.ToArgb(), CardBottom.ToArgb() });
        bg.SetStroke(Dp(1), Color.Argb(102, Wumpa.R, Wumpa.G, Wumpa.B));
        bg.SetCornerRadius(Dp(6));
        card.Background = bg;

        // Header like the desktop card: red kicker, then the orange title with a crate-brown shadow.
        var kicker = new TextView(activity) { Text = "CRASH RECOMPILED", TextSize = 11 };
        kicker.SetTypeface(_titleFont, TypefaceStyle.Normal);
        kicker.SetTextColor(MarkRed);
        kicker.SetShadowLayer(1f, 0f, Dp(1), Color.Argb(178, 0, 0, 0));
        kicker.SetIncludeFontPadding(false);
        card.AddView(kicker, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(4),
        });
        var title = new TextView(activity) { Text = "PAUSED", TextSize = 24 };
        title.SetTypeface(_titleFont, TypefaceStyle.Normal);
        title.SetTextColor(TitleFill);
        title.SetShadowLayer(Dp(2), 0f, Dp(2), Color.Rgb(58, 32, 8));
        title.SetIncludeFontPadding(false);
        card.AddView(title, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(2),
            BottomMargin = Dp(6),
        });

        // Rows scroll when the phone is short (landscape is ~360 dp tall).
        _list = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var scroll = new ScrollView(activity) { VerticalScrollBarEnabled = false };
        scroll.AddView(_list);
        card.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        _hint = new TextView(activity) { TextSize = 12, Gravity = GravityFlags.Center };
        _hint.SetTextColor(Color.Rgb(170, 170, 170));
        card.AddView(_hint, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(6),
        });

        var cardParams = new LayoutParams(Dp(340), ViewGroup.LayoutParams.WrapContent, GravityFlags.Center)
        {
            TopMargin = Dp(12),
            BottomMargin = Dp(12),
        };
        AddView(card, cardParams);
    }

    /// <summary>Open from the game thread (<see cref="StartPauseMenu.PlatformOpen"/>).</summary>
    public void RequestOpen()
    {
        if (_open) return;
        _open = true;
        _activity.RunOnUiThread(Show);
    }

    public void Open()
    {
        if (Visibility == ViewStates.Visible) return;
        _open = true;
        Show();
    }

    void Show()
    {
        RecompOne.Runtime.Hardware.Controller.SetVirtualPadState(0);
        Build();
        Visibility = ViewStates.Visible;
        BringToFront();
        _freeze();
    }

    public void Close()
    {
        if (Visibility != ViewStates.Visible) return;
        Visibility = ViewStates.Gone;
        _open = false;
        RecompOne.Runtime.Hardware.Controller.SetVirtualPadState(0);
        _unfreeze();
    }

    void Build()
    {
        _rows.Clear();
        _list.RemoveAllViews();
        bool mapPause = StartPauseMenu.MapPauseAllowed();
        bool canExit = mapPause || !CheatManager.IsOnTitleMenuMap();
        int slot = SaveStates.Slot;
        bool canLoad = SaveStates.GetInfo(slot) is { Compatible: true };

        // Same rows and order as the desktop pause card; Developer Menu holds the settings here.
        Row(PauseRowView.Icon.Resume, "Resume", Close);
        Row(PauseRowView.Icon.SaveState, "Save State",
            () => { SaveStates.RequestSave(slot); Close(); Toast($"Saving slot {slot}…"); }, tag: $"Slot {slot}");
        Row(PauseRowView.Icon.LoadState, "Load State",
            () => { SaveStates.RequestLoad(slot); Close(); }, canLoad, tag: $"Slot {slot}");
        Row(PauseRowView.Icon.Settings, "Developer Menu", () => { Close(); _openDevMenu(); });
        _exitRow = _rows.Count;
        Row(PauseRowView.Icon.Map, mapPause ? "Exit to Title" : "Exit to Map", () =>
        {
            Close();
            // Native Crash 1 path: Start (pause) then Select.
            ExitToMapInjector.Begin();
        }, canExit);
        Row(PauseRowView.Icon.Leave, "Return to Launcher", _returnToLauncher);

        _hint.Text = "Cross choose · Circle/Start resume · Select " + (mapPause ? "title" : "map");
        _selected = 0;
        Highlight();
    }

    void Row(PauseRowView.Icon icon, string label, Action pick, bool enabled = true, string? tag = null)
    {
        var row = new PauseRowView(_activity, icon, label, tag, _titleFont, _rowFont) { Enabled = enabled };
        int index = _rows.Count;
        row.Click += (_, _) =>
        {
            if (!enabled) return;
            _selected = index;
            Highlight();
            pick();
        };
        _rows.Add((row, pick, enabled));
        _list.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(40))
        {
            TopMargin = Dp(2),
        });
    }

    void Highlight()
    {
        for (int i = 0; i < _rows.Count; i++)
            _rows[i].view.Hot = i == _selected && _rows[i].enabled;
    }

    /// <summary>Pad buttons while the menu is open (UI thread). True = handled.</summary>
    public bool HandlePadKey(Keycode key)
    {
        switch (key)
        {
            case Keycode.DpadUp: Move(-1); return true;
            case Keycode.DpadDown: Move(1); return true;
            case Keycode.ButtonA:
            case Keycode.DpadCenter:
                var row = _rows[_selected];
                if (row.enabled) row.pick();
                return true;
            case Keycode.ButtonB:
            case Keycode.ButtonStart:
            case Keycode.Back:
                Close();
                return true;
            case Keycode.ButtonSelect:
                if (_exitRow >= 0 && _exitRow < _rows.Count && _rows[_exitRow].enabled) _rows[_exitRow].pick();
                return true;
        }
        return true; // everything else stays out of the frozen game
    }

    /// <summary>Stick / hat up-down edge (−1 up, +1 down).</summary>
    public void HandlePadDirection(int delta) => Move(delta);

    void Move(int delta)
    {
        if (_rows.Count == 0) return;
        int next = _selected;
        for (int i = 0; i < _rows.Count; i++)
        {
            next = (next + delta + _rows.Count) % _rows.Count;
            if (_rows[next].enabled) break;
        }
        _selected = next;
        Highlight();
    }

    void Toast(string text) =>
        Android.Widget.Toast.MakeText(_activity, text, ToastLength.Short)?.Show();

    Typeface Load(string asset, Typeface fallback)
    {
        try { return Typeface.CreateFromAsset(_activity.Assets, asset) ?? fallback; }
        catch { return fallback; }
    }

    int Dp(int value) => (int)(value * (_activity.Resources?.DisplayMetrics?.Density ?? 1f) + 0.5f);
}
