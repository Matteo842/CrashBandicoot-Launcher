using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;
using static CrashBandicoot.Launcher.Linux.LinuxTheme;

namespace CrashBandicoot.Launcher.Linux;

// Mods sheet → Store tab (#131, 3.0), same content as the Windows NativeLauncherUi.Store.cs.
// Every interactive piece is an INavItem / ComboBox / TextBox in the sheet nav list, so arrows,
// Enter and the gamepad reach it; Escape / Circle goes back one level before closing the sheet.
sealed partial class LauncherWindow
{
    /// <summary>Back one level inside the open sheet (Store details → list). True = handled.</summary>
    Func<bool>? _sheetBack;

    const int ModsPageInstalled = 0, ModsPageStore = 1, ModsPageCreate = 2;

    /// <summary>Last Mods page (ModsPage…) while the launcher runs.</summary>
    int _modsTab;

    sealed class StorePage
    {
        enum Mode { List, Details, Notice, ConfirmRemove }

        readonly LauncherWindow _w;
        readonly Action _navChanged;
        readonly Action _installedChanged;
        public readonly DockPanel Root = new();
        readonly TextBox _search;
        readonly ComboBox _category;
        readonly ThemeButton _refresh;
        readonly StackPanel _body = new() { Margin = new Thickness(0, 0, 14, 8) };
        readonly ScrollViewer _scroll;
        readonly Grid _top;
        readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(50) };
        readonly Dictionary<string, Bitmap?> _icons = new(StringComparer.Ordinal);

        public readonly List<Control> Nav = [];
        IReadOnlyList<string> _categories = StoreUi.CategoryKeys;
        IReadOnlyList<StoreItem>? _items;
        string? _listError;
        bool _loading;
        Mode _mode = Mode.List;
        StoreItem? _selected;
        StoreJob? _job;
        Border? _barFill;
        TextBlock? _barText;
        string? _message;
        bool _messageIsError;
        string? _offerEnableId;

        public StorePage(LauncherWindow w, Action navChanged, Action installedChanged)
        {
            _w = w;
            _navChanged = navChanged;
            _installedChanged = installedChanged;

            _search = new TextBox
            {
                Watermark = "Search mods",
                FontSize = 15,
                MinHeight = 34,
                Background = Brush(Field),
                Foreground = Brush(Sand),
                BorderBrush = Brush(140, 255, 200, 120),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            _search.TextChanged += (_, _) => { if (_mode == Mode.List) Rebuild(); };
            _category = MakeCombo(CategoryPairs(), 0);
            _category.Width = 220;
            _category.Margin = new Thickness(12, 0, 0, 0);
            _category.SelectionChanged += (_, _) => { if (_mode == Mode.List) Rebuild(); };
            _refresh = new ThemeButton("Refresh", primary: false, width: 120) { Height = 34, Margin = new Thickness(12, 0, 0, 0) };
            _refresh.Click += (_, _) => _ = LoadAsync(refresh: true);

            _top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 0, 14, 12) };
            Grid.SetColumn(_category, 1);
            Grid.SetColumn(_refresh, 2);
            _top.Children.Add(_search);
            _top.Children.Add(_category);
            _top.Children.Add(_refresh);
            DockPanel.SetDock(_top, Dock.Top);

