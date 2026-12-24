using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Text.Method;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.AndroidRuntime;

// "How to use": the README.md of a mod, in the Store details and for installed mods. ModText gives
// plain blocks; here they become spans of one TextView, in a frame with the author line.
static partial class ModsDialog
{
    sealed partial class Controller
    {
        /// <summary>The text of one installed mod, in its own window over the list.</summary>
        void ShowHowTo(string name, string text)
        {
            var dialog = new Dialog(_activity);
            dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
            var root = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
            root.SetPadding(Dp(22), Dp(15), Dp(22), Dp(15));
            root.Background = RoundedBackground(Card, Color.Argb(170, 255, 176, 32), Dp(1), Dp(3));
            var title = Text(name.ToUpperInvariant(), 16, Wumpa, _displayFont);
            title.SetSingleLine(true);
            title.Ellipsize = TextUtils.TruncateAt.End;
            root.AddView(title, Margin(bottom: 8));
            var scroll = new ScrollView(_activity);
            scroll.AddView(HowToView(text));
            root.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
            var back = Button("BACK", primary: false);
            back.Click += (_, _) => dialog.Dismiss();
            root.AddView(back, new LinearLayout.LayoutParams(Dp(140), Dp(38)) { TopMargin = Dp(8), Gravity = GravityFlags.CenterHorizontal });

            dialog.SetContentView(root);
            dialog.DismissEvent += (_, _) => dialog.Dispose();
            AndroidGamepad.BindDialog(dialog);
            dialog.Show();
            ConfigureWindow(dialog, _activity, 0.78f,
                (int)((_activity.Resources?.DisplayMetrics?.HeightPixels ?? 900) * 0.89f), 0.78f);
            scroll.RequestFocus();   // the d-pad scrolls the text, then goes on to BACK
        }

        /// <summary>Title, author line and text in one frame.</summary>
        LinearLayout HowToView(string text)
        {
            var frame = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
            frame.SetPadding(Dp(12), Dp(8), Dp(12), Dp(12));
            frame.Background = RoundedBackground(Color.Rgb(18, 14, 12), Color.Argb(80, 255, 180, 80), Dp(1), Dp(2));
            frame.AddView(Text(ModText.Title, 13, Wumpa, _bodyBold));
            frame.AddView(Text(ModText.Byline, 10, Muted, _bodyFont), Margin(top: 2, bottom: 8));
            var view = Text("", 12, Sand, _bodyFont);
            view.SetText(Spans(ModText.Parse(text)), TextView.BufferType.Spannable);
            view.SetLineSpacing(0, 1.15f);
            view.MovementMethod = LinkMovementMethod.Instance;
            // Focusable, it would jump from link to link over the text between them.
            view.Focusable = false;
            view.SetHighlightColor(Color.Argb(90, 255, 176, 32));
            frame.AddView(view);
            return frame;
        }

        SpannableStringBuilder Spans(IReadOnlyList<ModTextBlock> blocks)
        {
            var sb = new SpannableStringBuilder();
            void Add(string text, params Java.Lang.Object[] spans)
            {
                int start = sb.Length();
                sb.Append(text);
                foreach (var s in spans) sb.SetSpan(s, start, sb.Length(), SpanTypes.ExclusiveExclusive);
            }
            ModTextBlock? before = null;
            foreach (var b in blocks)
            {
                if (before != null)
                {
                    sb.Append("\n");
                    if (b.Kind != ModTextKind.Item || before.Kind != ModTextKind.Item)
                        Add("\n", new RelativeSizeSpan(b.Kind == ModTextKind.Heading ? 0.8f : 0.45f));
                }
                before = b;
                int start = sb.Length();
                if (b.Kind == ModTextKind.Item) Add(b.Marker + "  ", new StyleSpan(TypefaceStyle.Bold));
                foreach (var s in b.Spans)
                {
                    if (s.Link != null) Add(s.Text, new HowToLink(_activity, s.Link));
                    else if (s.Code) Add(s.Text, new TypefaceSpan("monospace"), new ForegroundColorSpan(Color.Rgb(205, 214, 190)));
                    else if (s.Bold) Add(s.Text, new StyleSpan(TypefaceStyle.Bold));
                    else Add(s.Text);
                }
                void Whole(Java.Lang.Object span) => sb.SetSpan(span, start, sb.Length(), SpanTypes.ExclusiveExclusive);
                switch (b.Kind)
                {
                    case ModTextKind.Heading:
                        Whole(new RelativeSizeSpan(b.Level switch { 1 => 1.3f, 2 => 1.18f, _ => 1.06f }));
                        Whole(new StyleSpan(TypefaceStyle.Bold));
                        break;
                    case ModTextKind.Item:
                        Whole(new LeadingMarginSpanStandard(Dp(4 + 14 * b.Level), Dp(20 + 14 * b.Level)));
                        break;
                    case ModTextKind.Code:
                        Whole(new BackgroundColorSpan(Color.Rgb(34, 28, 24)));
                        Whole(new LeadingMarginSpanStandard(Dp(6)));
                        break;
                }
            }
            return sb;
        }
    }

    /// <summary>Opens the address it shows, on a tap only. Checked again before it opens.</summary>
    sealed class HowToLink(Activity activity, string url) : ClickableSpan
    {
        public override void OnClick(View widget)
        {
            if (ModText.SafeUrl(url) is not { } safe) return;
            try { activity.StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(safe))); }
            catch (ActivityNotFoundException) { /* no browser */ }
        }

        public override void UpdateDrawState(TextPaint ds)
        {
            ds.Color = Color.Rgb(255, 176, 32);
            ds.UnderlineText = true;
        }
    }
}
