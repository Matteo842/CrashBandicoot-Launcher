using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RecompOne.Runtime;
using RecompOne.Runtime.Modding.StoreFront;
using static CrashBandicoot.Launcher.Linux.LinuxTheme;

namespace CrashBandicoot.Launcher.Linux;

// Mods sheet → Create tab (3.0), same content as the Windows NativeLauncherUi.Create.cs.
// Logic and texts are in ModCreator; this file only shows them.
sealed partial class LauncherWindow
{
    /// <summary>Kept for the launcher's run: closing the sheet does not lose what was typed.</summary>
    readonly ModCreator _creator = new();

    sealed class CreatePage
    {
        const double LabelWidth = 110;

        readonly LauncherWindow _w;
        readonly Action _modsChanged;
        readonly ModCreator _m;
        public readonly ScrollViewer Root;
        public readonly List<Control> Nav = [];

        readonly StackPanel _body = new() { Margin = new Thickness(0, 0, 14, 8) };
        readonly TextBox _name, _id, _author, _version;
        readonly ComboBox _kind, _mod;
        readonly ThemeButton _openCreated, _browseMod, _browseOut, _pack, _showZip;
        readonly TextBlock _outFolder;
        readonly StackPanel _createNotes = new(), _packNotes = new();
        bool _syncing;

        public CreatePage(LauncherWindow w, Action modsChanged)
        {
            _w = w;
            _modsChanged = modsChanged;
            _m = w._creator;
            Root = new ScrollViewer
            {
                Content = _body,
                Margin = new Thickness(36, 0, 14, 0),
                IsVisible = false,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            };

            Heading(ModCreator.CreateTitle, ModCreator.CreateText);
            Field("Name", _name = Box(64));
            Field("Id", _id = Box(64));
            Field("Author", _author = Box(64));
            _kind = MakeCombo(ModCreator.KindLabels.Select((t, i) => (i, t)).ToArray(), _m.Kind);
            Field("Type", _kind);
            var create = Btn("Create", true, 160, Create);
            _openCreated = Btn("Open folder", false, 160, () => { if (_m.CreatedFolder is { } d) _w.OpenFolder(d); });
            _body.Children.Add(Row(create, _openCreated));
            _body.Children.Add(_createNotes);

            Heading(ModCreator.PackTitle, ModCreator.PackText, top: 22);
            _mod = MakeCombo([], 0);
            _browseMod = new ThemeButton("Other folder…", false, 150) { Height = 34 };
            _browseMod.Click += (_, _) => _ = BrowseModAsync();
            Field("Mod", _mod, _browseMod);
            Field("Version", _version = Box(40));
            _version.Width = 150;
            _version.HorizontalAlignment = HorizontalAlignment.Left;
            _outFolder = BodyText("", 15, 190);
            _outFolder.TextWrapping = TextWrapping.NoWrap;
            _outFolder.TextTrimming = TextTrimming.CharacterEllipsis;
            _outFolder.VerticalAlignment = VerticalAlignment.Center;
            _browseOut = new ThemeButton("Choose…", false, 150) { Height = 34 };
            _browseOut.Click += (_, _) => _ = BrowseOutAsync();
            Field("Save to", _outFolder, _browseOut);
            _pack = Btn("Pack", true, 160, () => _ = PackAsync());
            _showZip = Btn("Show in folder", false, 170, ShowZip);
            _body.Children.Add(Row(_pack, _showZip));
            _body.Children.Add(_packNotes);

            Heading(ModCreator.PublishTitle, ModCreator.PublishText, top: 22);
            _body.Children.Add(Row(Btn("Open the submission form", true, 270,
                () => _ = _w.Launcher.LaunchUriAsync(new Uri(ModCreator.SubmitUrl)))));

            _name.TextChanged += (_, _) =>
            {
                if (_syncing) return;
                _m.Name = _name.Text ?? "";
                _syncing = true;
                Set(_id, _m.Id);
                _syncing = false;
            };
            // Avalonia may raise TextChanged after Set returned: ModCreator ignores an unchanged id.
            _id.TextChanged += (_, _) => { if (!_syncing) _m.Id = _id.Text ?? ""; };
            _author.TextChanged += (_, _) => { if (!_syncing) _m.Author = _author.Text ?? ""; };
            _version.TextChanged += (_, _) => { if (!_syncing) _m.Version = _version.Text ?? ""; };
            _kind.SelectionChanged += (_, _) => { if (!_syncing && _kind.SelectedIndex >= 0) _m.Kind = _kind.SelectedIndex; };
            _mod.SelectionChanged += (_, _) =>
            {
                if (_syncing || _m.Choices.Count == 0 || _mod.SelectedIndex < 0 || _mod.SelectedIndex == _m.Selected) return;
                _m.Select(_mod.SelectedIndex);
                Sync();
            };
            _m.PackDone = () => Dispatcher.UIThread.Post(OnPackDone);
        }

        /// <summary>The tab was opened: mods may have come or gone since the last time.</summary>
        public void Open()
        {
            if (!_m.Packing) _m.RefreshChoices();
            Sync();
        }

        void Sync()
        {
            _syncing = true;
            Set(_name, _m.Name);
            Set(_id, _m.Id);
            Set(_author, _m.Author);
            Set(_version, _m.Version);
            _kind.SelectedIndex = _m.Kind;
            _mod.ItemsSource = _m.Choices.Count == 0 ? [ModCreator.NoChoices] : _m.Choices.Select(c => c.Label).ToArray();
            _mod.SelectedIndex = Math.Max(0, _m.Selected);
            _syncing = false;

            _outFolder.Text = _m.OutFolder.Length > 0 ? _m.OutFolder : ModCreator.NoOutFolder;
            _openCreated.IsVisible = _m.CreatedFolder != null;
            _showZip.IsVisible = _m.ZipPath != null;
            _pack.Caption = _m.Packing ? ModCreator.PackBusy : "Pack";
            _mod.IsEnabled = _version.IsEnabled = _browseMod.IsEnabled = _browseOut.IsEnabled = !_m.Packing;
            ShowNotes(_createNotes, _m.CreateNotes);
            ShowNotes(_packNotes, _m.PackNotes);
        }

