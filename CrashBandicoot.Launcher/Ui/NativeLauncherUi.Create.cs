using System.Diagnostics;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.Launcher.Ui;

// Mods sheet → Create tab (3.0): make a mod folder, pack it for the store, open the submission form.
// Logic and texts are in ModCreator (shared with the Avalonia launcher); this file only draws them.
// The page is one scrolling column; the controls stay alive, so typing never loses focus.
public sealed partial class NativeLauncherUi
{
    /// <summary>Kept for the launcher's run: closing the sheet does not lose what was typed.</summary>
    readonly ModCreator _creator = new();

    sealed class CreateView
    {
        const int X = 12;
        const int LabelWidth = 110;

        readonly NativeLauncherUi _ui;
        readonly Action _modsChanged;
        readonly ModCreator _m;
        public readonly DoubleBufferedPanel Root;

        readonly TextBox _name, _id, _author, _version, _outFolder;
        readonly ComboBox _kind, _mod;
        readonly Button _create, _openCreated, _browseMod, _browseOut, _pack, _showZip, _form;
        readonly NoteList _createNotes, _packNotes;
        // Top to bottom: each entry places its controls at y and returns the next y.
        readonly List<Func<int, int, int>> _rows = [];
        bool _syncing;

        public CreateView(NativeLauncherUi ui, Action modsChanged)
        {
            _ui = ui;
            _modsChanged = modsChanged;
            _m = ui._creator;
            Root = new DoubleBufferedPanel { BackColor = Color.Transparent, AutoScroll = true, Visible = false };
            Root.HorizontalScroll.Maximum = 0;

            Heading(ModCreator.CreateTitle, ModCreator.CreateText);
            _name = Box(64);
            _id = Box(64);
            _author = Box(64);
            _kind = Combo();
            _kind.Items.AddRange([.. ModCreator.KindLabels]);
            Field("Name", _name, 380);
            Field("Id", _id, 380);
            Field("Author", _author, 380);
            Field("Type", _kind, 380);
            _create = Btn("Create", primary: true, 160, Create);
            _openCreated = Btn("Open folder", primary: false, 160, () => OpenPath(_m.CreatedFolder, select: false));
            Buttons(_create, _openCreated);
            _createNotes = new NoteList(this);
            Gap(14);

            Heading(ModCreator.PackTitle, ModCreator.PackText);
            _mod = Combo();
            _browseMod = Btn("Other folder…", primary: false, 150, BrowseMod, small: true);
            Field("Mod", _mod, 380, _browseMod);
            _version = Box(40);
            Field("Version", _version, 150);
            _outFolder = Box(0);
            _outFolder.ReadOnly = true;
            _outFolder.TabStop = false;
            _browseOut = Btn("Choose…", primary: false, 150, () => BrowseOut(), small: true);
            Field("Save to", _outFolder, 380, _browseOut);
            _pack = Btn("Pack", primary: true, 160, Pack);
            _showZip = Btn("Show in folder", primary: false, 170, () => OpenPath(_m.ZipPath, select: true));
            Buttons(_pack, _showZip);
            _packNotes = new NoteList(this);
            Gap(14);

            Heading(ModCreator.PublishTitle, ModCreator.PublishText);
            _form = Btn("Open the submission form", primary: true, 270, () => OpenPath(ModCreator.SubmitUrl, select: false));
            Buttons(_form);
            Gap(8);

            _name.TextChanged += (_, _) =>
            {
                if (_syncing) return;
                _m.Name = _name.Text;
                _syncing = true;
                _id.Text = _m.Id;
                _syncing = false;
            };
            _id.TextChanged += (_, _) => { if (!_syncing) _m.Id = _id.Text; };
            _author.TextChanged += (_, _) => { if (!_syncing) _m.Author = _author.Text; };
            _version.TextChanged += (_, _) => { if (!_syncing) _m.Version = _version.Text; };
            _kind.SelectedIndexChanged += (_, _) => { if (!_syncing) _m.Kind = _kind.SelectedIndex; };
            _mod.SelectedIndexChanged += (_, _) =>
            {
                if (_syncing || _m.Choices.Count == 0 || _mod.SelectedIndex == _m.Selected) return;
                _m.Select(_mod.SelectedIndex);
                Sync();
            };
            Root.Resize += (_, _) => LayoutView();
            _m.PackDone = () =>
            {
                try { _ui.BeginInvoke(OnPackDone); }
                catch (InvalidOperationException) { /* launcher closed */ }
            };
        }

