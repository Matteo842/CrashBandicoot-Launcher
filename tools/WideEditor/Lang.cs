// The two interface languages. Both texts stand side by side where they are used:
// T("English", "Italiano"), or W(...) for a widget label. Never use them for anything
// that is saved or compared. tools/WideEditor.TextCheck finds texts without a pair.
global using static WideEditor.Lang;

namespace WideEditor;

static class Lang
{
    public const string English = "en", Italian = "it";

    public static bool IsItalian { get; private set; }

    public static string Code => IsItalian ? Italian : English;

    /// <summary>Anything that is not Italian is English.</summary>
    public static void Use(string? code) => IsItalian = code == Italian;

    public static string T(string en, string it) => IsItalian ? it : en;

    /// <summary>Label of an ImGui widget. ImGui makes the widget's id from its label, so the
    /// id is always the Italian text: a change of language keeps open panels and focus.</summary>
    public static string W(string en, string it) => $"{VisibleText(IsItalian ? it : en)}###{it}";

    /// <summary>The visible part of a label.</summary>
    public static string VisibleText(string label)
    {
        int hash = label.IndexOf("##", StringComparison.Ordinal);
        return hash < 0 ? label : label[..hash];
    }

    /// <summary>The part of a label that makes its id: after "###" when there is one.</summary>
    public static string IdOf(string label)
    {
        int hash = label.IndexOf("###", StringComparison.Ordinal);
        return hash < 0 ? label : label[(hash + 3)..];
    }
}
