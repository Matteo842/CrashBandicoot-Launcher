using System.Diagnostics;
using System.Drawing.Drawing2D;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.Launcher.Ui;

// Mods sheet → Store tab (#131, 3.0). Browse/search/filter, details, install/update/uninstall
// with progress + cancel, one-time notice, "Enable now" after install. Pad/keyboard: every
// interactive piece is a focusable Button/TextBox/ComboBox, so the sheet focus cycle reaches it;
// Circle/Esc goes back one level (notice/details → list) before closing the sheet.
public sealed partial class NativeLauncherUi
{
    /// <summary>Back one level inside the open sheet (Store details → list). True = handled.</summary>
    Func<bool>? _sheetBack;

    /// <summary>Runs after host state arrives while the Mods sheet is open.</summary>
    Action? _modsStateChanged;

    sealed class StoreView
    {
        enum Mode { List, Details, Notice, ConfirmRemove }

        readonly NativeLauncherUi _ui;
        readonly Action _installedChanged;
        readonly Action<int> _showTab;
        public readonly DoubleBufferedPanel Root;
        readonly TextBox _search;
        readonly ComboBox _category;
        readonly Button _refresh;
        readonly Label _status;
        readonly Button _retry;
        readonly DoubleBufferedPanel _list;
        readonly DoubleBufferedPanel _details;
        readonly System.Windows.Forms.Timer _tick = new() { Interval = 50 };
        readonly Dictionary<string, Image?> _icons = new(StringComparer.Ordinal);

        IReadOnlyList<string> _categories = StoreUi.CategoryKeys;
        IReadOnlyList<StoreItem>? _items;
        string? _listError;
        bool _loading;
        CancellationTokenSource? _listCts;
        Mode _mode = Mode.List;
        StoreItem? _selected;
        StoreJob? _job;
        StoreProgressBar? _bar;
        Label? _barText;
        string? _message;
        bool _messageIsError;
        string? _offerEnableId;
        bool _disposed;

        public StoreView(NativeLauncherUi ui, Action installedChanged, Action<int> showTab)
        {
            _ui = ui;
            _installedChanged = installedChanged;
            _showTab = showTab;
            Root = new DoubleBufferedPanel { BackColor = Color.Transparent };

            _search = new TextBox
            {
                Font = NativeTheme.MakeNunito(15),
                BackColor = Color.FromArgb(30, 20, 12),
                ForeColor = NativeTheme.Sand,
                BorderStyle = BorderStyle.FixedSingle,
                PlaceholderText = "Search mods",
            };
            _search.TextChanged += (_, _) => RebuildList();

            _category = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = NativeTheme.MakeNunito(15),
                BackColor = Color.FromArgb(30, 20, 12),
                ForeColor = NativeTheme.Sand,
                FlatStyle = FlatStyle.Flat,
            };
            FillCategories();
            _category.SelectedIndexChanged += (_, _) => RebuildList();

            _refresh = ui.MakeGhostBtn("Refresh");
            _refresh.Size = new Size(120, 34);
            _refresh.Font = NativeTheme.MakeNunito(14, extraBold: true);
            _refresh.Click += (_, _) => _ = LoadAsync(refresh: true);

            _status = new Label
            {
                ForeColor = Color.FromArgb(170, NativeTheme.Sand),
                Font = NativeTheme.MakeNunito(15),
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleCenter,
                Visible = false,
            };
            _retry = ui.MakePrimaryBtn("Try again");
            _retry.Visible = false;
            _retry.Click += (_, _) => _ = LoadAsync(refresh: true);

            _list = new DoubleBufferedPanel { AutoScroll = true, BackColor = Color.Transparent };
            _list.HorizontalScroll.Maximum = 0;
            _details = new TextPage { Visible = false };

            Root.Controls.AddRange([_search, _category, _refresh, _status, _retry, _list, _details]);
            Root.Resize += (_, _) => LayoutView();
            Root.Disposed += (_, _) => Dispose();

            _tick.Tick += (_, _) => UpdateProgress();
        }

