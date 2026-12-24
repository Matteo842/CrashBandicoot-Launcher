// Checks the editor's two languages:
//   dotnet run --project tools/WideEditor.TextCheck
// No game data: the level used here is made up.
using System.Numerics;
using WideEditor;

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    if (!ok) failures++;
}

// ---- Every text has both languages ----

string? folder = null;
for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null && folder == null; d = d.Parent)
    if (File.Exists(Path.Combine(d.FullName, "tools", "WideEditor", "Lang.cs"))) folder = Path.Combine(d.FullName, "tools", "WideEditor");
if (folder == null)
{
    Console.Error.WriteLine("Run it inside the repository.");
    return 2;
}
var sources = Directory.EnumerateFiles(folder, "*.cs").Order(StringComparer.Ordinal)
    .Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToList();
var (pairs, problems) = TextScan.Run(sources);
foreach (var p in problems) Console.WriteLine($"     {p}");
Check(problems.Count == 0 && pairs > 400, $"every text of the editor is in English and Italian ({pairs} pairs)");

// The scan itself must notice what it is there for.
int Found(string code) => TextScan.Run([("Test.cs", $"class A {{ void B() {{ {code} }} }}")]).Problems.Count;
Check(Found("ImGui.Text(\"Livelli\");") == 1, "a text without a pair is found");
Check(Found("Say($\"{n} triangoli\");") == 1, "a text with values without a pair is found");
Check(Found("Say(T(\"\", \"Livelli\"));") == 1, "an empty English text is found");
Check(Found("Say(T(\"Levels\", \"\"));") == 1, "an empty Italian text is found");
Check(Found("Say(T($\"{a} levels\", $\"{b} livelli\"));") == 1, "different values are found");
Check(Found("ImGui.Button(T(\"Save\", \"Salva\"));") == 1, "a widget id that depends on the language is found");
Check(Found("ImGui.Button(W(\"Save\", \"Salva\"));") == 0, "a good label passes");

// ---- Icons without the Windows font ----

var noArt = typeof(Icon).GetFields().Where(f => f.IsLiteral && !IconArt.Has((string)f.GetRawConstantValue()!)).Select(f => f.Name).ToList();
Check(noArt.Count == 0, $"every icon has its own drawing {string.Join(", ", noArt)}");

// ---- Widget ids ----

Lang.Use(Lang.English);
string en = W("Save", "Salva"), enSuffix = W("Turn corners##retex", "Gira angoli##retex");
Check(VisibleText(en) == "Save" && VisibleText(enSuffix) == "Turn corners", "English label");
Lang.Use(Lang.Italian);
string it = W("Save", "Salva"), itSuffix = W("Turn corners##retex", "Gira angoli##retex");
Check(VisibleText(it) == "Salva" && VisibleText(itSuffix) == "Gira angoli", "Italian label");
Check(IdOf(en) == IdOf(it) && IdOf(enSuffix) == IdOf(itSuffix), "the id is the same in both languages");

// ---- Which language a user gets ----

Check(Prefs.FromJson("""{"text": 1.2}""").Language == Lang.Italian, "settings from before the two languages keep Italian");
Check(Prefs.FromJson("""{"language": "en"}""").Language == Lang.English, "saved English stays");
Check(Prefs.FromJson("""{"language": "it"}""").Language == Lang.Italian, "saved Italian stays");
Lang.Use(null);
Check(!Lang.IsItalian, "English without a choice");

// ---- Saved edits do not depend on the language ----

var level = new LevelData { Id = 3, Name = "Made-up level" };
var mesh = new Mesh { Name = "aa_1W", TransX = 100, TransY = -20, TransZ = 7, PolyCount = 12, VertexCount = 9 };
level.Meshes.Add(mesh);
level.MeshByName[mesh.Name] = mesh;
var doc = new EditDoc { NextGroup = 3 };
var tri = new UserTri { Mesh = mesh.Name, Poly = 4, Behind = true, Rank = 1.5f, Group = 2 };
for (int i = 0; i < 3; i++)
    tri.V[i] = new EdVertex { Pos = new Vector3(i * 1234.567f, -8.25f, 0.5f), Uv = new(i * 31.5f, 7), Rgb = new(128, 127, 90) };
doc.Tris.Add(tri);
doc.Hidden.Add((mesh.Name, 5));
doc.Removed.Add((mesh.Name, 6));
doc.Retex[(mesh.Name, 7)] = (8, 1);
doc.HiddenRepairs.Add(new HiddenRepair(mesh.Name, 9, new Vector3(1.25f, 2, 3)));
var saved = new List<string>();
foreach (var code in new[] { Lang.Italian, Lang.English })
{
    Lang.Use(code);
    saved.Add(doc.ToJson(level));
    saved.Add(EditDoc.FromJson(saved[^1], level).ToJson(level));
}
Check(saved.Distinct().Count() == 1, "edit files are identical in both languages");

Console.WriteLine(failures == 0 ? "All good." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;
