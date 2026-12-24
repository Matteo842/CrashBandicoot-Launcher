using ColorStateList = Android.Content.Res.ColorStateList;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.AndroidRuntime;

// Mods dialog → Store tab (#131, 3.0), same flow as the desktop launchers: browse, search,
// category, details, install/update/uninstall with progress + cancel, one-time notice,
// "Enable now". Rows and buttons are focusable views, so the d-pad / TV remote walks them;
// Back / Circle goes back one level before closing the dialog. No icons on Android (cost).
static partial class ModsDialog
{
    sealed partial class Controller
    {
        enum StoreMode { List, Details, Notice, ConfirmRemove }

        LinearLayout? _storeBody;
        LinearLayout? _storeTop;
        EditText? _search;
        Button? _categoryBtn;
        Button? _refreshBtn;
        IReadOnlyList<string> _categories = StoreUi.CategoryKeys;
        int _category;
        IReadOnlyList<StoreItem>? _items;
        string? _listError;
        bool _loading;
        StoreMode _mode = StoreMode.List;
        StoreItem? _selected;
        StoreJob? _job;
        ProgressBar? _bar;
        TextView? _barText;
        string? _message;
        bool _messageIsError;
        string? _offerEnableId;
        readonly Handler _ui = new(Looper.MainLooper!);
        bool _dismissed;

        View BuildStorePage()
        {
            var page = new LinearLayout(_activity) { Orientation = Orientation.Vertical };

            _storeTop = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
            _storeTop.SetGravity(GravityFlags.CenterVertical);
            _search = new EditText(_activity)
            {
                Hint = "Search mods",
                TextSize = 12,
                ImeOptions = ImeAction.Done,
            };
            _search.SetSingleLine(true);
            _search.SetTextColor(Sand);
            _search.SetHintTextColor(Muted);
            _search.SetTypeface(_bodyFont, TypefaceStyle.Normal);
            _search.SetPadding(Dp(10), 0, Dp(10), 0);
            _search.Background = Focusable(Color.Rgb(30, 20, 12));
            _search.TextChanged += (_, _) => { if (_mode == StoreMode.List) RebuildStore(); };
            _storeTop.AddView(_search, new LinearLayout.LayoutParams(0, Dp(36), 1f));

            _categoryBtn = Button("ALL", primary: false);
            _categoryBtn.Click += (_, _) =>
            {
                _category = (_category + 1) % _categories.Count;
                RebuildStore();
            };
            _storeTop.AddView(_categoryBtn, new LinearLayout.LayoutParams(Dp(150), Dp(36)) { LeftMargin = Dp(8) });

            _refreshBtn = Button("REFRESH", primary: false);
            _refreshBtn.Click += (_, _) => LoadStore(refresh: true);
            _storeTop.AddView(_refreshBtn, new LinearLayout.LayoutParams(Dp(96), Dp(36)) { LeftMargin = Dp(8) });
            page.AddView(_storeTop, Margin(bottom: 8));

            var scroll = new ScrollView(_activity) { FillViewport = true };
            _storeBody = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
            scroll.AddView(_storeBody);
            page.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
            RebuildStore();
            return page;
        }

        /// <summary>Back / Circle: notice or details → list. False when already on the list.</summary>
        bool StoreBack()
        {
            if (!_storeShown) return false;
            switch (_mode)
            {
                case StoreMode.Notice:
                case StoreMode.ConfirmRemove:
                    _mode = StoreMode.Details;
                    RebuildStore(focusPrimary: true);
                    return true;
                case StoreMode.Details:
                    _mode = StoreMode.List;
                    RebuildStore(focusId: _selected?.Entry.Id);
                    return true;
                default:
                    return false;
            }
        }