        void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _tick.Stop();
            _tick.Dispose();
            _listCts?.Cancel();
            // A running download keeps going after the sheet closes; it finishes in the background.
            foreach (var img in _icons.Values) img?.Dispose();
            _icons.Clear();
        }

        /// <summary>Circle / Esc: notice or details → list. False when already on the list.</summary>
        public bool Back()
        {
            switch (_mode)
            {
                case Mode.Notice:
                case Mode.ConfirmRemove:
                    _mode = Mode.Details;
                    BuildDetails();
                    return true;
                case Mode.Details:
                    ShowList();
                    return true;
                default:
                    return false;
            }
        }

        public bool OnList => _mode == Mode.List;

        public void FocusFirst()
        {
            if (_mode == Mode.List)
            {
                var first = _list.Controls.OfType<StoreRowButton>().FirstOrDefault();
                (first as Control ?? _search).Focus();
            }
            else
            {
                _details.Controls.OfType<Button>().FirstOrDefault(b => b.Enabled && b.Tag as string == "primary")?.Focus();
            }
        }

        // ---- Loading ----

        public async Task LoadAsync(bool refresh)
        {
            if (_loading) return;
            _loading = true;
            _listError = null;
            _listCts?.Cancel();
            _listCts = new CancellationTokenSource();
            var ct = _listCts.Token;
            _refresh.Enabled = false;
            if (_items == null) ShowStatus("Loading the store…", retry: false);

            StoreResult<IReadOnlyList<StoreItem>> r;
            try
            {
                r = await ModStore.ListAsync(refresh, ct);
            }
            catch (Exception ex)
            {
                r = new(null, ex.Message);
            }
            _loading = false;
            if (_disposed || ct.IsCancellationRequested) return;
            _refresh.Enabled = true;

            if (r.Error != null || r.Value == null)
            {
                _listError = r.Error ?? "The store did not answer.";
                if (_items == null)
                {
                    ShowStatus("You are offline or the store is unreachable.\n" + _listError, retry: true);
                    return;
                }
            }
            else
            {
                _items = r.Value;
                StoreUi.Remember(_items);
                FillCategories();
                _installedChanged();
            }

            if (_selected != null)
                _selected = _items?.FirstOrDefault(i => i.Entry.Id == _selected.Entry.Id) ?? _selected;
            if (_mode == Mode.List) RebuildList();
            else if (_mode == Mode.Details) BuildDetails();
        }

        void FillCategories()
        {
            var keep = _category.SelectedIndex >= 0 && _category.SelectedIndex < _categories.Count
                ? _categories[_category.SelectedIndex]
                : "all";
            _categories = StoreUi.Categories(_items);
            _category.BeginUpdate();
            _category.Items.Clear();
            foreach (var c in _categories)
                _category.Items.Add(StoreUi.CategoryTitle(c));
            _category.EndUpdate();
            var idx = Math.Max(0, _categories.ToList().IndexOf(keep));
            if (_category.SelectedIndex != idx) _category.SelectedIndex = idx;
        }

        bool _statusShown;

        // Never calls LayoutView/RebuildList: Control.Visible reads false while the tab is hidden,
        // so state lives in _statusShown and the status box only repositions itself.
        void ShowStatus(string text, bool retry)
        {
            _statusShown = true;
            _status.Text = text;
            _status.Visible = true;
            _retry.Visible = retry;
            _list.Visible = false;
            _details.Visible = false;
            PlaceStatus();
            if (retry && Root.ContainsFocus) _retry.Focus();
        }

        void HideStatus()
        {
            _statusShown = false;
            _status.Visible = false;
            _retry.Visible = false;
        }

        void PlaceStatus()
        {
            var w = Root.ClientSize.Width;
            _status.Bounds = new Rectangle(12, 82, Math.Max(100, w - 24), 80);
            _retry.Location = new Point((w - _retry.Width) / 2, _status.Bottom + 12);
        }

        // ---- Layout ----

        public void LayoutView()
        {
            var w = Root.ClientSize.Width;
            var h = Root.ClientSize.Height;
            if (w < 50 || h < 50) return;
            const int top = 4;
            _refresh.Location = new Point(w - _refresh.Width - 4, top);
            _category.Location = new Point(_refresh.Left - 12 - 220, top + 2);
            _category.Width = 220;
            _search.Location = new Point(12, top + 2);
            _search.Width = Math.Max(140, _category.Left - 12 - 12);

            var bodyTop = top + 48;
            var body = new Rectangle(0, bodyTop, w, Math.Max(80, h - bodyTop));
            _list.Bounds = body;
            _details.Bounds = new Rectangle(0, top, w, Math.Max(80, h - top));
            PlaceStatus();

            // Notice/details float over the search row; list mode shows it.
            var listChrome = _mode == Mode.List;
            _search.Visible = _category.Visible = _refresh.Visible = listChrome;
            if (_mode == Mode.List) RebuildList();
            else BuildDetails();
        }

        // ---- List ----

        void ShowList()
        {
            _mode = Mode.List;
            _details.Visible = false;
            ClearDisposing(_details);
            _bar = null;
            _barText = null;
            _search.Visible = _category.Visible = _refresh.Visible = true;
            RebuildList();
            var focusId = _selected?.Entry.Id;
            var row = _list.Controls.OfType<StoreRowButton>().FirstOrDefault(r => r.Item.Entry.Id == focusId);
            (row as Control ?? _search).Focus();
        }

        void RebuildList()
        {
            if (_mode != Mode.List || _disposed) return;
            if (_items == null)
            {
                if (!_statusShown) ShowStatus("Loading the store…", retry: false);
                return;
            }
            HideStatus();
            _details.Visible = false;
            _list.Visible = true;

            var hadFocus = _list.ContainsFocus;
            var focusedId = (_ui.FocusedLeaf as StoreRowButton)?.Item.Entry.Id;
            _list.SuspendLayout();
            ClearDisposing(_list);
            _list.AutoScrollPosition = Point.Empty;
            const int pad = 10;
            var gutter = SystemInformation.VerticalScrollBarWidth + 2;
            var innerW = Math.Max(200, _list.Width - pad * 2 - gutter);
            var y = 4;

            if (_listError != null)
            {
                _list.Controls.Add(new Label
                {
                    Text = "Showing the last list: " + _listError,
                    ForeColor = NativeTheme.Danger,
                    Font = NativeTheme.MakeNunito(13),
                    Location = new Point(pad, y),
                    Size = new Size(innerW, 24),
                    BackColor = Color.Transparent,
                    AutoEllipsis = true,
                });
                y += 30;
            }

            var cat = _category.SelectedIndex >= 0 && _category.SelectedIndex < _categories.Count
                ? _categories[_category.SelectedIndex]
                : "all";
            var shown = StoreUi.Filter(_items, _search.Text, cat);
            if (shown.Count == 0)
            {
                _list.Controls.Add(new Label
                {
                    Text = _items.Count == 0 ? "(the store has no mods yet)" : "(no mods match the search)",
                    ForeColor = Color.FromArgb(160, NativeTheme.Sand),
                    Font = NativeTheme.MakeNunito(16),
                    Location = new Point(pad, y + 8),
                    Size = new Size(innerW, 40),
                    BackColor = Color.Transparent,
                });
            }

            foreach (var item in shown)
            {
                var row = new StoreRowButton(item, IconFor(item.Entry.IconUrl), IsRunning(item))
                {
                    Location = new Point(pad, y),
                    Size = new Size(innerW, 76),
                };
                row.Click += (_, _) => OpenDetails(item);
                _list.Controls.Add(row);
                y += row.Height + 10;
            }
            _list.Controls.Add(new Panel { Location = new Point(0, y), Size = new Size(1, 8), BackColor = Color.Transparent });
            _list.ResumeLayout();
            SuppressHorizontalScroll(_list);

            if (hadFocus)
            {
                var again = _list.Controls.OfType<StoreRowButton>().FirstOrDefault(r => r.Item.Entry.Id == focusedId)
                            ?? _list.Controls.OfType<StoreRowButton>().FirstOrDefault();
                again?.Focus();
            }
        }

        bool IsRunning(StoreItem item) => _job is { Done: false } j && j.Id == item.Entry.Id;

        Image? IconFor(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (_icons.TryGetValue(url, out var img)) return img;
            _icons[url] = null;   // pending; never fetched twice
            _ = LoadIconAsync(url);
            return null;
        }

        async Task LoadIconAsync(string url)
        {
            var bytes = await StoreUi.FetchImageAsync(url);
            if (_disposed || bytes == null) return;
            try
            {
                using var ms = new MemoryStream(bytes);
                using var src = Image.FromStream(ms);
                var bmp = new Bitmap(56, 56);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, new Rectangle(0, 0, 56, 56));
                }
                _icons[url] = bmp;
                foreach (var row in _list.Controls.OfType<StoreRowButton>().Where(r => r.Item.Entry.IconUrl == url))
                {
                    row.Icon = bmp;
                    row.Invalidate();
                }
            }
            catch
            {
                // not an image: keep the letter placeholder
            }
        }

        // ---- Details ----

        void OpenDetails(StoreItem item)
        {
            _selected = item;
            _mode = Mode.Details;
            _message = null;
            _offerEnableId = null;
            BuildDetails();
            FocusFirst();
        }

        void BuildDetails()
        {
            if (_selected == null || _disposed) return;
            var item = _selected;
            var e = item.Entry;
            _list.Visible = false;
            HideStatus();
            _search.Visible = _category.Visible = _refresh.Visible = false;
            _details.Visible = true;

            var focusedText = (_ui.FocusedLeaf as Button)?.Text;
            // Clearing drops focus from the removed button; give it back to the new page.
            var hadFocus = Root.ContainsFocus;
            _details.SuspendLayout();
            ClearDisposing(_details);
            _details.AutoScrollPosition = Point.Empty;
            _bar = null;
            _barText = null;
            const int x = 12;
            var gutter = SystemInformation.VerticalScrollBarWidth + 2;
            var w = Math.Max(240, _details.Width - x * 2 - gutter);
            var y = 4;

            Label AddText(string text, Font font, Color color, int gapAfter = 8)
            {
                var lbl = new Label
                {
                    Text = text,
                    Font = font,
                    ForeColor = color,
                    BackColor = Color.Transparent,
                    Location = new Point(x, y),
                    UseMnemonic = false,
                };
                lbl.Size = new Size(w, Math.Max(20, lbl.GetPreferredSize(new Size(w, 0)).Height));
                _details.Controls.Add(lbl);
                y = lbl.Bottom + gapAfter;
                return lbl;
            }

            Button AddButton(string text, bool primary, int bx, int width, Action click)
            {
                var b = primary ? _ui.MakePrimaryBtn(text) : _ui.MakeGhostBtn(text);
                b.Size = new Size(width, 42);
                b.Location = new Point(bx, y);
                b.Tag = primary ? "primary" : null;
                b.Click += (_, _) => click();
                _details.Controls.Add(b);
                return b;
            }

            if (_mode == Mode.Notice)
            {
                AddText(StoreUi.NoticeTitle, NativeTheme.MakeBungee(20), NativeTheme.Wumpa, 12);
                AddText(StoreUi.NoticeText, NativeTheme.MakeNunito(15), NativeTheme.Sand, 18);
                AddButton("I understand, install", primary: true, x, 240, () =>
                {
                    StoreUi.AcceptNotice();
                    _mode = Mode.Details;
                    BeginJob(item);
                });
                AddButton("Cancel", primary: false, x + 252, 140, () => Back());
                y += 54;
                FinishDetails(focusedText, preferPrimary: true, hadFocus);
                return;
            }

            var back = AddButton("◀  Store", primary: false, x, 130, ShowList);
            back.Font = NativeTheme.MakeNunito(14, extraBold: true);
            back.Height = 34;
            y += 44;

            AddText(e.Name, NativeTheme.MakeBungee(22), NativeTheme.Wumpa, 4);
            var meta = $"by {e.Author}   ·   v{e.Version}   ·   {StoreUi.FormatSize(e.SizeBytes)}   ·   {StoreUi.CategoryTitle(e.Category)}   ·   {StoreUi.KindLabel(e)}";
            AddText(meta, NativeTheme.MakeNunito(14), Color.FromArgb(190, NativeTheme.Sand), 8);

            // Badges
            var bx = x;
            void Badge(string text, Color back, Color fore)
            {
                var b = new BadgeLabel(text, back, fore) { Location = new Point(bx, y) };
                _details.Controls.Add(b);
                bx = b.Right + 8;
            }
            if (StoreUi.RunsCode(e)) Badge("RUNS CODE", Color.FromArgb(150, 40, 20), NativeTheme.Sand);
            if (StoreUi.StateLabel(item) is { Length: > 0 } st)
                Badge(st.ToUpperInvariant(),
                    item.State switch
                    {
                        _ when item.BlockedReason != null => Color.FromArgb(150, 40, 20),
                        InstallState.Incompatible => Color.FromArgb(70, 60, 60),
                        InstallState.UpdateAvailable => Color.FromArgb(180, 100, 0),
                        _ => Color.FromArgb(40, 90, 50),
                    },
                    NativeTheme.Sand);
            if (bx != x) y += 32;

            if (StoreUi.BlockedNote(item) is { } blockedNote)
                AddText(blockedNote, NativeTheme.MakeNunito(16, extraBold: true), NativeTheme.WumpaHot, 10);
            AddText(e.Description, NativeTheme.MakeNunito(16), NativeTheme.Sand, 10);
            var info = StoreUi.NeedsLabel(e);
            if (e.Dependencies.Length > 0) info += $"\nAlso installs: {string.Join(", ", e.Dependencies)}";
            if (item.InstalledVersion is { Length: > 0 } iv && iv != e.Version) info += $"\nInstalled: v{iv}";
            AddText(info, NativeTheme.MakeNunito(14), Color.FromArgb(170, NativeTheme.Sand), 6);
            if (StoreUi.RunsCode(e))
                AddText(StoreUi.RunsCodeNote, NativeTheme.MakeNunito(14), NativeTheme.WumpaHot, 6);
            if (!string.IsNullOrWhiteSpace(e.Homepage) && Uri.TryCreate(e.Homepage, UriKind.Absolute, out var home)
                && home.Scheme == Uri.UriSchemeHttps)
            {
                var link = AddButton("Author page", primary: false, x, 160, () =>
                {
                    try { Process.Start(new ProcessStartInfo(home.AbsoluteUri) { UseShellExecute = true }); }
                    catch { /* no browser */ }
                });
                link.Font = NativeTheme.MakeNunito(14, extraBold: true);
                link.Height = 34;
                y += 44;
            }
            y += 8;

            // Actions
            var running = _job is { Done: false } j && j.Id == e.Id;
            var busyOther = _job is { Done: false } && !running;
            if (_mode == Mode.ConfirmRemove)
            {
                AddText($"Remove {e.Name}? This deletes its folder in mods/.", NativeTheme.MakeNunito(16), NativeTheme.Sand, 8);
                AddButton("Remove", primary: true, x, 160, () => Uninstall(item));
                AddButton("Keep", primary: false, x + 172, 140, () => Back());
                y += 54;
            }
            else if (running)
            {
                var job = _job!;
                _bar = new StoreProgressBar { Location = new Point(x, y + 10), Size = new Size(Math.Min(420, w - 160), 22) };
                _barText = new Label
                {
                    Font = NativeTheme.MakeNunito(14),
                    ForeColor = NativeTheme.Sand,
                    BackColor = Color.Transparent,
                    Location = new Point(_bar.Right + 12, y + 10),
                    Size = new Size(140, 24),
                };
                _details.Controls.Add(_bar);
                _details.Controls.Add(_barText);
                y += 44;
                AddButton("Cancel", primary: true, x, 140, () => job.Cancel());
                y += 54;
                UpdateProgress();
            }
            else
            {
                var bxa = x;
                switch (item.State)
                {
                    case InstallState.NotInstalled:
                        AddButton("Install", primary: true, bxa, 160, () => RequestInstall(item)).Enabled = !busyOther;
                        bxa += 172;
                        break;
                    case InstallState.UpdateAvailable:
                        AddButton($"Update to {e.Version}", primary: true, bxa, 200, () => RequestInstall(item)).Enabled = !busyOther;
                        bxa += 212;
                        break;
                    case InstallState.Incompatible:
                        AddText($"This mod needs launcher {e.MinLauncher} or newer, or another platform.",
                            NativeTheme.MakeNunito(15), Color.FromArgb(200, NativeTheme.Sand), 8);
                        break;
                }
                if (item.State is InstallState.Installed or InstallState.UpdateAvailable)
                {
                    var on = StoreUi.IsEnabled(e.Id);
                    // Right after install the "Enable now" offer below is the one switch.
                    if (_offerEnableId != e.Id && item.BlockedReason == null)
                    {
                    AddButton(on ? "Disable" : "Enable", primary: item.State == InstallState.Installed, bxa, 140, () =>
                    {
                        StoreUi.SetEnabled(e.Id, !on);
                        _message = (on ? "Disabled. " : "Enabled. ") + StoreUi.RestartNote;
                        _messageIsError = false;
                        _offerEnableId = null;
                        _ui.Emit(new { type = "getState" });
                        BuildDetails();
                    });
                    bxa += 152;
                    }
                    if (StoreUi.OpenableTools().Contains(e.Id))
                    {
                        Button openTool = null!;
                        openTool = AddButton("Open", primary: true, bxa, 140, () => _ui.OpenTool(openTool, e.Id));
                        bxa += 152;
                    }
                    AddButton("Uninstall", primary: false, bxa, 140, () =>
                    {
                        _mode = Mode.ConfirmRemove;
                        BuildDetails();
                        FocusFirst();
                    }).Enabled = !busyOther;
                }
                if (busyOther)
                {
                    y += 50;
                    AddText($"{_job!.Verb} {_job.Name}… one download at a time.", NativeTheme.MakeNunito(14),
                        Color.FromArgb(170, NativeTheme.Sand), 4);
                }
                else if (item.State != InstallState.Incompatible)
                {
                    y += 54;
                }
            }

            if (_offerEnableId == e.Id && !running)
            {
                AddText("Installed. Turn it on now?", NativeTheme.MakeNunito(16, extraBold: true), NativeTheme.Ok, 6);
                AddButton("Enable now", primary: true, x, 160, () =>
                {
                    StoreUi.SetEnabled(e.Id, true);
                    _offerEnableId = null;
                    _message = "Enabled. " + StoreUi.RestartNote;
                    _messageIsError = false;
                    _ui.Emit(new { type = "getState" });
                    BuildDetails();
                    FocusFirst();
                });
                AddButton("Not now", primary: false, x + 172, 140, () =>
                {
                    _offerEnableId = null;
                    _message = "Installed, not enabled. Turn it on later from Installed.";
                    _messageIsError = false;
                    BuildDetails();
                    FocusFirst();
                });
                y += 50;
                AddText(StoreUi.RestartNote, NativeTheme.MakeNunito(13), Color.FromArgb(160, NativeTheme.Sand), 6);
            }

            if (_message != null)
                AddText(_message, NativeTheme.MakeNunito(15), _messageIsError ? NativeTheme.Danger : NativeTheme.Ok, 6);
            if (_mode == Mode.Details && StoreUi.Details(item) is { } howTo)
                _details.Controls.Add(new ModTextView(howTo, new Point(x, y + 10), w));

            FinishDetails(focusedText, preferPrimary: false, hadFocus);
        }

        static void ClearDisposing(Control parent)
        {
            var old = parent.Controls.Cast<Control>().ToArray();
            parent.Controls.Clear();
            foreach (var c in old) c.Dispose();
        }

        void FinishDetails(string? focusedText, bool preferPrimary, bool hadFocus)
        {
            _details.Controls.Add(new Panel
            {
                Location = new Point(0, _details.Controls.Cast<Control>().Max(c => c.Bottom) + 4),
                Size = new Size(1, 8),
                BackColor = Color.Transparent,
            });
            _details.ResumeLayout();
            SuppressHorizontalScroll(_details);
            if (!hadFocus && !preferPrimary) return;
            var buttons = _details.Controls.OfType<Button>().Where(b => b.Enabled).ToList();
            var target = (preferPrimary ? null : buttons.FirstOrDefault(b => b.Text == focusedText))
                         ?? buttons.FirstOrDefault(b => b.Tag as string == "primary")
                         ?? buttons.FirstOrDefault();
            target?.Focus();
        }

        void RequestInstall(StoreItem item)
        {
            if (_job is { Done: false }) return;
            if (!StoreUi.NoticeAccepted)
            {
                _mode = Mode.Notice;
                BuildDetails();
                return;
            }
            BeginJob(item);
        }

        void BeginJob(StoreItem item)
        {
            _message = null;
            _offerEnableId = null;
            _job = StoreUi.Start(item, job =>
            {
                try { _ui.BeginInvoke(() => OnJobDone(job)); }
                catch (InvalidOperationException) { /* launcher closed */ }
            });
            _tick.Start();
            BuildDetails();
            FocusFirst();
        }

        void UpdateProgress()
        {
            if (_job == null || _bar == null || _barText == null || _disposed) return;
            _bar.Value = (float)_job.Progress;
            _barText.Text = $"{_job.Verb}  {_job.Progress * 100:0}%";
        }

        void OnJobDone(StoreJob job)
        {
            if (_disposed) return;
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
            _ui.Emit(new { type = "getState" });
            if (_mode is Mode.Details && _selected?.Entry.Id == job.Id)
                BuildDetails();
            _ = LoadAsync(refresh: false);
        }

        void Uninstall(StoreItem item)
        {
            var r = ModStore.Uninstall(item.Entry.Id);
            _mode = Mode.Details;
            if (r.Error == null && r.Value)
            {
                if (StoreUi.IsEnabled(item.Entry.Id)) StoreUi.SetEnabled(item.Entry.Id, false);
                _message = "Removed.";
                _messageIsError = false;
                _ui.Emit(new { type = "getState" });
                _ = LoadAsync(refresh: false);
            }
            else
            {
                _message = r.Error ?? "Could not remove the mod.";
                _messageIsError = true;
            }
            _offerEnableId = null;
            BuildDetails();
            FocusFirst();
        }

        /// <summary>Installed tab "Update" badge: jump straight to the details.</summary>
        public void OpenById(string id)
        {
            var item = StoreUi.Find(id) ?? _items?.FirstOrDefault(i => i.Entry.Id == id);
            if (item == null) return;
            _showTab(ModsPageStore);
            OpenDetails(item);
        }
    }

    /// <summary>One store entry in the list: focusable, Enter/Cross opens the details.</summary>
    sealed class StoreRowButton : Button
    {
        public StoreItem Item { get; }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Image? Icon { get; set; }
        readonly bool _running;
        readonly Font _nameFont = NativeTheme.MakeNunito(17, extraBold: true);
        readonly Font _subFont = NativeTheme.MakeNunito(13);
        readonly Font _badgeFont = NativeTheme.MakeNunito(11, extraBold: true);
        readonly Font _letterFont = NativeTheme.MakeBungee(20);
        bool _hover;

        public StoreRowButton(StoreItem item, Image? icon, bool running)
        {
            Item = item;
            Icon = icon;
            _running = running;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Text = item.Entry.Name;
            AccessibleName = $"{item.Entry.Name} by {item.Entry.Author}";
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var e = Item.Entry;
            var hot = Focused || _hover;
            using (var bg = new SolidBrush(hot ? Color.FromArgb(48, 30, 18) : Color.FromArgb(28, 18, 14)))
                g.FillRectangle(bg, ClientRectangle);
            using (var pen = new Pen(Focused ? NativeTheme.Wumpa : Color.FromArgb(55, 255, 180, 80), Focused ? 2f : 1f))
                g.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);

            // Icon or letter tile
            var icon = new Rectangle(12, (Height - 52) / 2, 52, 52);
            if (Icon != null)
            {
                g.DrawImage(Icon, icon);
            }
            else
            {
                using var tile = new SolidBrush(Color.FromArgb(70, 40, 14));
                g.FillRectangle(tile, icon);
                TextRenderer.DrawText(g, e.Name.Length > 0 ? e.Name[..1].ToUpperInvariant() : "?", _letterFont, icon,
                    NativeTheme.Wumpa, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            // Right badges
            var bx = Width - 12;
            void Badge(string text, Color back)
            {
                var size = TextRenderer.MeasureText(g, text, _badgeFont, Size.Empty, TextFormatFlags.NoPadding);
                var r = new Rectangle(bx - size.Width - 14, 12, size.Width + 14, 22);
                using var b = new SolidBrush(back);
                g.FillRectangle(b, r);
                TextRenderer.DrawText(g, text, _badgeFont, r, NativeTheme.Sand,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                bx = r.Left - 6;
            }
            if (_running) Badge("DOWNLOADING", Color.FromArgb(150, 90, 10));
            else if (StoreUi.StateLabel(Item) is { Length: > 0 } st)
                Badge(st.ToUpperInvariant(), Item.State switch
                {
                    _ when Item.BlockedReason != null => Color.FromArgb(150, 40, 20),
                    InstallState.UpdateAvailable => Color.FromArgb(180, 100, 0),
                    InstallState.Incompatible => Color.FromArgb(70, 60, 60),
                    _ => Color.FromArgb(40, 90, 50),
                });
            if (StoreUi.RunsCode(e)) Badge("RUNS CODE", Color.FromArgb(150, 40, 20));

            var tx = icon.Right + 14;
            var nameColor = Item.State == InstallState.Incompatible ? Color.FromArgb(150, NativeTheme.Sand) : NativeTheme.Sand;
            TextRenderer.DrawText(g, e.Name, _nameFont, new Rectangle(tx, 10, Math.Max(40, bx - tx - 8), 28), nameColor,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            var sub = $"{e.Author}  ·  v{e.Version}  ·  {StoreUi.FormatSize(e.SizeBytes)}  ·  {StoreUi.CategoryTitle(e.Category)}  —  {e.Description}";
            TextRenderer.DrawText(g, sub, _subFont, new Rectangle(tx, 42, Width - tx - 14, 22), Color.FromArgb(160, NativeTheme.Sand),
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _nameFont.Dispose();
                _subFont.Dispose();
                _badgeFont.Dispose();
                _letterFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    sealed class StoreProgressBar : Control
    {
        float _value;

        public StoreProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            TabStop = false;
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public float Value
        {
            get => _value;
            set { _value = Math.Clamp(value, 0f, 1f); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var track = new SolidBrush(Color.FromArgb(30, 20, 12)))
                g.FillRectangle(track, ClientRectangle);
            var fill = new Rectangle(0, 0, (int)(Width * _value), Height);
            if (fill.Width > 0)
            {
                using var br = new LinearGradientBrush(new Rectangle(0, 0, Width, Height), NativeTheme.WumpaHot, NativeTheme.Wumpa, 90f);
                g.FillRectangle(br, fill);
            }
            using var pen = new Pen(Color.FromArgb(140, 255, 200, 120));
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    sealed class BadgeLabel : Label
    {
        public BadgeLabel(string text, Color back, Color fore)
        {
            Text = text;
            BackColor = back;
            ForeColor = fore;
            Font = NativeTheme.MakeNunito(12, extraBold: true);
            AutoSize = true;
            Padding = new Padding(8, 3, 8, 3);
            UseMnemonic = false;
        }
    }
}