        // ---- State → controls ----

        /// <summary>The tab was opened: mods may have come or gone since the last time.</summary>
        public void Open()
        {
            if (!_m.Packing) _m.RefreshChoices();
            Sync();
        }

        void Sync()
        {
            if (Root.IsDisposed) return;
            _syncing = true;
            Set(_name, _m.Name);
            Set(_id, _m.Id);
            Set(_author, _m.Author);
            Set(_version, _m.Version);
            _kind.SelectedIndex = _m.Kind;
            var labels = _m.Choices.Count == 0 ? [ModCreator.NoChoices] : _m.Choices.Select(c => c.Label).ToArray();
            if (!_mod.Items.Cast<string>().SequenceEqual(labels))
            {
                _mod.Items.Clear();
                _mod.Items.AddRange([.. labels]);
            }
            _mod.SelectedIndex = Math.Max(0, _m.Selected);
            _syncing = false;

            _outFolder.Text = _m.OutFolder.Length > 0 ? _m.OutFolder : ModCreator.NoOutFolder;
            _openCreated.Visible = _m.CreatedFolder != null;
            _showZip.Visible = _m.ZipPath != null;
            _pack.Text = _m.Packing ? ModCreator.PackBusy : "Pack";
            // Greyed, not hidden, while a pack runs; the button that has focus keeps it.
            _mod.Enabled = _version.Enabled = _browseMod.Enabled = _browseOut.Enabled = !_m.Packing;
            _createNotes.Show(_m.CreateNotes);
            _packNotes.Show(_m.PackNotes);
            LayoutView();
        }

        static void Set(TextBox box, string text)
        {
            if (box.Text != text) box.Text = text;
        }

        // ---- Actions ----

        void Create()
        {
            if (_m.Create())
            {
                _modsChanged();
                Sync();
                _openCreated.Focus();
            }
            else
            {
                Sync();
            }
            _createNotes.Reveal();
        }

        void BrowseMod()
        {
            if (PickFolder("Choose the folder of the mod (the one with mod.json)", RecompOne.Runtime.AppPaths.ModsDir) is not { } dir) return;
            _m.AddFolder(dir);
            Sync();
        }

        bool BrowseOut()
        {
            if (PickFolder("Choose where to save the zip", _m.OutFolder) is not { } dir) return false;
            _m.OutFolder = dir;
            Sync();
            return true;
        }

        void Pack()
        {
            if (_m.Packing) return;
            if (_m.OutFolder.Length == 0 && _m.Current != null && !BrowseOut()) return;
            _m.StartPack();
            Sync();
        }

        void OnPackDone()
        {
            _modsChanged();   // the version in the Installed list may be new
            if (Root.IsDisposed) return;
            _m.RefreshChoices();
            Sync();
            _packNotes.Reveal();
        }

        string? PickFolder(string title, string start)
        {
            using var dlg = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = true };
            if (Directory.Exists(start)) dlg.InitialDirectory = start;
            return dlg.ShowDialog(_ui) == DialogResult.OK ? dlg.SelectedPath : null;
        }

        static void OpenPath(string? target, bool select)
        {
            if (target == null) return;
            try
            {
                Process.Start(select && File.Exists(target)
                    ? new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"")
                    : new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
            }
            catch { /* folder gone or no browser */ }
        }

        // ---- Layout ----

        public void LayoutView()
        {
            if (Root.ClientSize.Width < 50) return;
            Root.SuspendLayout();
            var w = Math.Max(240, Root.Width - X * 2 - SystemInformation.VerticalScrollBarWidth - 2);
            var y = 4 + Root.AutoScrollPosition.Y;   // children move with the scroll position
            foreach (var row in _rows) y = row(y, w);
            Root.ResumeLayout();
            SuppressHorizontalScroll(Root);
        }

        static int PlaceText(Label l, int x, int y, int w)
        {
            l.Location = new Point(x, y);
            l.Size = new Size(w, Math.Max(20, l.GetPreferredSize(new Size(w, 0)).Height));
            return l.Bottom;
        }

