// Reads the editor's source code and finds every text on screen that is missing in one
// language: a literal outside T(...) / W(...), an empty half, halves that show different
// values, a widget whose id would change with the language.
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

static class TextScan
{
    // Same word in both languages.
    static readonly HashSet<string> SameInBoth = new(StringComparer.Ordinal)
    {
        "Crash Bandicoot", "English", "Italiano", "File", "Camera", "Texture", "auto", "mesh",
        "pitch", "yaw", "zoom", "Ctrl", "Shift", "Alt", "Esc", "bonus",
    };

    // Literals inside these calls are never shown: JSON fields, files, shaders, reflection, ids.
    static readonly HashSet<string> NotShown = new(StringComparer.Ordinal)
    {
        "GetProperty", "TryGetProperty", "WriteNumber", "WriteString", "WriteBoolean", "WriteStartArray",
        "GetMethod", "GetNestedType", "GetField", "Set", "Get", "V", "F", "Combine", "ChangeExtension", "Equals",
        "GetManifestResourceStream", "ReadFileWithoutOverlay", "EnumerateFiles", "IndexOf", "GetUniformLocation",
        "U", "HasFile", "FileOpen", "BeginChild", "ToString", "Invoke",
    };

    // The first argument of these is a widget label: ImGui makes the id from it.
    static readonly HashSet<string> Widgets = new(StringComparer.Ordinal)
    {
        "Begin", "BeginMenu", "MenuItem", "Button", "SmallButton", "Checkbox", "RadioButton", "Selectable",
        "SliderFloat", "SliderInt", "DragFloat", "DragFloat2", "DragFloat3", "DragInt", "InputFloat", "InputFloat3",
        "ColorEdit3", "Combo", "BeginCombo", "CollapsingHeader", "OpenPopup", "BeginPopup", "BeginPopupModal",
    };
    // Same, with the label as second argument.
    static readonly HashSet<string> IconWidgets = new(StringComparer.Ordinal)
        { "IconButton", "IconToggle", "IconTextButton", "PanelHeader" };

    static readonly HashSet<string> IgnoredFiles = new(StringComparer.Ordinal) { "Lang.cs", "AutoRepairs.cs", "IconArt.cs" };