            _scroll = new ScrollViewer
            {
                Content = _body,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            };
            Root.Children.Add(_top);
            Root.Children.Add(_scroll);
            Root.Margin = new Thickness(28, 0, 14, 0);
            Root.DetachedFromVisualTree += (_, _) => _tick.Stop();
            _tick.Tick += (_, _) => UpdateProgress();
            Rebuild();
        }

        (int, string)[] CategoryPairs() => _categories.Select((c, i) => (i, StoreUi.CategoryTitle(c))).ToArray();

        /// <summary>Escape / Circle: notice or details → list. False when already on the list.</summary>
        public bool Back()
        {
            switch (_mode)
            {
                case Mode.Notice:
                case Mode.ConfirmRemove:
                    _mode = Mode.Details;
                    Rebuild(focusPrimary: true);
                    return true;
                case Mode.Details:
                    _mode = Mode.List;
                    Rebuild(focusId: _selected?.Entry.Id);
                    return true;
                default:
                    return false;
            }
        }

        public async Task LoadAsync(bool refresh)
        {
            if (_loading) return;
            _loading = true;
            _refresh.IsEnabled = false;
            StoreResult<IReadOnlyList<StoreItem>> r;
            try
            {
                r = await ModStore.ListAsync(refresh, CancellationToken.None);
            }
            catch (Exception ex)
            {
                r = new(null, ex.Message);
            }
            _loading = false;
            _refresh.IsEnabled = true;
            if (r.Error != null || r.Value == null)
            {
                _listError = r.Error ?? "The store did not answer.";
            }
            else
            {
                _listError = null;
                _items = r.Value;
                StoreUi.Remember(_items);
                var keep = _categories.ElementAtOrDefault(_category.SelectedIndex) ?? "all";
                _categories = StoreUi.Categories(_items);
                _category.ItemsSource = _categories.Select(StoreUi.CategoryTitle).ToArray();
                _category.Tag = CategoryPairs();
                _category.SelectedIndex = Math.Max(0, _categories.ToList().IndexOf(keep));
                _installedChanged();
            }
            if (_selected != null)
                _selected = _items?.FirstOrDefault(i => i.Entry.Id == _selected.Entry.Id) ?? _selected;
            Rebuild();
        }

        public void OpenById(string id)
        {
            var item = StoreUi.Find(id) ?? _items?.FirstOrDefault(i => i.Entry.Id == id);
            if (item == null) return;
            OpenDetails(item);
        }

        void OpenDetails(StoreItem item)
        {
            _selected = item;
            _mode = Mode.Details;
            _message = null;
            _offerEnableId = null;
            Rebuild(focusPrimary: true);
        }

        // ---- Build ----

        void Rebuild(bool focusPrimary = false, string? focusId = null)
        {
            var hadFocus = _w.FocusedNav() is { } f && Nav.Contains(f);
            _body.Children.Clear();
            Nav.Clear();
            _barFill = null;
            _barText = null;
            _top.IsVisible = _mode == Mode.List;
            if (_mode == Mode.List)
            {
                Nav.AddRange([_search, _category, _refresh]);
                BuildList(focusId);
            }
            else
            {
                BuildDetails();
            }
            _navChanged();
            _scroll.ScrollToHome();

            Control? target = null;
            if (focusId != null)
                target = Nav.OfType<StoreRow>().FirstOrDefault(r => r.Item.Entry.Id == focusId);
            if (target == null && (focusPrimary || hadFocus))
                target = Nav.OfType<ThemeButton>().FirstOrDefault(b => b.Tag as string == "primary")
                         ?? Nav.OfType<StoreRow>().FirstOrDefault() as Control
                         ?? Nav.FirstOrDefault();
            if (target != null)
                Dispatcher.UIThread.Post(() => FocusNav(target), DispatcherPriority.Loaded);
        }

        void BuildList(string? focusId)
        {
            if (_items == null)
            {
                if (_listError != null)
                {
                    _body.Children.Add(Para("You are offline or the store is unreachable.\n" + _listError, 15, 190, top: 30, center: true));
                    var retry = Button("Try again", primary: true, 160, () => _ = LoadAsync(refresh: true));
                    retry.HorizontalAlignment = HorizontalAlignment.Center;
                    retry.Margin = new Thickness(0, 12, 0, 0);
                    _body.Children.Add(retry);
                }
                else
                {
                    _body.Children.Add(Para("Loading the store…", 15, 170, top: 30, center: true));
                }
                return;
            }
            if (_listError != null)
                _body.Children.Add(Colored("Showing the last list: " + _listError, Danger, 13));

            var cat = _categories.ElementAtOrDefault(_category.SelectedIndex) ?? "all";
            var shown = StoreUi.Filter(_items, _search.Text, cat);
            if (shown.Count == 0)
                _body.Children.Add(Para(_items.Count == 0 ? "(the store has no mods yet)" : "(no mods match the search)", 16, 160, top: 8));
            foreach (var item in shown)
            {
                var row = new StoreRow(item, IconFor(item.Entry.IconUrl), _job is { Done: false } j && j.Id == item.Entry.Id)
                {
                    Margin = new Thickness(0, 0, 0, 10),
                };
                row.Activated += (_, _) => OpenDetails(item);
                _body.Children.Add(row);
                Nav.Add(row);
            }
        }

        void BuildDetails()
        {
            if (_selected == null) return;
            var item = _selected;
            var e = item.Entry;

            if (_mode == Mode.Notice)
            {
                _body.Children.Add(Title(StoreUi.NoticeTitle, 20));
                _body.Children.Add(Para(StoreUi.NoticeText, 15, 235, top: 0, bottom: 18));
                _body.Children.Add(ButtonRow(
                    Button("I understand, install", primary: true, 240, () =>
                    {
                        StoreUi.AcceptNotice();
                        _mode = Mode.Details;
                        BeginJob(item);
                    }),
                    Button("Cancel", primary: false, 140, () => Back())));
                return;
            }

            var back = Button("Store", primary: false, 120, () => Back());
            back.Height = 34;
            back.Margin = new Thickness(0, 0, 0, 12);
            back.HorizontalAlignment = HorizontalAlignment.Left;
            _body.Children.Add(back);

            _body.Children.Add(Title(e.Name, 22));
            _body.Children.Add(Para(
                $"by {e.Author}   ·   v{e.Version}   ·   {StoreUi.FormatSize(e.SizeBytes)}   ·   {StoreUi.CategoryTitle(e.Category)}   ·   {StoreUi.KindLabel(e)}",
                14, 190, top: 4, bottom: 8));

            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10) };
            if (StoreUi.RunsCode(e)) badges.Children.Add(Badge("RUNS CODE", Color.FromRgb(150, 40, 20)));
            if (StoreUi.StateLabel(item) is { Length: > 0 } st)
                badges.Children.Add(Badge(st.ToUpperInvariant(),
                    item.BlockedReason != null ? Color.FromRgb(150, 40, 20) : StateColor(item.State)));
            if (badges.Children.Count > 0) _body.Children.Add(badges);

            if (StoreUi.BlockedNote(item) is { } blockedNote) _body.Children.Add(Colored(blockedNote, WumpaHot, 16));
            _body.Children.Add(Para(e.Description, 16, 240, bottom: 10));
            var info = StoreUi.NeedsLabel(e);
            if (e.Dependencies.Length > 0) info += $"\nAlso installs: {string.Join(", ", e.Dependencies)}";
            if (item.InstalledVersion is { Length: > 0 } iv && iv != e.Version) info += $"\nInstalled: v{iv}";
            _body.Children.Add(Para(info, 14, 170, bottom: 6));
            if (StoreUi.RunsCode(e)) _body.Children.Add(Colored(StoreUi.RunsCodeNote, WumpaHot, 14));
            if (!string.IsNullOrWhiteSpace(e.Homepage) && Uri.TryCreate(e.Homepage, UriKind.Absolute, out var home)
                && home.Scheme == Uri.UriSchemeHttps)
            {
                var link = Button("Author page", primary: false, 160, () => _ = _w.Launcher.LaunchUriAsync(home));
                link.Height = 34;
                link.HorizontalAlignment = HorizontalAlignment.Left;
                link.Margin = new Thickness(0, 6, 0, 0);
                _body.Children.Add(link);
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 16, 0, 0) };
            _body.Children.Add(actions);
            var running = _job is { Done: false } j && j.Id == e.Id;
            var busyOther = _job is { Done: false } && !running;

            if (_mode == Mode.ConfirmRemove)
            {
                _body.Children.Remove(actions);
                _body.Children.Add(Para($"Remove {e.Name}? This deletes its folder in mods/.", 16, 240, top: 12, bottom: 8));
                _body.Children.Add(ButtonRow(
                    Button("Remove", primary: true, 160, () => Uninstall(item)),
                    Button("Keep", primary: false, 140, () => Back())));
            }
            else if (running)
            {
                _body.Children.Remove(actions);
                _barFill = new Border { Background = Brush(Wumpa), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
                var track = new Border
                {
                    Width = 420,
                    Height = 22,
                    Background = Brush(Field),
                    BorderBrush = Brush(140, 255, 200, 120),
                    BorderThickness = new Thickness(1),
                    Child = _barFill,
                };
                _barText = new TextBlock { FontSize = 14, Foreground = Brush(Sand), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
                _body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 12), Children = { track, _barText } });
                var job = _job!;
                _body.Children.Add(ButtonRow(Button("Cancel", primary: true, 140, () => job.Cancel())));
                UpdateProgress();
            }
            else
            {
                switch (item.State)
                {
                    case InstallState.NotInstalled:
                        actions.Children.Add(Button("Install", primary: true, 160, () => RequestInstall(item), enabled: !busyOther));
                        break;
                    case InstallState.UpdateAvailable:
                        actions.Children.Add(Button($"Update to {e.Version}", primary: true, 200, () => RequestInstall(item), enabled: !busyOther));
                        break;
                    case InstallState.Incompatible:
                        _body.Children.Add(Para($"This mod needs launcher {e.MinLauncher} or newer, or another platform.", 15, 200, top: 8));
                        break;
                }
                if (item.State is InstallState.Installed or InstallState.UpdateAvailable)
                {
                    var on = StoreUi.IsEnabled(e.Id);
                    if (_offerEnableId != e.Id && item.BlockedReason == null)
                        actions.Children.Add(Button(on ? "Disable" : "Enable", primary: item.State == InstallState.Installed, 140, () =>
                        {
                            StoreUi.SetEnabled(e.Id, !on);
                            _message = (on ? "Disabled. " : "Enabled. ") + StoreUi.RestartNote;
                            _messageIsError = false;
                            _installedChanged();
                            Rebuild(focusPrimary: true);
                        }));
                    if (StoreUi.OpenableTools().Contains(e.Id))
                    {
                        ThemeButton openTool = null!;
                        openTool = Button("Open", primary: true, 140, () => _w.OpenTool(openTool, e.Id));
                        actions.Children.Add(openTool);
                    }
                    actions.Children.Add(Button("Uninstall", primary: false, 140, () =>
                    {
                        _mode = Mode.ConfirmRemove;
                        Rebuild(focusPrimary: true);
                    }, enabled: !busyOther));
                }
                if (busyOther)
                    _body.Children.Add(Para($"{_job!.Verb} {_job.Name}… one download at a time.", 14, 170, top: 8));
            }

            if (_offerEnableId == e.Id && !running)
            {
                _body.Children.Add(Colored("Installed. Turn it on now?", Ok, 16, top: 14));
                _body.Children.Add(ButtonRow(
                    Button("Enable now", primary: true, 160, () =>
                    {
                        StoreUi.SetEnabled(e.Id, true);
                        _offerEnableId = null;
                        _message = "Enabled. " + StoreUi.RestartNote;
                        _messageIsError = false;
                        _installedChanged();
                        Rebuild(focusPrimary: true);
                    }),
                    Button("Not now", primary: false, 140, () =>
                    {
                        _offerEnableId = null;
                        _message = "Installed, not enabled. Turn it on later from Installed.";
                        _messageIsError = false;
                        Rebuild(focusPrimary: true);
                    })));
                _body.Children.Add(Para(StoreUi.RestartNote, 13, 160, top: 6));
            }

            if (_message != null)
                _body.Children.Add(Colored(_message, _messageIsError ? Danger : Ok, 15, top: 10));
            if (_mode == Mode.Details && StoreUi.Details(item) is { } howTo)
            {
                var view = new ModTextControl(howTo) { Margin = new Thickness(0, 16, 0, 0) };
                _body.Children.Add(view);
                Nav.Add(view);
            }
        }

        void RequestInstall(StoreItem item)
        {
            if (_job is { Done: false }) return;
            if (!StoreUi.NoticeAccepted)
            {
                _mode = Mode.Notice;
                Rebuild(focusPrimary: true);
                return;
            }
            BeginJob(item);
        }

        void BeginJob(StoreItem item)
        {
            _message = null;
            _offerEnableId = null;
            _job = StoreUi.Start(item, job => Dispatcher.UIThread.Post(() => OnJobDone(job)));
            _tick.Start();
            Rebuild(focusPrimary: true);
        }

        void UpdateProgress()
        {
            if (_job == null || _barFill == null || _barText == null) return;
            _barFill.Width = 418 * _job.Progress;
            _barText.Text = $"{_job.Verb}  {_job.Progress * 100:0}%";
        }

        void OnJobDone(StoreJob job)
        {
            _tick.Stop();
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
            _installedChanged();
            if (_mode == Mode.Details && _selected?.Entry.Id == job.Id) Rebuild(focusPrimary: true);
            _ = LoadAsync(refresh: false);
        }

        void Uninstall(StoreItem item)
        {
            var r = ModStore.Uninstall(item.Entry.Id);
            _mode = Mode.Details;
            _offerEnableId = null;
            if (r.Error == null && r.Value)
            {
                if (StoreUi.IsEnabled(item.Entry.Id)) StoreUi.SetEnabled(item.Entry.Id, false);
                _message = "Removed.";
                _messageIsError = false;
                _installedChanged();
                _ = LoadAsync(refresh: false);
            }
            else
            {
                _message = r.Error ?? "Could not remove the mod.";
                _messageIsError = true;
            }
            Rebuild(focusPrimary: true);
        }

        Bitmap? IconFor(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (_icons.TryGetValue(url, out var bmp)) return bmp;
            _icons[url] = null;
            _ = LoadIconAsync(url);
            return null;
        }

        async Task LoadIconAsync(string url)
        {
            var bytes = await StoreUi.FetchImageAsync(url);
            if (bytes == null) return;
            try
            {
                using var ms = new MemoryStream(bytes);
                var bmp = Bitmap.DecodeToWidth(ms, 56);
                _icons[url] = bmp;
                foreach (var row in Nav.OfType<StoreRow>().Where(r => r.Item.Entry.IconUrl == url))
                    row.SetIcon(bmp);
            }
            catch
            {
                // not an image: keep the letter tile
            }
        }

        // ---- Small builders ----

        ThemeButton Button(string text, bool primary, double width, Action click, bool enabled = true)
        {
            var b = new ThemeButton(text, primary, width) { IsEnabled = enabled, Tag = primary ? "primary" : null };
            b.Click += (_, _) => click();
            Nav.Add(b);
            return b;
        }

        static TextBlock Title(string text, double size) => new()
        {
            Text = text,
            FontFamily = Bungee,
            FontSize = size,
            Foreground = Brush(Wumpa),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        };

        static TextBlock Para(string text, double size, byte alpha, double top = 0, double bottom = 6, bool center = false)
        {
            var t = BodyText(text, size, alpha);
            t.Margin = new Thickness(0, top, 0, bottom);
            if (center) t.TextAlignment = TextAlignment.Center;
            return t;
        }

        static TextBlock Colored(string text, Color color, double size, double top = 0)
        {
            var t = BodyText(text, size, 255);
            t.Foreground = Brush(color);
            t.Margin = new Thickness(0, top, 0, 6);
            return t;
        }
    }

    static Color StateColor(InstallState s) => s switch
    {
        InstallState.UpdateAvailable => Color.FromRgb(180, 100, 0),
        InstallState.Incompatible => Color.FromRgb(70, 60, 60),
        _ => Color.FromRgb(40, 90, 50),
    };

    static Border Badge(string text, Color back) => new()
    {
        Background = Brush(back),
        Padding = new Thickness(8, 3, 8, 3),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeight.ExtraBold, Foreground = Brush(Sand) },
    };
}