        Label Text(string text, Font font, Color color)
        {
            var l = new Label { Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent, UseMnemonic = false };
            Root.Controls.Add(l);
            return l;
        }

        void Heading(string title, string text)
        {
            var t = Text(title, NativeTheme.MakeBungee(20), NativeTheme.Wumpa);
            var p = Text(text, NativeTheme.MakeNunito(15), Color.FromArgb(210, NativeTheme.Sand));
            _rows.Add((y, w) => PlaceText(p, X, PlaceText(t, X, y, w) + 4, w) + 12);
        }

        void Field(string label, Control c, int width, Button? button = null)
        {
            var l = Text(label, NativeTheme.MakeNunito(15, extraBold: true), NativeTheme.Sand);
            l.TextAlign = ContentAlignment.MiddleLeft;
            c.AccessibleName = label;
            Root.Controls.Add(c);
            if (button != null) Root.Controls.Add(button);
            _rows.Add((y, w) =>
            {
                l.Bounds = new Rectangle(X, y, LabelWidth, 34);
                var left = X + LabelWidth;
                var room = w - LabelWidth - (button == null ? 0 : button.Width + 12);
                c.Bounds = new Rectangle(left, y + 2, Math.Max(100, Math.Min(width, room)), c.Height);
                if (button != null) button.Location = new Point(c.Right + 12, y);
                return y + 42;
            });
        }

        void Buttons(params Button[] buttons)
        {
            foreach (var b in buttons) Root.Controls.Add(b);
            _rows.Add((y, _) =>
            {
                var bx = X;
                foreach (var b in buttons)
                {
                    b.Location = new Point(bx, y + 4);
                    bx = b.Right + 12;
                }
                return y + 56;
            });
        }

        void Gap(int height) => _rows.Add((y, _) => y + height);

        // ---- Controls ----

        static TextBox Box(int max) => new()
        {
            Font = NativeTheme.MakeNunito(15),
            BackColor = Color.FromArgb(30, 20, 12),
            ForeColor = NativeTheme.Sand,
            BorderStyle = BorderStyle.FixedSingle,
            MaxLength = max,
        };

        static ComboBox Combo() => new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = NativeTheme.MakeNunito(15),
            BackColor = Color.FromArgb(30, 20, 12),
            ForeColor = NativeTheme.Sand,
            FlatStyle = FlatStyle.Flat,
        };

        Button Btn(string text, bool primary, int width, Action click, bool small = false)
        {
            var b = primary ? _ui.MakePrimaryBtn(text) : _ui.MakeGhostBtn(text);
            b.Size = new Size(width, small ? 34 : 42);
            if (small) b.Font = NativeTheme.MakeNunito(14, extraBold: true);
            b.Click += (_, _) => click();
            return b;
        }

        /// <summary>Feedback lines under a section; takes no room when empty.</summary>
        sealed class NoteList
        {
            readonly CreateView _view;
            readonly List<Label> _labels = [];
            IReadOnlyList<Note> _shown = [];

            public NoteList(CreateView view)
            {
                _view = view;
                view._rows.Add((y, w) =>
                {
                    foreach (var l in _labels) y = PlaceText(l, X, y, w) + 4;
                    return y;
                });
            }

            /// <summary>Scroll until the lines can be read.</summary>
            public void Reveal()
            {
                if (_labels.Count == 0) return;
                _view.Root.ScrollControlIntoView(_labels[^1]);
                _view.Root.ScrollControlIntoView(_labels[0]);   // small window: the first line matters most
            }

            public void Show(IReadOnlyList<Note> notes)
            {
                if (ReferenceEquals(notes, _shown)) return;
                _shown = notes;
                foreach (var l in _labels)
                {
                    _view.Root.Controls.Remove(l);
                    l.Dispose();
                }
                _labels.Clear();
                foreach (var n in notes)
                    _labels.Add(_view.Text(n.Text, NativeTheme.MakeNunito(15, extraBold: n.Tone != NoteTone.Info), n.Tone switch
                    {
                        NoteTone.Ok => NativeTheme.Ok,
                        NoteTone.Warning => NativeTheme.WumpaHot,
                        NoteTone.Error => NativeTheme.Danger,
                        _ => Color.FromArgb(190, NativeTheme.Sand),
                    }));
            }
        }
    }
}