    public static (int Pairs, List<string> Problems) Run(IEnumerable<(string Name, string Text)> files)
    {
        var problems = new List<string>();
        int pairs = 0;
        foreach (var (name, text) in files)
        {
            if (IgnoredFiles.Contains(name)) continue;
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            void Problem(SyntaxNode at, string what) =>
                problems.Add($"{name}:{at.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {what}");

            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                string method = MethodName(call);
                var args = call.ArgumentList.Arguments;
                if (IsPair(call))
                {
                    pairs++;
                    CheckPair(call, method, args, Problem);
                }
                int label = Widgets.Contains(method) ? 0 : IconWidgets.Contains(method) ? 1 : -1;
                if (label >= 0 && label < args.Count) CheckLabel(args[label].Expression, Problem);
            }

            foreach (var node in root.DescendantNodes().Where(IsText))
            {
                if (node.Ancestors().Any(a => a is AttributeSyntax or ConstantPatternSyntax or CaseSwitchLabelSyntax)) continue;
                if (node.Ancestors().OfType<InvocationExpressionSyntax>().Any(c => IsPair(c) || NotShown.Contains(MethodName(c)))) continue;
                if (node.Ancestors().OfType<BinaryExpressionSyntax>().FirstOrDefault() is { } cmp
                    && cmp.OperatorToken.Kind() is SyntaxKind.EqualsEqualsToken or SyntaxKind.ExclamationEqualsToken) continue;
                // Constants: icon glyphs, shaders, file names.
                if (node.Ancestors().OfType<FieldDeclarationSyntax>().FirstOrDefault() is { } field
                    && field.Modifiers.Any(SyntaxKind.ConstKeyword)) continue;
                string shown = Regex.Replace(Literal(node), "##.*", "", RegexOptions.Singleline);
                if (IsPathOrFormat(shown)) continue;
                foreach (var word in SameInBoth.OrderByDescending(w => w.Length))
                    shown = Regex.Replace(shown, $@"(?<!\p{{L}}){Regex.Escape(word)}(?!\p{{L}})", "");
                if (Regex.IsMatch(shown, @"\p{L}{2}")) Problem(node, $"text in one language only: {node}");
            }
        }
        return (pairs, problems);
    }

    static void CheckPair(InvocationExpressionSyntax call, string method, SeparatedSyntaxList<ArgumentSyntax> args,
        Action<SyntaxNode, string> problem)
    {
        if (args.Count != 2) { problem(call, $"{method} needs two texts"); return; }
        string en = Text(args[0].Expression), it = Text(args[1].Expression);
        if (string.IsNullOrWhiteSpace(en)) problem(call, $"no English text: {call}");
        if (string.IsNullOrWhiteSpace(it)) problem(call, $"no Italian text: {call}");
        if (en == it && Regex.IsMatch(en, @"\p{L}{4}")) problem(call, $"same text in both languages: {en}");
        if (Regex.IsMatch(en, "[àèéìòù]")) problem(call, $"accented letter in the English text: {en}");
        if (Values(args[0].Expression) != Values(args[1].Expression))
            problem(call, $"the two texts show different values: {Values(args[0].Expression)} / {Values(args[1].Expression)}");
        if (Suffix(en) != Suffix(it)) problem(call, $"different ## suffix: {Suffix(en)} / {Suffix(it)}");
        if (it.Contains("###")) problem(call, "### belongs to W");
        // Worked out once, before the language is known.
        if (call.Ancestors().OfType<FieldDeclarationSyntax>().FirstOrDefault() is { } field
            && field.Modifiers.Any(SyntaxKind.StaticKeyword) && !call.Ancestors().OfType<LambdaExpressionSyntax>().Any())
            problem(call, "in a static field: it would keep the language of the first use");
    }

    static void CheckLabel(ExpressionSyntax label, Action<SyntaxNode, string> problem)
    {
        if (Regex.IsMatch(string.Concat(label.DescendantNodesAndSelf().Where(IsText).Select(Literal)), "###")) return;
        foreach (var call in label.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            if (MethodName(call) == "T" && !call.Ancestors().OfType<InvocationExpressionSyntax>()
                    .TakeWhile(c => c.Span.Start >= label.Span.Start && c.Span.End <= label.Span.End).Any(c => MethodName(c) == "W"))
                problem(call, "a widget label must use W: its id would change with the language");
    }

    static bool IsPair(InvocationExpressionSyntax call) =>
        call.Expression is IdentifierNameSyntax { Identifier.Text: "T" or "W" };

    static string MethodName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        SimpleNameSyntax n => n.Identifier.Text,
        MemberBindingExpressionSyntax b => b.Name.Identifier.Text,
        _ => "",
    };

    static bool IsText(SyntaxNode n) => n is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression)
        || n is InterpolatedStringExpressionSyntax;

    static bool IsPathOrFormat(string s) => Regex.IsMatch(s, @"^(--?[a-z]+|\*?\.[a-z]+|[A-Z]:\\.*|[\w.-]+\.(json|log|ttf)|WideEdits|Release|Debug|save|states|Fonts|tools)$");

    static string Literal(SyntaxNode n) => n switch
    {
        LiteralExpressionSyntax l => l.Token.ValueText,
        InterpolatedStringExpressionSyntax i => string.Concat(i.Contents.OfType<InterpolatedStringTextSyntax>().Select(t => t.TextToken.ValueText)),
        _ => "",
    };

    /// <summary>All the literal text of an expression, strings inside {...} included.</summary>
    static string Text(ExpressionSyntax e) => string.Concat(e.DescendantNodesAndSelf().Where(IsText).Select(Literal));

    static string Suffix(string s) => s.IndexOf("##", StringComparison.Ordinal) is >= 0 and var i ? s[i..] : "";

    /// <summary>The names of the variables a text shows, in alphabetical order.</summary>
    static string Values(ExpressionSyntax e) => string.Join(",", e.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
        .Select(n => n.Identifier.Text).Distinct().Order(StringComparer.Ordinal));
}
