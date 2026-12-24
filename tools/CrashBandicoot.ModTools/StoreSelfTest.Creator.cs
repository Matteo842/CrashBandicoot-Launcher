using System.IO.Compression;
using System.Reflection;
using System.Text;
using RecompOne.Runtime;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.ModTools;

// Create page of the launcher: make a mod, compile its starter, pack it through the shared API.
static partial class StoreSelfTest
{
    static void CreatorTests(string root, string mods)
    {
        Console.WriteLine("create a mod");
        Check(ModScaffold.SuggestId("Crash's  Big Mód!") == "crashs-big-mod", "id from the name", ModScaffold.SuggestId("Crash's  Big Mód!"));
        Check(ModScaffold.SuggestId("CON") == "con-mod" && ModScaffold.SuggestId("日本") == ""
              && ModPackager.IsValidId(ModScaffold.SuggestId(new string('x', 90))), "id: device name, no usable letter, too long");

        Check(ModScaffold.GitHubName(" @Mat-842 ") == "Mat-842" && ModScaffold.GitHubName("https://github.com/Mat-842/") == "Mat-842"
              && new[] { null, "", "Crash.Fan", "a b", "-x", "a/b", "é", new string('a', 40) }.All(n => ModScaffold.GitHubName(n) == null),
            "GitHub name read or refused");
        Check(ModScaffold.StoreId("Mat-842", "Auto Spin!") == "mat-842.auto-spin", "id from account and name");
        Check(ModScaffold.StoreId("a", "日本") is var jp && jp.StartsWith("a.mod-") && jp == ModScaffold.StoreId("a", "日本")
              && jp != ModScaffold.StoreId("a", "東京") && ModPackager.IsValidId(jp), "name without Latin letters still gives an id");
        Check(ModPackager.IsValidId(ModScaffold.StoreId(new string('a', 39), new string('x', 80))), "longest account and name fit");

        ScaffoldResult Make(string id, string name, ModTemplate t = ModTemplate.Code) =>
            ModScaffold.Create(mods, new ScaffoldRequest(id, name, "Zoë \"Z\"", t));

        // The name tries to leave the comment: line breaks of every kind C# knows.
        var evil = "Evil \"name\" */ {0}\r\n#error a\u2028#error b\u0085#error c";
        foreach (var id in new[] { "code-mod", "i", "3d-view.x", "UPPER_case", "mod" })
        {
            var made = Make(id, evil);
            Check(made.Ok && Starts(made, id), $"starter of '{id}' compiles and is an IMod ({Path.GetFileName(made.CodeFile)})", made.Error);
        }
        var found = ModLoader.DiscoverInfos(mods).FirstOrDefault(m => m.Id == "code-mod");
        Check(found is { Version: "1.0.0", Author: "Zoë \"Z\"" } && StoreUi.SourceOf("code-mod", found.Author) == ModSource.Manual,
            "new mod is in the Mods list as hand-made");

        var before = File.ReadAllText(Path.Combine(mods, "code-mod", "mod.json"));
        Check(!Make("code-mod", "Again").Ok && !Make("CODE-mod", "Again").Ok
              && File.ReadAllText(Path.Combine(mods, "code-mod", "mod.json")) == before, "existing mod is not overwritten");
        Directory.CreateDirectory(Path.Combine(mods, "only-folder"));
        Check(!Make("only-folder", "x").Ok && !File.Exists(Path.Combine(mods, "only-folder", "mod.json")),
            "existing folder without mod.json is not touched");
        Check(new[] { "", "../up", "a/b", "con", "-x", "a.", "ä" }.All(id => !Make(id, "x").Ok), "bad ids refused");

        var art = Make("art-mod", "Art", ModTemplate.Textures);
        Check(art.Ok && Directory.Exists(Path.Combine(art.Folder, "textures-hd"))
              && ModLoader.DiscoverInfos(mods).First(m => m.Id == "art-mod").Assets?.HdTextures?.Folder == "textures-hd",
            "texture mod declares textures-hd/", art.Error);

        Console.WriteLine("pack through the shared API");
        var outA = Path.Combine(root, "out-api");
        var outB = Path.Combine(root, "out-tool");
        Directory.CreateDirectory(outB);
        var codeDir = Path.Combine(mods, "code-mod");
        var api = ModPackager.Pack(codeDir, new PackOptions { OutFolder = outA });
        Check(api is { Ok: true, FileCount: 2, Kind: "code", Version: "1.0.0" } && api.Warnings.Single().Contains("GitHub user name")
              && Path.GetFileName(api.ZipPath) == "code-mod-1.0.0.zip", "pack a new mod", api.Error);
        // This one has an author that is not a GitHub name; a page-made mod has nothing to warn about (below).
        int exit = StoreCommandsQuiet("pack", "--mod", codeDir, "--out", outB);
        var toolZip = Path.Combine(outB, "code-mod-1.0.0.zip");
        Check(exit == 0 && File.Exists(toolZip) && File.ReadAllBytes(toolZip).AsSpan().SequenceEqual(File.ReadAllBytes(api.ZipPath)),
            "the tool and the API make the same zip");
        foreach (var f in Directory.GetFiles(codeDir)) File.SetLastWriteTimeUtc(f, new DateTime(2020, 1, 1));
        var again = ModPackager.Pack(codeDir, new PackOptions { OutFolder = outA });
        Check(again.Sha256 == api.Sha256 && again.Warnings.Count == 1, "packing again gives the same sha256");
        Check(ModPackager.VerifyInstallable(api.ZipPath, "code-mod") == null, "the installer takes the zip");

        // Version: only its value changes in mod.json, comments and unknown fields stay.
        var odd = Path.Combine(mods, "odd-json");
        Directory.CreateDirectory(odd);
        var oddJson = Path.Combine(odd, "mod.json");
        const string oddText = "{\n  // my note\n  \"id\": \"odd-json\", \"name\": \"Odd\", \"author\": \"é\",\n  \"x\": { \"version\": \"9\" },\n  \"Version\" : \"1.0.0\", // here\n}\n";
        File.WriteAllText(oddJson, oddText, new UTF8Encoding(true));
        var up = ModPackager.Pack(odd, new PackOptions { OutFolder = outA, Version = "1.2.0" });
        Check(up.Ok && File.ReadAllText(oddJson) == oddText.Replace("\"1.0.0\"", "\"1.2.0\"") && ZipJson(up.ZipPath).Contains("\"1.2.0\""),
            "new version is saved in mod.json, the rest is untouched", up.Error ?? File.ReadAllText(oddJson));
        Check(up.Warnings.Any(w => w.Contains("no files besides")), "empty mod gives a warning");
        File.WriteAllText(oddJson, "{ \"id\": \"odd-json\", \"name\": \"Odd\" }");
        Check(!ModPackager.Pack(odd, new PackOptions { OutFolder = outA }).Ok, "missing version refused");
        up = ModPackager.Pack(odd, new PackOptions { OutFolder = outA, Version = "2.0" });
        Check(up.Ok && ModPackager.ReadInfo(odd)?.Version == "2.0", "missing version is added", up.Error);
        Check(new[] { "", "one", "1.0.0/../x", "1.0 beta", "v1.0" }.All(v =>
                !ModPackager.Pack(codeDir, new PackOptions { OutFolder = outA, Version = v }).Ok)
              && File.ReadAllText(Path.Combine(codeDir, "mod.json")) == before, "bad versions refused, mod.json unchanged");
        File.WriteAllText(oddJson, "{ \"id\": ");
        Check(ModPackager.Pack(odd, new PackOptions { OutFolder = outA }).Error?.Contains("not valid JSON") == true, "broken mod.json explained");

        File.AppendAllText(Path.Combine(codeDir, "Notes.txt"), "changed");
        again = ModPackager.Pack(codeDir, new PackOptions { OutFolder = outA });
        Check(again.Ok && again.Warnings.Any(w => w.Contains("raise the version")), "other content under the same version gives a warning");

        Console.WriteLine("refusals");
        void Refuses(string what, string file, string text)
        {
            var full = Path.Combine(codeDir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
            var r = ModPackager.Pack(codeDir, new PackOptions { OutFolder = outA, Version = "7.0.0" });
            Check(!r.Ok && r.Refused.Count == 1 && !File.Exists(Path.Combine(outA, "code-mod-7.0.0.zip"))
                  && ModPackager.ReadInfo(codeDir)?.Version == "1.0.0"
                  && ModCreator.Describe(r)[0] is { Tone: NoteTone.Error } n && n.Text.Contains("game data"), what, r.Error);
            Check(StoreCommandsQuiet("pack", "--mod", codeDir, "--out", outB) == 1, what + " (tool)");
            File.Delete(full);
        }
        Refuses("level file refused", "S0000001.NSF", "x");
        Refuses("disc/ folder refused", "disc/readme.txt", "x");
        Refuses("captures/ folder refused", "art/captures/a.png", "x");
        Refuses("renamed disc image refused", "art.png", "MComprHD synthetic");

        var alpha = Path.Combine(mods, "alpha");
        var store = ModPackager.Pack(alpha, new PackOptions { OutFolder = outA });
        Check(Directory.Exists(alpha) && !store.Ok && store.Error!.Contains("mod store")
              && Directory.GetFiles(outA, "alpha*").Length == 0, "store-installed mod refused", store.Error);
        Check(StoreCommandsQuiet("pack", "--mod", alpha, "--out", outB) == 1, "store-installed mod refused (tool)");
        // Same folder with another id in mod.json: the receipt still names the folder.
        var alphaJson = File.ReadAllText(Path.Combine(alpha, "mod.json"));
        File.WriteAllText(Path.Combine(alpha, "mod.json"), alphaJson.Replace("\"alpha\"", "\"mine-now\""));
        Check(!ModPackager.Pack(alpha, new PackOptions { OutFolder = outA }).Ok, "store-installed mod with a changed id refused");
        File.WriteAllText(Path.Combine(alpha, "mod.json"), alphaJson);

        Console.WriteLine("create page");
        var storeWasOn = ConfigManager.Game.StoreEnabled;
        ConfigManager.Game.StoreEnabled = false;
        var page = new ModCreator();
        page.RefreshChoices();
        Check(page.Choices.Any(c => c.Id == "code-mod") && page.Choices.All(c => c.Id is not ("alpha" or "lib-core"))
              && ModScaffold.GitHubName(page.Author) == page.Author, "lists hand-made mods only, a name that is not a GitHub one is not suggested");
        Check(!page.Create() && page.CreateNotes[0].Tone == NoteTone.Error, "create without a name explained");
        page.Name = "Page Mod";
        page.Author = "";
        Check(!page.Create() && page.CreateNotes[0].Text.Contains("GitHub"), "create without a GitHub name explained");
        page.Author = "@Test-User";
        const string pageId = "test-user.page-mod";
        Check(page.Create() && page.CreatedFolder == Path.Combine(mods, pageId) && page.Current?.Id == pageId && page.Name == ""
              && page.Author == "Test-User" && ModPackager.ReadInfo(page.CreatedFolder!) is { Id: pageId, Author: "Test-User" }
              && File.Exists(Path.Combine(page.CreatedFolder!, "PageMod.cs")),
            "created with the store off, id made by itself, selected for packing", page.CreateNotes[0].Text);
        page.Name = "Page  mod";
        Check(!page.Create() && page.CreateNotes[0].Text.Contains("already have"), "same name twice explained");
        page.Name = "";
        var next = new ModCreator();
        next.RefreshChoices();
        Check(ModScaffold.GitHubName(next.Author) != null, "GitHub name filled in from an earlier mod");
        page.OutFolder = Path.Combine(root, "out-page");
        page.Version = "1.1.0";
        using (var done = new ManualResetEventSlim())
        {
            page.PackDone = done.Set;
            bool started = page.StartPack();
            Check(started && done.Wait(30_000) && page.PackNotes[0].Tone == NoteTone.Ok && File.Exists(page.ZipPath)
                  && Path.GetFileName(page.ZipPath) == pageId + "-1.1.0.zip"
                  && page.PackNotes.All(n => n.Tone != NoteTone.Warning), "packed from the page, no warnings", page.PackNotes.FirstOrDefault()?.Text);
        }
        page.RefreshChoices();
        Check(page.Current is { Id: pageId, Version: "1.1.0" } && page.ZipPath != null, "refresh keeps the selection and the result");
        page.AddFolder(outA);
        Check(page.PackNotes[0].Tone == NoteTone.Error && page.Choices.All(c => c.Installed), "folder without mod.json explained");
        page.AddFolder(alpha);
        Check(page.PackNotes[0].Tone == NoteTone.Error && page.Current?.Id != "alpha", "store mod cannot be added as a folder");
        var away = Path.Combine(root, "away");
        ModScaffold.Create(away, new ScaffoldRequest("far-mod", "Far", "me", ModTemplate.Code));
        page.AddFolder(Path.Combine(away, "far-mod"));
        Check(page.Current is { Id: "far-mod", Installed: false }, "folder outside mods/ can be packed");
        ConfigManager.Game.StoreEnabled = storeWasOn;
    }

    static void ModApiTests(string mods)
    {
        Console.WriteLine("text on screen and saved files");
        Check(ModHud.Lines().Count == 0, "nothing on screen at first");
        ModHud.Show("t.a", "one");
        var first = ModHud.Lines();
        ModHud.Show("t.a", "one");
        Check(first.Count == 1 && ReferenceEquals(first, ModHud.Lines()), "same text again changes nothing");
        ModHud.Show("t.a", "two\nlines " + new string('x', 100), HudSpot.Top);
        Check(ModHud.Lines() is [{ Text.Length: 48, Spot: HudSpot.Top } l] && !l.Text.Contains('\n'), "text replaced, one line, cut");
        ModHud.Show("t.b", "short", seconds: 0.05);
        Check(ModHud.Lines().Count == 2, "second line");
        Thread.Sleep(120);
        Check(ModHud.Lines() is [{ Key: "t.a" }], "timed line goes away");
        ModHud.Hide("t.a");
        Check(ModHud.Lines().Count == 0, "line hidden");

        Check(ModData.Read("t.mod", "a.json") == null && ModData.Write("t.mod", "a.json", "{}") && ModData.Read("t.mod", "a.json") == "{}"
              && File.Exists(Path.Combine(mods, ".data", "t.mod", "a.json")), "data file saved and read");
        Check(ModLoader.DiscoverInfos(mods).All(m => m.Id != "t.mod"), "data folder is not a mod");
        foreach (var (id, file) in new[] { ("t.mod", "../x"), ("t.mod", ""), ("../t", "a"), ("t.mod", ".a") })
        {
            bool refused = false;
            try { ModData.Write(id, file, "x"); } catch (ArgumentException) { refused = true; }
            Check(refused, $"path outside the data folder refused ('{id}', '{file}')");
        }
        var dll = ModCompiler.Compile("t.api", [("A.cs", """
            using RecompOne.Runtime.Modding;
            public sealed class A : IMod
            {
                public void OnLoad() { ModHud.Show("t.api", ModData.Read("t.api", "a.json") ?? "", HudSpot.Top, HudColor.Good, seconds: 2); }
                public void OnUnload() { }
            }
            """)]);
        Check(dll != null, "a mod can use both");
    }

    /// <summary>Compile with the game's own mod compiler, then find the IMod like the loader does.</summary>
    static bool Starts(ScaffoldResult made, string id)
    {
        var dll = ModCompiler.Compile(id, [(made.CodeFile!, File.ReadAllText(made.CodeFile!))]);
        if (dll == null) return false;
        var type = Assembly.Load(dll).GetTypes().SingleOrDefault(t => typeof(IMod).IsAssignableFrom(t));
        return type != null && Activator.CreateInstance(type) is IMod;
    }

    static string ZipJson(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var r = new StreamReader(zip.GetEntry("mod.json")!.Open());
        return r.ReadToEnd();
    }

    static int StoreCommandsQuiet(params string[] args)
    {
        var (o, e) = (Console.Out, Console.Error);
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        try { return StoreCommands.Pack(CliArgs.Parse(args)); }
        finally { Console.SetOut(o); Console.SetError(e); }
    }
}
