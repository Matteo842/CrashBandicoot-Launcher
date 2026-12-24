using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.Launcher.Ui;

// "How to use": the README.md of a mod, in the Store details and for installed mods.
// The text is from strangers: ModText gives plain blocks, this only paints them. It sits in its own
// frame with its author line, so it cannot pass for a message of the launcher.
public sealed partial class NativeLauncherUi
{
    /// <summary>
    /// The text in its frame. One control for all of it, so a long text costs one window handle.
    /// With the focus on it, Up/Down go through its links and scroll the page, Enter opens the link.
    /// </summary>
    sealed class ModTextView : Control
    {
        const int Pad = 16, HeadHeight = 58;
        const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        static readonly Size Unbounded = new(int.MaxValue, int.MaxValue);

        readonly IReadOnlyList<ModTextBlock> _blocks;
        readonly Dictionary<ModTextStyle, Font> _fonts = new()
        {
            [ModTextStyle.Body] = NativeTheme.MakeNunito(16),
            [ModTextStyle.Bold] = MakeBold(16),
            [ModTextStyle.Code] = new Font("Consolas", 15, FontStyle.Regular, GraphicsUnit.Pixel),
            [ModTextStyle.Heading1] = MakeBold(21),
            [ModTextStyle.Heading2] = MakeBold(19),
            [ModTextStyle.Heading3] = MakeBold(17),
        };
        readonly Font _titleFont = NativeTheme.MakeNunito(17, extraBold: true);
        readonly Font _byFont = NativeTheme.MakeNunito(13);
        ModTextLayout _layout;
        int _link = -1, _hover = -1;

        public ModTextView(string text, Point location, int width)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(18, 14, 12);
            TabStop = true;
            _blocks = ModText.Parse(text);
            AccessibleName = ModText.Title;
            AccessibleRole = AccessibleRole.Document;
            AccessibleDescription = string.Join('\n', _blocks.Select(b => string.Concat(b.Spans.Select(s => s.Text))));
            Location = location;
            _layout = Fit(width);
        }

        // MakeNunito(extraBold) gives the normal weight (NativeTheme takes the last family by name), so
        // bold words would not stand out: ask for the heavy family by its name.
        static Font MakeBold(float size) => new(NativeTheme.FindFamily("ExtraBold") ?? NativeTheme.NunitoExtra,
            size, FontStyle.Regular, GraphicsUnit.Pixel);

        ModTextLayout Fit(int width)
        {
            var layout = new ModTextLayout(_blocks, width - Pad * 2, 1, Measure,
                s => _fonts[s].Height + (s == ModTextStyle.Code ? 2 : 3));
            Size = new Size(width, HeadHeight + (int)Math.Ceiling(layout.Height) + Pad);
            return layout;
        }

        // GDI may leave the space at the end of a text out of its width.
        float Measure(string text, ModTextStyle style) => text == " " ? Width2("a b", style) - Width2("ab", style) : Width2(text, style);

        int Width2(string text, ModTextStyle style) => TextRenderer.MeasureText(text, _fonts[style], Unbounded, Flags).Width;

        ScrollableControl? Page => Parent as ScrollableControl;

        /// <summary>Up/Down on the focused text. False at its end: the focus goes on.</summary>
        public bool Step(bool down)
        {
            if (Page is not { } page) return false;
            var (link, scroll, leave) = _layout.Step(down, _link, -(Top + HeadHeight), page.ClientSize.Height);
            if (leave) return false;
            _link = link;
            if (scroll != 0) ScrollPage(page, (int)scroll);
            Invalidate();
            return true;
        }

        static void ScrollPage(ScrollableControl page, int by) =>
            page.AutoScrollPosition = new Point(0, -page.AutoScrollPosition.Y + by);

        public void OpenSelected()
        {
            if (_link >= 0) ModText.OpenLink(_layout.Links[_link].Url);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Page is not { } page) return;
            int by = e.KeyCode switch
            {
                Keys.PageDown => page.ClientSize.Height - 60,
                Keys.PageUp => 60 - page.ClientSize.Height,
                Keys.Home => -1_000_000,
                Keys.End => 1_000_000,
                _ => 0,
            };
            if (by == 0) return;
            ScrollPage(page, by);
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { _link = -1; Invalidate(); base.OnLostFocus(e); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int over = _layout.LinkAt(e.X - Pad, e.Y - HeadHeight);
            if (over == _hover) return;
            _hover = over;
            Cursor = over >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = -1;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            int at = _layout.LinkAt(e.X - Pad, e.Y - HeadHeight);
            if (at >= 0) ModText.OpenLink(_layout.Links[at].Url);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var pen = new Pen(Focused ? NativeTheme.Wumpa : Color.FromArgb(80, 255, 180, 80), Focused ? 2f : 1f))
                g.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
            TextRenderer.DrawText(g, ModText.Title, _titleFont, new Point(Pad, 10), NativeTheme.Wumpa, Flags);
            TextRenderer.DrawText(g, ModText.Byline, _byFont, new Point(Pad, 32), Dim(0.6f), Flags);

            using (var code = new SolidBrush(Color.FromArgb(34, 28, 24)))
                foreach (var b in _layout.CodeBoxes)
                    g.FillRectangle(code, Pad + b.X, HeadHeight + b.Y, b.Width, b.Height);