/// <summary>One store entry in the list: focusable row, Enter / Cross / click opens the details.</summary>
sealed class StoreRow : ThemeControl, INavItem
{
    public StoreItem Item { get; }
    Bitmap? _icon;
    readonly bool _running;

    public StoreRow(StoreItem item, Bitmap? icon, bool running)
    {
        Item = item;
        _icon = icon;
        _running = running;
        Height = 76;
    }

    public event EventHandler? Activated;

    public void Activate() => Activated?.Invoke(this, EventArgs.Empty);

    public void SetIcon(Bitmap bmp)
    {
        _icon = bmp;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsLeftPress(e, this)) return;
        e.Handled = true;
        Activate();
    }

    public override void Render(DrawingContext g)
    {
        var r = new Rect(Bounds.Size);
        var e = Item.Entry;
        g.FillRectangle(Brush(Hot ? Color.FromRgb(48, 30, 18) : Color.FromRgb(28, 18, 14)), r);
        g.DrawRectangle(null, IsFocused ? new Pen(Brush(Wumpa), 2) : new Pen(Brush(55, 255, 180, 80)), r.Deflate(IsFocused ? 1 : 0.5));

        var icon = new Rect(12, (r.Height - 52) / 2, 52, 52);
        if (_icon != null)
        {
            g.DrawImage(_icon, icon);
        }
        else
        {
            g.FillRectangle(Brush(Color.FromRgb(70, 40, 14)), icon);
            var letter = Text(e.Name.Length > 0 ? e.Name[..1].ToUpperInvariant() : "?", BungeeFace, 20, Brush(Wumpa));
            g.DrawText(letter, new Point(icon.X + (icon.Width - letter.Width) / 2, icon.Y + (icon.Height - letter.Height) / 2));
        }

        var bx = r.Width - 12;
        void DrawBadge(string text, Color back)
        {
            var t = Text(text, NunitoBoldFace, 11, Brush(Sand));
            var br = new Rect(bx - t.Width - 14, 12, t.Width + 14, 22);
            g.FillRectangle(Brush(back), br);
            g.DrawText(t, new Point(br.X + 7, br.Y + (br.Height - t.Height) / 2));
            bx = br.X - 6;
        }
        if (_running) DrawBadge("DOWNLOADING", Color.FromRgb(150, 90, 10));
        else if (StoreUi.StateLabel(Item) is { Length: > 0 } st)
            DrawBadge(st.ToUpperInvariant(), Item.State switch
            {
                _ when Item.BlockedReason != null => Color.FromRgb(150, 40, 20),
                InstallState.UpdateAvailable => Color.FromRgb(180, 100, 0),
                InstallState.Incompatible => Color.FromRgb(70, 60, 60),
                _ => Color.FromRgb(40, 90, 50),
            });
        if (StoreUi.RunsCode(e)) DrawBadge("RUNS CODE", Color.FromRgb(150, 40, 20));

        var tx = icon.Right + 14;
        using (g.PushClip(new Rect(tx, 0, Math.Max(10, bx - tx - 8), r.Height)))
        {
            var name = Text(e.Name, NunitoBoldFace, 17,
                Item.State == InstallState.Incompatible ? Brush(150, Sand) : Brush(Sand));
            g.DrawText(name, new Point(tx, 10));
        }
        var sub = Text($"{e.Author}  ·  v{e.Version}  ·  {StoreUi.FormatSize(e.SizeBytes)}  ·  {StoreUi.CategoryTitle(e.Category)}  —  {e.Description}",
            NunitoFace, 13, Brush(160, Sand));
        sub.MaxTextWidth = Math.Max(10, r.Width - tx - 14);
        sub.MaxLineCount = 1;
        sub.Trimming = TextTrimming.CharacterEllipsis;
        g.DrawText(sub, new Point(tx, 44));
    }
}
