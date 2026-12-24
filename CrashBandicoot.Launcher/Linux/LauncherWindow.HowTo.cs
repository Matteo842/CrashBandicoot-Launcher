using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RecompOne.Runtime.Modding.StoreFront;
using static CrashBandicoot.Launcher.Linux.LinuxTheme;

namespace CrashBandicoot.Launcher.Linux;

// "How to use": the README.md of a mod, same as the Windows NativeLauncherUi.HowTo.cs.
sealed partial class LauncherWindow
{
    /// <summary>The text of one installed mod, in place of the Installed list.</summary>
    sealed class HowToPage
    {
        readonly Action _navChanged;
        readonly Action _closed;
        readonly StackPanel _body = new() { Margin = new Thickness(0, 0, 14, 8) };
        readonly ScrollViewer _scroll;

        public Control Root => _scroll;
        public readonly List<Control> Nav = [];

        public HowToPage(Action navChanged, Action closed)
        {
            _navChanged = navChanged;
            _closed = closed;
            _scroll = new ScrollViewer
            {
                Content = _body,
                IsVisible = false,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(28, 0, 14, 0),
            };
        }

        public void Open(string name, string text)
        {
            _body.Children.Clear();
            Nav.Clear();
            var back = new ThemeButton("Installed", primary: false, width: 120) { Height = 34 };
            back.Click += (_, _) => Close();
            var title = new TextBlock
            {
                Text = name,
                FontFamily = Bungee,
                FontSize = 20,
                Foreground = Brush(Wumpa),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 0, 0),
            };
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Children = { back, title } };
            DockPanel.SetDock(back, Dock.Left);
            var view = new ModTextControl(text);
            _body.Children.Add(top);
            _body.Children.Add(view);
            Nav.AddRange([back, view]);
            _scroll.IsVisible = true;
            _scroll.ScrollToHome();
            _navChanged();
            Dispatcher.UIThread.Post(() => FocusNav(view), DispatcherPriority.Loaded);
        }

        /// <summary>Escape / Circle / the button: back to the list. False when no text is open.</summary>
        public bool Close()
        {
            if (!_scroll.IsVisible) return false;
            _scroll.IsVisible = false;
            _body.Children.Clear();
            Nav.Clear();
            _closed();
            return true;
        }
    }
}

/// <summary>
/// The text in its own frame, with its author line, so it cannot pass for a message of the launcher.
/// Up/Down go through its links and scroll the page, Enter / Cross opens the chosen link.
/// </summary>
sealed class ModTextControl : ThemeControl, INavItem
{
    const double Pad = 16, HeadHeight = 60;
    static readonly Typeface CodeFace = new(new FontFamily("Consolas, DejaVu Sans Mono, Liberation Mono, Menlo, monospace"));

    readonly IReadOnlyList<ModTextBlock> _blocks;
    ModTextLayout? _layout;
    double _width;
    int _link = -1, _hover = -1;

    public ModTextControl(string text)
    {
        _blocks = ModText.Parse(text);
        Cursor = Cursor.Default;
        AutomationProperties.SetName(this, ModText.Title);
        AutomationProperties.SetHelpText(this, string.Join('\n', _blocks.Select(b => string.Concat(b.Spans.Select(s => s.Text)))));
        // The default jumps to the top of a text longer than the page: ShowSome does it instead.
        AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        Tapped += (_, e) =>
        {
            if (LinkAt(e.GetPosition(this)) is >= 0 and var at) ModText.OpenLink(_layout!.Links[at].Url);
        };
        LostFocus += (_, _) => { _link = -1; InvalidateVisual(); };
    }

    static (Typeface Face, double Size) FontOf(ModTextStyle s) => s switch
    {
        ModTextStyle.Bold => (NunitoBoldFace, 16),
        ModTextStyle.Code => (CodeFace, 14.5),
        ModTextStyle.Heading1 => (NunitoBoldFace, 21),
        ModTextStyle.Heading2 => (NunitoBoldFace, 19),
        ModTextStyle.Heading3 => (NunitoBoldFace, 17),
        _ => (NunitoFace, 16),
    };