        void LoadStore(bool refresh)
        {
            if (_loading) return;
            _loading = true;
            if (_refreshBtn != null) _refreshBtn.Enabled = false;
            _ = Task.Run(async () =>
            {
                StoreResult<IReadOnlyList<StoreItem>> r;
                try { r = await ModStore.ListAsync(refresh, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { r = new(null, ex.Message); }
                _activity.RunOnUiThread(() =>
                {
                    _loading = false;
                    if (_dismissed) return;
                    if (_refreshBtn != null) _refreshBtn.Enabled = true;
                    if (r.Error != null || r.Value == null)
                    {
                        _listError = r.Error ?? "The store did not answer.";
                    }
                    else
                    {
                        _listError = null;
                        var keep = _categories.ElementAtOrDefault(_category) ?? "all";
                        _items = r.Value;
                        StoreUi.Remember(_items);
                        _categories = StoreUi.Categories(_items);
                        _category = Math.Max(0, _categories.ToList().IndexOf(keep));
                        RebuildList();
                    }
                    if (_selected != null)
                        _selected = _items?.FirstOrDefault(i => i.Entry.Id == _selected.Entry.Id) ?? _selected;
                    RebuildStore();
                });
            });
        }

        void OpenStoreDetails(string id)
        {
            var item = StoreUi.Find(id) ?? _items?.FirstOrDefault(i => i.Entry.Id == id);
            if (item == null) return;
            ShowTab(store: true);
            _selected = item;
            _mode = StoreMode.Details;
            _message = null;
            _offerEnableId = null;
            RebuildStore(focusPrimary: true);
        }

        void RebuildStore(bool focusPrimary = false, string? focusId = null)
        {
            if (_storeBody == null || _storeTop == null) return;
            var hadFocus = _storeBody.HasFocus;
            _storeBody.RemoveAllViews();
            _bar = null;
            _barText = null;
            _storeTop.Visibility = _mode == StoreMode.List ? ViewStates.Visible : ViewStates.Gone;
            if (_categoryBtn != null)
                _categoryBtn.Text = StoreUi.CategoryTitle(_categories.ElementAtOrDefault(_category) ?? "all").ToUpperInvariant();

            View? focus = null;
            View? primary = null;
            if (_mode == StoreMode.List) focus = BuildStoreList(focusId);
            else primary = BuildStoreDetails();

            var target = focus ?? ((focusPrimary || hadFocus) ? primary ?? FirstFocusable(_storeBody) : null);
            target?.Post(() => target.RequestFocus());
        }

        View? BuildStoreList(string? focusId)
        {
            var body = _storeBody!;
            if (_items == null)
            {
                if (_listError != null)
                {
                    body.AddView(Text("You are offline or the store is unreachable.\n" + _listError, 12, Muted, _bodyFont),
                        Margin(top: 16, bottom: 10));
                    var retry = Button("TRY AGAIN", primary: true);
                    retry.Click += (_, _) => LoadStore(refresh: true);
                    body.AddView(retry, new LinearLayout.LayoutParams(Dp(140), Dp(38)));
                    return null;
                }
                body.AddView(Text("Loading the store…", 12, Muted, _bodyFont), Margin(top: 16));
                return null;
            }
            if (_listError != null)
                body.AddView(Text("Showing the last list: " + _listError, 10, Color.Rgb(255, 59, 59), _bodyFont), Margin(bottom: 6));

            var shown = StoreUi.Filter(_items, _search?.Text, _categories.ElementAtOrDefault(_category));
            if (shown.Count == 0)
                body.AddView(Text(_items.Count == 0 ? "The store has no mods yet." : "No mods match the search.", 12, Muted, _bodyFont),
                    Margin(top: 12));

            View? focus = null;
            foreach (var item in shown)
            {
                var row = StoreRow(item);
                body.AddView(row, Margin(top: 4, bottom: 4));
                if (item.Entry.Id == focusId) focus = row;
            }
            return focus;
        }

        LinearLayout StoreRow(StoreItem item)
        {
            var e = item.Entry;
            var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
            row.Background = Focusable(Row);

            var tile = Text(e.Name.Length > 0 ? e.Name[..1].ToUpperInvariant() : "?", 16, Wumpa, _displayFont);
            tile.Gravity = GravityFlags.Center;
            tile.Background = RoundedBackground(Color.Rgb(70, 40, 14), Color.Transparent, 0, Dp(2));
            row.AddView(tile, new LinearLayout.LayoutParams(Dp(40), Dp(40)) { RightMargin = Dp(10) });

            var col = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
            var name = Text(e.Name, 13, item.State == InstallState.Incompatible ? Muted : Sand, _bodyBold);
            name.SetSingleLine(true);
            name.Ellipsize = TextUtils.TruncateAt.End;
            col.AddView(name);
            var sub = Text($"{e.Author}  ·  v{e.Version}  ·  {StoreUi.FormatSize(e.SizeBytes)}  ·  {StoreUi.CategoryTitle(e.Category)}",
                10, Muted, _bodyFont);
            sub.SetSingleLine(true);
            sub.Ellipsize = TextUtils.TruncateAt.End;
            col.AddView(sub, Margin(top: 2));
            row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            if (StoreUi.RunsCode(e)) row.AddView(Badge("RUNS CODE", Color.Rgb(150, 40, 20)), BadgeMargin());
            var running = _job is { Done: false } j && j.Id == e.Id;
            if (running) row.AddView(Badge("DOWNLOADING", Color.Rgb(150, 90, 10)), BadgeMargin());
            else if (StoreUi.StateLabel(item) is { Length: > 0 } st)
                row.AddView(Badge(st.ToUpperInvariant(),
                    item.BlockedReason != null ? Color.Rgb(150, 40, 20) : StateColor(item.State)), BadgeMargin());

            row.Click += (_, _) =>
            {
                _selected = item;
                _mode = StoreMode.Details;
                _message = null;
                _offerEnableId = null;
                RebuildStore(focusPrimary: true);
            };
            return row;
        }

        /// <summary>Details / notice / remove confirm. Returns the primary button to focus.</summary>
        View? BuildStoreDetails()
        {
            var body = _storeBody!;
            if (_selected == null) return null;
            var item = _selected;
            var e = item.Entry;
            View? primary = null;

            LinearLayout Row2(params (Button Btn, int WidthDp)[] buttons)
            {
                var r = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
                foreach (var (btn, w) in buttons)
                    r.AddView(btn, new LinearLayout.LayoutParams(Dp(w), Dp(38)) { RightMargin = Dp(8) });
                body.AddView(r, Margin(top: 8, bottom: 4));
                return r;
            }
            Button Btn(string label, bool isPrimary, Action click, bool enabled = true)
            {
                var b = Button(label, isPrimary);
                b.Enabled = enabled;
                b.Click += (_, _) => click();
                if (isPrimary && enabled) primary ??= b;
                return b;
            }

            if (_mode == StoreMode.Notice)
            {
                body.AddView(Text(StoreUi.NoticeTitle.ToUpperInvariant(), 14, Wumpa, _displayFont), Margin(bottom: 8));
                var notice = Text(StoreUi.NoticeText, 11.5f, Sand, _bodyFont);
                notice.SetLineSpacing(0, 1.1f);
                body.AddView(notice, Margin(bottom: 10));
                Row2((Btn("I UNDERSTAND, INSTALL", true, () =>
                {
                    StoreUi.AcceptNotice();
                    _mode = StoreMode.Details;
                    BeginStoreJob(item);
                }), 200), (Btn("CANCEL", false, () => StoreBack()), 110));
                return primary;
            }

            var back = Btn("◀ STORE", false, () => StoreBack());
            body.AddView(back, new LinearLayout.LayoutParams(Dp(100), Dp(32)) { BottomMargin = Dp(8) });
            body.AddView(Text(e.Name.ToUpperInvariant(), 15, Wumpa, _displayFont));
            body.AddView(Text(
                $"by {e.Author}  ·  v{e.Version}  ·  {StoreUi.FormatSize(e.SizeBytes)}  ·  {StoreUi.CategoryTitle(e.Category)}  ·  {StoreUi.KindLabel(e)}",
                10.5f, Muted, _bodyFont), Margin(top: 4, bottom: 6));

            var badges = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
            if (StoreUi.RunsCode(e)) badges.AddView(Badge("RUNS CODE", Color.Rgb(150, 40, 20)), BadgeMargin(left: 0, right: 6));
            if (StoreUi.StateLabel(item) is { Length: > 0 } st)
                badges.AddView(Badge(st.ToUpperInvariant(),
                    item.BlockedReason != null ? Color.Rgb(150, 40, 20) : StateColor(item.State)), BadgeMargin(left: 0, right: 6));
            if (badges.ChildCount > 0) body.AddView(badges, Margin(bottom: 6));

            if (StoreUi.BlockedNote(item) is { } blockedNote)
                body.AddView(Text(blockedNote, 12, Color.Rgb(255, 176, 32), _bodyBold), Margin(bottom: 6));
            body.AddView(Text(e.Description, 12, Sand, _bodyFont), Margin(bottom: 6));
            var info = StoreUi.NeedsLabel(e);
            if (e.Dependencies.Length > 0) info += $"\nAlso installs: {string.Join(", ", e.Dependencies)}";
            if (item.InstalledVersion is { Length: > 0 } iv && iv != e.Version) info += $"\nInstalled: v{iv}";
            body.AddView(Text(info, 10.5f, Muted, _bodyFont), Margin(bottom: 4));
            if (StoreUi.RunsCode(e))
                body.AddView(Text(StoreUi.RunsCodeNote, 10.5f, Color.Rgb(255, 176, 32), _bodyFont), Margin(bottom: 4));

            var running = _job is { Done: false } j && j.Id == e.Id;
            var busyOther = _job is { Done: false } && !running;
            if (_mode == StoreMode.ConfirmRemove)
            {
                body.AddView(Text($"Remove {e.Name}? This deletes its folder in mods/.", 12, Sand, _bodyFont), Margin(top: 8));
                Row2((Btn("REMOVE", true, () => StoreUninstall(item)), 120), (Btn("KEEP", false, () => StoreBack()), 100));
            }
            else if (running)
            {
                var job = _job!;
                var line = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
                line.SetGravity(GravityFlags.CenterVertical);
                _bar = new ProgressBar(_activity, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
                _bar.ProgressTintList = ColorStateList.ValueOf(Wumpa);
                line.AddView(_bar, new LinearLayout.LayoutParams(0, Dp(16), 1f));
                _barText = Text("", 11, Sand, _bodyFont);
                line.AddView(_barText, new LinearLayout.LayoutParams(Dp(120), ViewGroup.LayoutParams.WrapContent) { LeftMargin = Dp(10) });
                body.AddView(line, Margin(top: 10));
                Row2((Btn("CANCEL", true, () => job.Cancel()), 120));
                UpdateStoreProgress();
            }
            else
            {
                var buttons = new List<(Button, int)>();
                switch (item.State)
                {
                    case InstallState.NotInstalled:
                        buttons.Add((Btn("INSTALL", true, () => RequestStoreInstall(item), !busyOther), 120));
                        break;
                    case InstallState.UpdateAvailable:
                        buttons.Add((Btn($"UPDATE TO {e.Version}", true, () => RequestStoreInstall(item), !busyOther), 160));
                        break;
                    case InstallState.Incompatible:
                        body.AddView(Text($"This mod needs launcher {e.MinLauncher} or newer, or another platform.", 12, Muted, _bodyFont),
                            Margin(top: 8));
                        break;
                }
                if (item.State is InstallState.Installed or InstallState.UpdateAvailable)
                {
                    var on = StoreUi.IsEnabled(e.Id);
                    if (_offerEnableId != e.Id && item.BlockedReason == null)
                        buttons.Add((Btn(on ? "DISABLE" : "ENABLE", item.State == InstallState.Installed, () =>
                        {
                            SetModEnabled(e.Id, !on);
                            _message = (on ? "Disabled. " : "Enabled. ") + StoreUi.RestartNote;
                            _messageIsError = false;
                            RebuildStore(focusPrimary: true);
                        }), 110));
                    buttons.Add((Btn("UNINSTALL", false, () =>
                    {
                        _mode = StoreMode.ConfirmRemove;
                        RebuildStore(focusPrimary: true);
                    }, !busyOther), 110));
                }
                if (buttons.Count > 0) Row2(buttons.ToArray());
                if (busyOther)
                    body.AddView(Text($"{_job!.Verb} {_job.Name}… one download at a time.", 10.5f, Muted, _bodyFont), Margin(top: 4));
            }

            if (_offerEnableId == e.Id && !running)
            {
                body.AddView(Text("Installed. Turn it on now?", 12, Color.Rgb(125, 255, 154), _bodyBold), Margin(top: 10));
                Row2((Btn("ENABLE NOW", true, () =>
                {
                    SetModEnabled(e.Id, true);
                    _offerEnableId = null;
                    _message = "Enabled. " + StoreUi.RestartNote;
                    _messageIsError = false;
                    RebuildStore(focusPrimary: true);
                }), 130), (Btn("NOT NOW", false, () =>
                {
                    _offerEnableId = null;
                    _message = "Installed, not enabled. Turn it on later from Installed.";
                    _messageIsError = false;
                    RebuildStore(focusPrimary: true);
                }), 110));
                body.AddView(Text(StoreUi.RestartNote, 10, Muted, _bodyFont), Margin(top: 2));
            }

            if (_message != null)
                body.AddView(Text(_message, 11.5f, _messageIsError ? Color.Rgb(255, 59, 59) : Color.Rgb(125, 255, 154), _bodyFont),
                    Margin(top: 8));
            if (_mode == StoreMode.Details && StoreUi.Details(item) is { } howTo)
                body.AddView(HowToView(howTo), Margin(top: 12, bottom: 4));
            return primary;
        }

        /// <summary>Same as the desktop: settings.json now, and the dialog's own switch so Save keeps it.</summary>
        void SetModEnabled(string id, bool on)
        {
            StoreUi.SetEnabled(id, on);
            _enabled[id] = on;
            RebuildList();
        }

        void RequestStoreInstall(StoreItem item)
        {
            if (_job is { Done: false }) return;
            if (!StoreUi.NoticeAccepted)
            {
                _mode = StoreMode.Notice;
                RebuildStore(focusPrimary: true);
                return;
            }
            BeginStoreJob(item);
        }

        void BeginStoreJob(StoreItem item)
        {
            _message = null;
            _offerEnableId = null;
            _job = StoreUi.Start(item, job => _activity.RunOnUiThread(() => OnStoreJobDone(job)));
            RebuildStore(focusPrimary: true);
            TickProgress();
        }

        void TickProgress()
        {
            if (_dismissed || _job is not { Done: false }) return;
            UpdateStoreProgress();
            _ui.PostDelayed(TickProgress, 100);
        }

        void UpdateStoreProgress()
        {
            if (_job == null || _bar == null || _barText == null) return;
            _bar.Progress = (int)(_job.Progress * 1000);
            _barText.Text = $"{_job.Verb}  {_job.Progress * 100:0}%";
        }

        void OnStoreJobDone(StoreJob job)
        {
            if (_dismissed) return;
            if (job.Succeeded)
            {
                // Updates keep their enabled state; a fresh install asks first (never auto-enable).
                if (!job.IsUpdate && !StoreUi.IsEnabled(job.Id)) _offerEnableId = job.Id;
                _message = job.IsUpdate ? "Updated. " + StoreUi.RestartNote : null;
                _messageIsError = false;
            }
            else
            {
                _message = job.Error ?? "Install failed.";
                _messageIsError = true;
            }
            RebuildList();
            if (_mode == StoreMode.Details && _selected?.Entry.Id == job.Id) RebuildStore(focusPrimary: true);
            LoadStore(refresh: false);
        }

        void StoreUninstall(StoreItem item)
        {
            var r = ModStore.Uninstall(item.Entry.Id);
            _mode = StoreMode.Details;
            _offerEnableId = null;
            if (r.Error == null && r.Value)
            {
                if (StoreUi.IsEnabled(item.Entry.Id)) SetModEnabled(item.Entry.Id, false);
                _enabled.Remove(item.Entry.Id);
                _message = "Removed.";
                _messageIsError = false;
                RebuildList();
                LoadStore(refresh: false);
            }
            else
            {
                _message = r.Error ?? "Could not remove the mod.";
                _messageIsError = true;
            }
            RebuildStore(focusPrimary: true);
        }

        TextView Badge(string text, Color back)
        {
            var b = Text(text, 9, Sand, _bodyBold);
            b.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
            b.Background = RoundedBackground(back, Color.Transparent, 0, Dp(2));
            return b;
        }

        LinearLayout.LayoutParams BadgeMargin(int left = 6, int right = 0) =>
            new(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = Dp(left),
                RightMargin = Dp(right),
            };

        /// <summary>Dark row with a Wumpa outline when focused (d-pad / TV remote).</summary>
        StateListDrawable Focusable(Color fill)
        {
            var states = new StateListDrawable();
            states.AddState([Android.Resource.Attribute.StateFocused],
                RoundedBackground(Color.Rgb(48, 30, 18), Wumpa, Dp(2), Dp(2)));
            states.AddState([Android.Resource.Attribute.StatePressed],
                RoundedBackground(Color.Rgb(48, 30, 18), Color.Argb(150, 255, 180, 80), Dp(1), Dp(2)));
            states.AddState([], RoundedBackground(fill, Color.Argb(55, 255, 180, 80), Dp(1), Dp(2)));
            return states;
        }

        static View? FirstFocusable(ViewGroup g)
        {
            for (var i = 0; i < g.ChildCount; i++)
            {
                var c = g.GetChildAt(i);
                if (c == null || c.Visibility != ViewStates.Visible) continue;
                if (c.Focusable && c.Enabled) return c;
                if (c is ViewGroup inner && FirstFocusable(inner) is { } f) return f;
            }
            return null;
        }
    }

    static Color StateColor(InstallState s) => s switch
    {
        InstallState.UpdateAvailable => Color.Rgb(180, 100, 0),
        InstallState.Incompatible => Color.Rgb(70, 60, 60),
        _ => Color.Rgb(40, 90, 50),
    };
}