        static void Set(TextBox box, string text)
        {
            if ((box.Text ?? "") != text) box.Text = text;
        }

        static void ShowNotes(StackPanel panel, IReadOnlyList<Note> notes)
        {
            panel.Children.Clear();
            foreach (var n in notes)
            {
                var t = BodyText(n.Text, 15, 190, bold: n.Tone != NoteTone.Info);
                t.Margin = new Thickness(0, 0, 0, 5);
                if (n.Tone != NoteTone.Info)
                    t.Foreground = Brush(n.Tone switch
                    {
                        NoteTone.Ok => Ok,
                        NoteTone.Warning => WumpaHot,
                        _ => Danger,
                    });
                panel.Children.Add(t);
            }
        }

        // ---- Actions ----

        void Create()
        {
            var made = _m.Create();
            if (made) _modsChanged();
            Sync();
            if (made) Dispatcher.UIThread.Post(() => FocusNav(_openCreated), DispatcherPriority.Loaded);
            Reveal(_createNotes);
        }

        /// <summary>Scroll until the lines can be read; the first one matters most.</summary>
        static void Reveal(StackPanel notes) => Dispatcher.UIThread.Post(() =>
        {
            notes.Children.LastOrDefault()?.BringIntoView();
            notes.Children.FirstOrDefault()?.BringIntoView();
        }, DispatcherPriority.Loaded);

        async Task BrowseModAsync()
        {
            if (await PickFolderAsync("Choose the folder of the mod (the one with mod.json)", AppPaths.ModsDir) is not { } dir) return;
            _m.AddFolder(dir);
            Sync();
        }

        async Task<bool> BrowseOutAsync()
        {
            if (await PickFolderAsync("Choose where to save the zip", _m.OutFolder) is not { } dir) return false;
            _m.OutFolder = dir;
            Sync();
            return true;
        }

        async Task PackAsync()
        {
            if (_m.Packing) return;
            if (_m.OutFolder.Length == 0 && _m.Current != null && !await BrowseOutAsync()) return;
            _m.StartPack();
            Sync();
        }

        void OnPackDone()
        {
            if (TopLevel.GetTopLevel(Root) == null) return;   // sheet closed: Open() reads the result
            _modsChanged();   // the version in the Installed list may be new
            _m.RefreshChoices();
            Sync();
            Reveal(_packNotes);
        }

        async Task<string?> PickFolderAsync(string title, string start)
        {
            try
            {
                var from = Directory.Exists(start) ? await _w.StorageProvider.TryGetFolderFromPathAsync(start) : null;
                var picked = await _w.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = title,
                    AllowMultiple = false,
                    SuggestedStartLocation = from,
                });
                return picked.Count == 0 ? null : picked[0].TryGetLocalPath();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Launcher] folder picker failed: {ex.Message}");
                return null;
            }
        }

        void ShowZip()
        {
            if (_m.ZipPath is not { } zip) return;
            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                    psi.ArgumentList.Add("-R");
                    psi.ArgumentList.Add(zip);
                    using var _ = Process.Start(psi);
                    return;
                }
                catch (Exception ex) { Console.Error.WriteLine($"[Launcher] open -R failed: {ex.Message}"); }
            }
            _w.OpenFolder(Path.GetDirectoryName(zip)!);
        }

        // ---- Small builders ----

        void Heading(string title, string text, double top = 0)
        {
            _body.Children.Add(new TextBlock
            {
                Text = title,
                FontFamily = Bungee,
                FontSize = 20,
                Foreground = Brush(Wumpa),
                Margin = new Thickness(0, top, 0, 4),
            });
            var p = BodyText(text, 15, 210);
            p.Margin = new Thickness(0, 0, 0, 12);
            _body.Children.Add(p);
        }

        void Field(string label, Control c, ThemeButton? button = null)
        {
            var g = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions($"{LabelWidth},*,Auto"),
                Margin = new Thickness(0, 0, 0, 8),
                MinHeight = 34,
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = LabelWidth + 380 + (button == null ? 0 : button.Width + 12),
            };
            var l = BodyText(label, 15, 255, bold: true);
            l.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(l);
            Grid.SetColumn(c, 1);
            if (c is ComboBox)
            {
                c.Width = double.NaN;
                c.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            g.Children.Add(c);
            if (c is not TextBlock) Nav.Add(c);
            if (button != null)
            {
                button.Margin = new Thickness(12, 0, 0, 0);
                Grid.SetColumn(button, 2);
                g.Children.Add(button);
                Nav.Add(button);
            }
            _body.Children.Add(g);
        }

        static TextBox Box(int max) => new()
        {
            FontSize = 15,
            MinHeight = 34,
            MaxLength = max,
            Background = Brush(LinuxTheme.Field),
            Foreground = Brush(Sand),
            BorderBrush = Brush(140, 255, 200, 120),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        ThemeButton Btn(string text, bool primary, double width, Action click)
        {
            var b = new ThemeButton(text, primary, width);
            b.Click += (_, _) => click();
            Nav.Add(b);
            return b;
        }

        static StackPanel Row(params Control[] buttons)
        {
            var row = ButtonRow(buttons);
            row.Margin = new Thickness(0, 6, 0, 12);
            return row;
        }
    }
}