            foreach (var r in _layout.Runs)
            {
                int y = HeadHeight + (int)r.Y;
                if (y + r.Height < e.ClipRectangle.Top || y > e.ClipRectangle.Bottom) continue;
                bool hot = r.Link >= 0 && (r.Link == _link || r.Link == _hover);
                var color = r.Link >= 0 ? hot ? NativeTheme.Night : NativeTheme.WumpaHot
                    : r.Style == ModTextStyle.Code ? Color.FromArgb(205, 214, 190) : NativeTheme.Sand;
                if (hot)
                    using (var back = new SolidBrush(NativeTheme.WumpaHot))
                        g.FillRectangle(back, Pad + r.X, y, r.Width, r.Height);
                TextRenderer.DrawText(g, r.Text, _fonts[r.Style], new Point(Pad + (int)r.X, y), color, Flags);
                if (r.Link >= 0)
                    using (var pen = new Pen(color))
                        g.DrawLine(pen, Pad + r.X, y + r.Height - 3, Pad + r.X + r.Width, y + r.Height - 3);
            }
        }

        // TextRenderer has no transparency: mix with the background.
        Color Dim(float a) => Color.FromArgb(
            (int)(BackColor.R + (NativeTheme.Sand.R - BackColor.R) * a),
            (int)(BackColor.G + (NativeTheme.Sand.G - BackColor.G) * a),
            (int)(BackColor.B + (NativeTheme.Sand.B - BackColor.B) * a));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var f in _fonts.Values) f.Dispose();
                _titleFont.Dispose();
                _byFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Scrolling page that does not jump to the top of a long text when the text gets the focus.</summary>
    sealed class TextPage : DoubleBufferedPanel
    {
        public TextPage()
        {
            AutoScroll = true;
            BackColor = Color.Transparent;
            HorizontalScroll.Maximum = 0;
        }

        protected override Point ScrollToControl(Control activeControl)
        {
            if (activeControl is not ModTextView text) return base.ScrollToControl(activeControl);
            var at = DisplayRectangle.Location;
            if (text.Top > ClientSize.Height - 90) at.Y -= text.Top - ClientSize.Height / 3;
            else if (text.Bottom < 60) at.Y += ClientSize.Height - text.Bottom;
            return at;
        }
    }

    /// <summary>"How to use" in a row of the Installed list, left of its other buttons. The name gives way.</summary>
    void AddHowToButton(Panel row, string id, Action open)
    {
        int left = row.Controls.Cast<Control>().Where(c => c is Button or BadgeLabel).Min(c => c.Left);
        var button = MakeGhostBtn(ModText.Title);
        button.Font = NativeTheme.MakeNunito(13, extraBold: true);
        button.Bounds = new Rectangle(left - 10 - 104, 8, 104, 30);
        button.Tag = "howto:" + id;
        button.Click += (_, _) => open();
        row.Controls.Add(button);
        foreach (var check in row.Controls.OfType<ThemeCheck>())
            check.Width = Math.Min(check.Width, Math.Max(60, button.Left - 8 - check.Left));
    }

    /// <summary>The text of one installed mod, over the Installed list.</summary>
    sealed class HowToPage
    {
        readonly NativeLauncherUi _ui;
        readonly Action _closed;
        public readonly TextPage Root = new() { Visible = false };
        string _name = "", _text = "";

        public HowToPage(NativeLauncherUi ui, Action closed)
        {
            _ui = ui;
            _closed = closed;
            Root.Resize += (_, _) => { if (IsOpen) Build(); };
        }

        public bool IsOpen { get; private set; }

        public void Open(string name, string text)
        {
            (_name, _text, IsOpen) = (name, text, true);
            Root.Visible = true;
            Build();
            Root.Controls.OfType<ModTextView>().First().Focus();
        }

        /// <summary>Circle / Esc / the button: back to the list. False when no text is open.</summary>
        public bool Close()
        {
            if (!IsOpen) return false;
            IsOpen = false;
            Root.Visible = false;
            _closed();
            return true;
        }

        int _builtWidth;

        void Build()
        {
            const int x = 12;
            int w = Math.Max(240, Root.Width - x * 2 - SystemInformation.VerticalScrollBarWidth - 2);
            if (w == _builtWidth && Root.Controls.Count > 0 && Root.Tag as string == _text) return;
            (_builtWidth, Root.Tag) = (w, _text);
            bool focus = Root.ContainsFocus;
            Root.SuspendLayout();
            foreach (var c in Root.Controls.Cast<Control>().ToArray()) c.Dispose();
            Root.AutoScrollPosition = Point.Empty;

            var back = _ui.MakeGhostBtn("◀  Installed");
            back.Font = NativeTheme.MakeNunito(14, extraBold: true);
            back.Bounds = new Rectangle(x, 4, 130, 34);
            back.Click += (_, _) => Close();
            var name = new Label
            {
                Text = _name,
                Font = NativeTheme.MakeBungee(20),
                ForeColor = NativeTheme.Wumpa,
                BackColor = Color.Transparent,
                Bounds = new Rectangle(x + 146, 4, Math.Max(40, w - 146), 34),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                UseMnemonic = false,
            };
            var view = new ModTextView(_text, new Point(x, 50), w);
            Root.Controls.AddRange([back, name, view, new Panel { Location = new Point(0, view.Bottom), Size = new Size(1, 12), BackColor = Color.Transparent }]);
            Root.ResumeLayout();
            SuppressHorizontalScroll(Root);
            if (focus) view.Focus();
        }
    }
}
