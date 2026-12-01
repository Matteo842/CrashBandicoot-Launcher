using System.Text;
using System.Text.RegularExpressions;

namespace CrashBandicoot.Launcher.Recomp;

/// <summary>
/// Mod function hooks without detours (pipeline 11). Runs after
/// <see cref="PostPassApplier"/> so its text-matched hunks still see the plain
/// recompiler output. Every <c>public static void F(CpuContext c, IMemory m)</c>
/// in a <c>static partial class</c> gets a first statement
/// <c>if (__hook_F != null &amp;&amp; __hook_F.Enter(c, m)) return;</c> and a
/// <c>GuestHook</c> field in a partial part appended to the file. Unhooked
/// functions pay one static load + null check; <c>HookManager.Commit</c> fills
/// the fields of hooked ones. Direct jals and Dispatcher.Call both hit the gate,
/// on every platform (MonoMod failed in single-file releases and on Android).
/// </summary>
public static partial class HookGatePass
{
    [GeneratedRegex(@"^(public|internal)\s.*\bclass\s+(\w+)")]
    private static partial Regex TopLevelClass();

    [GeneratedRegex(@"^(\s+)public static void (\w+)\(CpuContext c, IMemory m\)\s*(?:=>\s*(.+);)?\s*$")]
    private static partial Regex GuestFunction();

    public static int Apply(string mainCsPath)
    {
        var text = File.ReadAllText(mainCsPath).Replace("\r\n", "\n");
        if (text.Contains("__hook_", StringComparison.Ordinal)) return 0;

        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length + text.Length / 16);
        var fields = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? cls = null;
        int gated = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var top = TopLevelClass().Match(line);
            if (top.Success)
                cls = line.Contains(" static partial class ", StringComparison.Ordinal) ? top.Groups[2].Value : null;

            var fn = cls == null ? null : GuestFunction().Match(line);
            if (fn == null || !fn.Success)
            {
                Append(sb, line, i, lines.Length);
                continue;
            }

            string indent = fn.Groups[1].Value;
            string name = fn.Groups[2].Value;
            string gate = $"if (__hook_{name} != null && __hook_{name}.Enter(c, m)) return;";

            if (fn.Groups[3].Success)
            {
                // Expression-bodied SDK patch / split entry: make it a block.
                Append(sb, $"{indent}public static void {name}(CpuContext c, IMemory m) {{ {gate} {fn.Groups[3].Value}; }}", i, lines.Length);
            }
            else if (i + 1 < lines.Length && lines[i + 1] == indent + "{")
            {
                Append(sb, line, i, lines.Length);
                Append(sb, lines[i + 1], i + 1, lines.Length);
                sb.Append(indent).Append("    ").Append(gate).Append('\n');
                i++;
            }
            else
            {
                Append(sb, line, i, lines.Length);
                continue;
            }

            if (!fields.TryGetValue(cls!, out var list))
                fields[cls!] = list = [];
            list.Add(name);
            gated++;
        }

        foreach (var (owner, names) in fields)
        {
            sb.Append('\n').Append("public static partial class ").Append(owner).Append('\n').Append("{\n");
            foreach (var name in names)
                sb.Append("    public static RecompOne.Runtime.Modding.GuestHook __hook_").Append(name).Append(";\n");
            sb.Append("}\n");
        }

        File.WriteAllText(mainCsPath, sb.ToString().Replace("\n", Environment.NewLine));
        Console.WriteLine($"[Recompiler] mod hook gates: {gated} function(s)");
        return gated;
    }

    static void Append(StringBuilder sb, string line, int i, int count)
    {
        sb.Append(line);
        if (i < count - 1) sb.Append('\n');
    }
}