    static FormattedText Shape(string text, ModTextStyle style, IBrush brush)
    {
        var (face, size) = FontOf(style);
        return Text(text, face, size, brush);
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsInfinity(available.Width) ? 600 : available.Width;
        if (_layout == null || Math.Abs(width - _width) > 0.5)
        {
            _width = width;
            _layout = new ModTextLayout(_blocks, (float)(width - Pad * 2), 1,
                (t, s) => (float)Shape(t, s, Brushes.White).WidthIncludingTrailingWhitespace,
                s => (float)Math.Ceiling(FontOf(s).Size * 1.5));
        }
        return new Size(width, HeadHeight + Math.Ceiling(_layout.Height) + Pad);
    }

    ScrollViewer? Page => this.FindAncestorOfType<ScrollViewer>();

    double TopIn(ScrollViewer page) => this.TranslatePoint(default, page)?.Y ?? 0;

    /// <summary>Up/Down on the focused text. False at its end: the focus goes on.</summary>
    public bool Step(bool down)
    {
        if (_layout == null || Page is not { } page) return false;
        var (link, scroll, leave) = _layout.Step(down, _link, (float)-(TopIn(page) + HeadHeight), (float)page.Viewport.Height);
        if (leave) return false;
        _link = link;
        if (scroll != 0) page.Offset = page.Offset.WithY(page.Offset.Y + scroll);
        InvalidateVisual();
        return true;
    }

    /// <summary>The focus came here: scroll only when almost nothing of the text is on screen.</summary>
    public void ShowSome()
    {
        if (Page is not { } page) return;
        double top = TopIn(page), height = page.Viewport.Height;
        if (top > height - 90) page.Offset = page.Offset.WithY(page.Offset.Y + top - height / 3);
        else if (top + Bounds.Height < 60) page.Offset = page.Offset.WithY(page.Offset.Y + top + Bounds.Height - height);
    }

    public void Activate()
    {
        if (_layout != null && _link >= 0) ModText.OpenLink(_layout.Links[_link].Url);
    }

    int LinkAt(Point p) => _layout?.LinkAt((float)(p.X - Pad), (float)(p.Y - HeadHeight)) ?? -1;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Hover(LinkAt(e.GetPosition(this)));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Hover(-1);
    }

    void Hover(int link)
    {
        if (link == _hover) return;
        _hover = link;
        Cursor = link >= 0 ? HandCursor : Cursor.Default;
        InvalidateVisual();
    }

    public override void Render(DrawingContext g)
    {
        var r = new Rect(Bounds.Size);
        g.FillRectangle(Brush(Color.FromRgb(18, 14, 12)), r);
        g.DrawRectangle(null, IsFocused ? new Pen(Brush(Wumpa), 2) : new Pen(Brush(80, 255, 180, 80)), r.Deflate(IsFocused ? 1 : 0.5));
        g.DrawText(Text(ModText.Title, NunitoBoldFace, 17, Brush(Wumpa)), new Point(Pad, 9));
        g.DrawText(Text(ModText.Byline, NunitoFace, 13, Brush(150, Sand)), new Point(Pad, 33));
        if (_layout == null) return;

        foreach (var b in _layout.CodeBoxes)
            g.FillRectangle(Brush(Color.FromRgb(34, 28, 24)), new Rect(Pad + b.X, HeadHeight + b.Y, b.Width, b.Height));
        IBrush sand = Brush(Sand), code = Brush(Color.FromRgb(205, 214, 190)), link = Brush(WumpaHot), night = Brush(Color.FromRgb(6, 16, 24));
        foreach (var run in _layout.Runs)
        {
            bool hot = run.Link >= 0 && (run.Link == _link || run.Link == _hover);
            var box = new Rect(Pad + run.X, HeadHeight + run.Y, run.Width, run.Height);
            if (hot) g.FillRectangle(link, box);
            var brush = run.Link >= 0 ? hot ? night : link : run.Style == ModTextStyle.Code ? code : sand;
            var text = Shape(run.Text, run.Style, brush);
            g.DrawText(text, new Point(box.X, box.Y + (box.Height - text.Height) / 2));
            if (run.Link >= 0) g.DrawLine(new Pen(brush), box.BottomLeft - new Point(0, 3), box.BottomRight - new Point(0, 3));
        }
    }
}
