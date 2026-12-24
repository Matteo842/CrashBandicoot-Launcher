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
        Check(api is { Ok: true, FileCount: 2, Kind: "code", Version: "1.0.0" } && api.Warnings.Count == 0
              && Path.GetFileName(api.ZipPath) == "code-mod-1.0.0.zip", "pack a new mod", api.Error);
        int exit = StoreCommandsQuiet("pack", "--mod", codeDir, "--out", outB);
        var toolZip = Path.Combine(outB, "code-mod-1.0.0.zip");
        Check(exit == 0 && File.Exists(toolZip) && File.ReadAllBytes(toolZip).AsSpan().SequenceEqual(File.ReadAllBytes(api.ZipPath)),
            "the tool and the API make the same zip");
        foreach (var f in Directory.GetFiles(codeDir)) File.SetLastWriteTimeUtc(f, new DateTime(2020, 1, 1));
        var again = ModPackager.Pack(codeDir, new PackOptions { OutFolder = outA });
        Check(again.Sha256 == api.Sha256 && again.Warnings.Count == 0, "packing again gives the same sha256");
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
              && page.Author == "Zoë \"Z\"", "lists hand-made mods only, author remembered");
        Check(!page.Create() && page.CreateNotes[0].Tone == NoteTone.Error, "create without a name explained");
        page.Name = "Page Mod";
        Check(page.Id == "page-mod", "id follows the name");
        page.Id = "my-id";
        page.Name = "Page Mod 2";
        Check(page.Id == "my-id", "typed id is kept");
        Check(page.Create() && page.CreatedFolder == Path.Combine(mods, "my-id") && page.Current?.Id == "my-id" && page.Name == "",
            "created with the store off, selected for packing", page.CreateNotes[0].Text);
        page.OutFolder = Path.Combine(root, "out-page");
        page.Version = "1.1.0";
        using (var done = new ManualResetEventSlim())
        {
            page.PackDone = done.Set;
            bool started = page.StartPack();
            Check(started && done.Wait(30_000) && page.PackNotes[0].Tone == NoteTone.Ok && File.Exists(page.ZipPath)
                  && Path.GetFileName(page.ZipPath) == "my-id-1.1.0.zip", "packed from the page", page.PackNotes.FirstOrDefault()?.Text);
        }
        page.RefreshChoices();
        Check(page.Current is { Id: "my-id", Version: "1.1.0" } && page.ZipPath != null, "refresh keeps the selection and the result");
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
