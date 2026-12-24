using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RecompOne.Runtime;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Modding.Store;

namespace CrashBandicoot.ModTools;

/// <summary>
/// <c>selftest-store</c>: runs the store client against a local HttpListener in a temp
/// app root. Synthetic zips only, no game data, no internet.
/// </summary>
static partial class StoreSelfTest
{
    sealed class Server : IDisposable
    {
        readonly HttpListener _l = new();
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        public readonly HashSet<string> Slow = [];
        public int IndexGets, IndexNotModified;
        public string IndexETag = "\"v1\"";
        public string Base { get; }

        public Server()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Base = $"http://localhost:{port}/";
            _l.Prefixes.Add(Base);
            _l.Start();
            _ = Task.Run(Loop);
        }

        async Task Loop()
        {
            while (_l.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _l.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        async Task Handle(HttpListenerContext ctx)
        {
            try
            {
                var path = ctx.Request.Url!.AbsolutePath.TrimStart('/');
                if (path == "index.json")
                {
                    IndexGets++;
                    if (ctx.Request.Headers["If-None-Match"] == IndexETag)
                    {
                        IndexNotModified++;
                        ctx.Response.StatusCode = 304;
                        ctx.Response.Close();
                        return;
                    }
                    ctx.Response.Headers["ETag"] = IndexETag;
                }
                if (!Files.TryGetValue(path, out var data))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }
                ctx.Response.ContentLength64 = data.Length;
                if (Slow.Contains(path))
                {
                    await ctx.Response.OutputStream.WriteAsync(data.AsMemory(0, 16));
                    await ctx.Response.OutputStream.FlushAsync();
                    await Task.Delay(10_000);
                    ctx.Response.Abort();
                    return;
                }
                await ctx.Response.OutputStream.WriteAsync(data);
                ctx.Response.Close();
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }

        public void Dispose()
        {
            try { _l.Stop(); _l.Close(); } catch { }
        }
    }

    static int _pass, _fail;

    static void Check(bool ok, string what, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {what}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {what}{(detail != null ? " -> " + detail : "")}"); }
    }

    static byte[] Zip(Action<ZipArchive> fill)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) fill(z);
        return ms.ToArray();
    }

    static void Add(ZipArchive z, string name, string text)
    {
        var e = z.CreateEntry(name);
        using var w = new StreamWriter(e.Open());
        w.Write(text);
    }

    static string ModJson(string id, string version, params string[] deps) =>
        JsonSerializer.Serialize(new { id, name = id, version, author = "selftest", dependencies = deps });

    static byte[] ModZip(string id, string version, string[]? deps = null, string? extraName = null, string prefix = "") =>
        Zip(z =>
        {
            Add(z, prefix + "mod.json", ModJson(id, version, deps ?? []));
            Add(z, prefix + "Main.cs", "// synthetic test mod\n");
            if (extraName != null) Add(z, prefix + extraName, version);
        });

    sealed record Pub(string Id, string Version, byte[] Zip, string[]? Deps = null, string[]? Platforms = null,
        string? MinLauncher = null, string? ShaOverride = null, bool NoGameData = true, string? File = null);

    static object Entry(Server s, params Pub[] versions)
    {
        var first = versions[0];
        return new
        {
            id = first.Id,
            name = first.Id,
            author = "selftest",
            description = "synthetic",
            category = "gameplay",
            kind = "code",
            noGameData = first.NoGameData,
            versions = versions.Select(v =>
            {
                var file = v.File ?? $"{v.Id}-{v.Version}.zip";
                s.Files[file] = v.Zip;
                return new
                {
                    version = v.Version,
                    minLauncher = v.MinLauncher ?? "3.0",
                    dependencies = v.Deps ?? [],
                    downloads = new[]
                    {
                        new
                        {
                            platforms = v.Platforms ?? [],
                            url = s.Base + file,
                            sha256 = v.ShaOverride ?? Convert.ToHexStringLower(SHA256.HashData(v.Zip)),
                            size = (long)v.Zip.Length,
                        },
                    },
                };
            }).ToArray(),
        };
    }

    static void PublishIndex(Server s, string etag, params object[] mods) => PublishIndex(s, etag, [], mods);

    static void PublishIndex(Server s, string etag, object[] blocked, object[] mods)
    {
        s.Files["index.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { schemaVersion = 1, mods, blocked }));
        s.IndexETag = etag;
    }

    public static int Run(CliArgs cli)
    {
        var root = Path.Combine(Path.GetTempPath(), "cbr-store-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        AppPaths.SetRoot(root);
        var mods = AppPaths.ModsDir;
        Directory.CreateDirectory(mods);
        ModStore.LauncherVersion = "3.0";
        Console.WriteLine($"store self-test in {root}");

        try
        {
            RunAsync(root, mods).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"  FAIL  unexpected exception: {ex}");
        }
        finally
        {
            if (!cli.Has("keep"))
                try { Directory.Delete(root, true); } catch { }
        }
        Console.WriteLine($"{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    static async Task RunAsync(string root, string mods)
    {
        var ct = CancellationToken.None;
        using var s = new Server();
        ConfigManager.Game.StoreEnabled = true;
        ConfigManager.Game.StoreIndexUrl = s.Base + "index.json";

        // hand-added mod that the index also lists
        Directory.CreateDirectory(Path.Combine(mods, "hand-made"));
        File.WriteAllText(Path.Combine(mods, "hand-made", "mod.json"), ModJson("hand-made", "0.5.0"));

        var bomb = Zip(z =>
        {
            Add(z, "mod.json", ModJson("bomb", "1.0.0"));
            var e = z.CreateEntry("zeros.dat", CompressionLevel.SmallestSize);
            using var w = e.Open();
            var buf = new byte[1 << 20];
            for (int i = 0; i < 64; i++) w.Write(buf);
        });
        var traversal = Zip(z => { Add(z, "mod.json", ModJson("evil-zip", "1.0.0")); Add(z, "../evil.txt", "x"); });
        var absolute = Zip(z => { Add(z, "mod.json", ModJson("abs-zip", "1.0.0")); Add(z, "/tmp/evil.txt", "x"); });
        var drive = Zip(z => { Add(z, "mod.json", ModJson("drive-zip", "1.0.0")); Add(z, "C:/evil.txt", "x"); });
        var link = Zip(z =>
        {
            Add(z, "mod.json", ModJson("link-zip", "1.0.0"));
            var e = z.CreateEntry("link");
            e.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            using var w = new StreamWriter(e.Open());
            w.Write("../../outside");
        });
        var gameData = Zip(z => { Add(z, "mod.json", ModJson("game-data", "1.0.0")); Add(z, "disc/S0/FOO.NSF", "x"); });
        var slowZip = ModZip("slow-mod", "1.0.0", extraName: new string('p', 4000));
        s.Slow.Add("slow-mod-1.0.0.zip");

        object[] baseMods =
        [
            Entry(s, new Pub("alpha", "1.0.0", ModZip("alpha", "1.0.0", extraName: "old.txt"))),
            Entry(s, new Pub("lib-core", "1.0.0", ModZip("lib-core", "1.0.0", prefix: "lib-core/"))),
            Entry(s, new Pub("needs-lib", "1.0.0", ModZip("needs-lib", "1.0.0", ["lib-core"]), Deps: ["lib-core"])),
            Entry(s, new Pub("bad-sha", "1.0.0", ModZip("bad-sha", "1.0.0"), ShaOverride: new string('0', 64))),
            Entry(s, new Pub("evil-zip", "1.0.0", traversal)),
            Entry(s, new Pub("abs-zip", "1.0.0", absolute)),
            Entry(s, new Pub("drive-zip", "1.0.0", drive)),
            Entry(s, new Pub("link-zip", "1.0.0", link)),
            Entry(s, new Pub("game-data", "1.0.0", gameData)),
            Entry(s, new Pub("bomb", "1.0.0", bomb)),
            Entry(s, new Pub("id-mismatch", "1.0.0", ModZip("someone-else", "1.0.0"))),
            Entry(s, new Pub("android-only", "1.0.0", ModZip("android-only", "1.0.0"), Platforms: ["android"])),
            Entry(s, new Pub("future", "1.0.0", ModZip("future", "1.0.0"), MinLauncher: "9.0")),
            Entry(s, new Pub("no-flag", "1.0.0", ModZip("no-flag", "1.0.0"), NoGameData: false)),
            Entry(s, new Pub("missing-dep", "1.0.0", ModZip("missing-dep", "1.0.0", ["ghost"]), Deps: ["ghost"])),
            Entry(s, new Pub("hand-made", "1.0.0", ModZip("hand-made", "1.0.0"))),
            Entry(s, new Pub("slow-mod", "1.0.0", slowZip)),
        ];
        PublishIndex(s, "\"v1\"", baseMods);

        Console.WriteLine("list");
        var list = await ModStore.ListAsync(refresh: true, ct);
        Check(list.Ok, "list ok", list.Error);
        var byId = list.Value?.ToDictionary(i => i.Entry.Id) ?? [];
        Check(byId.Count == baseMods.Length - 1, $"entries without noGameData dropped ({byId.Count})");
        Check(!byId.ContainsKey("no-flag"), "no-flag not listed");
        Check(byId.GetValueOrDefault("alpha")?.State == InstallState.NotInstalled, "alpha NotInstalled");
        Check(byId.GetValueOrDefault("android-only")?.State == InstallState.Incompatible, "platform filter -> Incompatible");
        Check(byId.GetValueOrDefault("future")?.State == InstallState.Incompatible, "minLauncher filter -> Incompatible");
        var hm = byId.GetValueOrDefault("hand-made");
        Check(hm?.State == InstallState.Installed && !hm.ManagedByStore && hm.InstalledVersion == "0.5.0",
            "hand-added mod shows Installed, not managed");
        Check(File.Exists(Path.Combine(mods, ".store", "cache", "index.json")), "index cached on disk");

        Console.WriteLine("install");
        double last = 0;
        var prog = new SyncProgress(p => last = Math.Max(last, p));
        var r = await ModStore.InstallAsync("alpha", prog, ct);
        Check(r.Ok, "install alpha", r.Error);
        Check(File.Exists(Path.Combine(mods, "alpha", "mod.json")) && File.Exists(Path.Combine(mods, "alpha", "old.txt")),
            "alpha extracted to mods/alpha");
        Check(File.Exists(Path.Combine(mods, ".store", "alpha.json")), "receipt mods/.store/alpha.json");
        Check(last >= 0.999, $"progress reached 1 ({last:0.###})");
        Check(!(ConfigManager.Game.ActiveMods ?? []).Contains("alpha"), "install does not touch ActiveMods");

        r = await ModStore.InstallAsync("needs-lib", null, ct);
        Check(r.Ok, "install needs-lib", r.Error);
        Check(Directory.Exists(Path.Combine(mods, "lib-core")) && File.Exists(Path.Combine(mods, "lib-core", "mod.json")),
            "dependency lib-core installed (top folder stripped)");
        Check(File.Exists(Path.Combine(mods, ".store", "lib-core.json")), "dependency has a receipt");

        r = await ModStore.InstallAsync("missing-dep", null, ct);
        Check(!r.Ok && r.Error!.Contains("ghost"), "missing dependency refused before download", r.Error);
        Check(!Directory.Exists(Path.Combine(mods, "missing-dep")), "missing-dep not installed");

        Console.WriteLine("rejections");
        await Rejected("bad-sha", "checksum");
        await Rejected("evil-zip", "traversal");
        await Rejected("abs-zip", "absolute");
        await Rejected("drive-zip", "drive");
        await Rejected("link-zip", "symbolic");
        await Rejected("game-data", "game data");
        await Rejected("bomb", "ratio");
        await Rejected("id-mismatch", "does not match");
        await Rejected("android-only", "platform");
        Check(!File.Exists(Path.Combine(root, "evil.txt")) && !File.Exists(Path.Combine(mods, "evil.txt"))
              && !File.Exists(Path.Combine(mods, ".store", "evil.txt")), "no file written outside the temp folder");

        r = await ModStore.InstallAsync("hand-made", null, ct);
        Check(r.Ok && r.Warning != null && File.ReadAllText(Path.Combine(mods, "hand-made", "mod.json")).Contains("0.5.0"),
            "install over hand-added mod leaves it alone", r.Error ?? r.Warning);

        Console.WriteLine("cancel");
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400)))
        {
            r = await ModStore.InstallAsync("slow-mod", null, cts.Token);
            Check(!r.Ok && r.Error == "Cancelled.", "cancel during download", r.Error);
            Check(!Directory.Exists(Path.Combine(mods, "slow-mod")), "cancelled mod not installed");
        }
        var tmp = Path.Combine(mods, ".store", "tmp");
        Check(!Directory.Exists(tmp) || !Directory.EnumerateFileSystemEntries(tmp).Any(), "temp folder empty after failures");

        Console.WriteLine("activate");
        var a = ModStore.SetActive("alpha", true);
        var settings = File.ReadAllText(AppPaths.SettingsPath);
        Check(a.Ok && ConfigManager.Game.ModsConfigured && settings.Contains("\"alpha\""), "SetActive saves settings.json", a.Error);

        Console.WriteLine("etag");
        int before304 = s.IndexNotModified;
        list = await ModStore.ListAsync(refresh: true, ct);
        Check(list.Ok && s.IndexNotModified == before304 + 1, "refresh sends If-None-Match, 304 uses cache");
        int gets = s.IndexGets;
        list = await ModStore.ListAsync(refresh: false, ct);
        Check(list.Ok && s.IndexGets == gets, "non-refresh list makes no request");
        byId = list.Value!.ToDictionary(i => i.Entry.Id);
        Check(byId["alpha"].State == InstallState.Installed && byId["alpha"].ManagedByStore, "alpha Installed + managed");

        Console.WriteLine("update");
        baseMods[0] = Entry(s,
            new Pub("alpha", "1.0.0", ModZip("alpha", "1.0.0", extraName: "old.txt")),
            new Pub("alpha", "1.1.0", ModZip("alpha", "1.1.0", extraName: "new.txt")),
            new Pub("alpha", "2.0.0", ModZip("alpha", "2.0.0"), MinLauncher: "9.9"));
        PublishIndex(s, "\"v2\"", baseMods);
        var up = await ModStore.CheckUpdatesAsync(ct);
        Check(up.Ok && up.Value!.Count == 1 && up.Value[0].Entry.Id == "alpha" && up.Value[0].Entry.Version == "1.1.0"
              && up.Value[0].InstalledVersion == "1.0.0", "update check: alpha 1.0.0 -> 1.1.0 (2.0.0 skipped, needs 9.9)",
            up.Error ?? string.Join(",", up.Value?.Select(i => i.Entry.Id + " " + i.Entry.Version) ?? []));
        r = await ModStore.UpdateAsync("alpha", null, ct);
        Check(r.Ok && r.Value, "update alpha", r.Error);
        Check(File.Exists(Path.Combine(mods, "alpha", "new.txt")) && !File.Exists(Path.Combine(mods, "alpha", "old.txt")),
            "update replaced the folder");
        Check(File.ReadAllText(Path.Combine(mods, ".store", "alpha.json")).Contains("1.1.0"), "receipt version 1.1.0");
        r = await ModStore.UpdateAsync("alpha", null, ct);
        Check(r.Ok && !r.Value, "second update: nothing to do");
        r = await ModStore.UpdateAsync("hand-made", null, ct);
        Check(!r.Ok, "update refuses hand-added mod");

        Console.WriteLine("withdrawn mods");
        var blocksFile = Path.Combine(mods, ".store", "cache", "blocked.json");
        Check(!File.Exists(blocksFile) && ModStore.BlockedReason("alpha") == null, "nothing withdrawn at first");
        PublishIndex(s, "\"b1\"", [new { id = "alpha", reason = "test reason" }, new { id = "hand-made", reason = "x" }], baseMods);
        await ModStore.RefreshBlockedAsync(ct);
        Check(ModStore.BlockedReason("alpha") == "test reason", "alpha withdrawn after refresh");
        Check(ModStore.BlockedReason("hand-made") == null, "hand-added mod is never withdrawn");
        Check(File.Exists(blocksFile), "withdrawn list saved on disk");
        var off = ModStore.DisableBlocked();
        Check(off.Count == 1 && off[0].Id == "alpha" && off[0].Reason == "test reason"
              && !(ConfigManager.Game.ActiveMods ?? []).Contains("alpha"), "alpha taken out of ActiveMods, reported once");
        Check(ModStore.DisableBlocked().Count == 0, "second start reports nothing");
        a = ModStore.SetActive("alpha", true);
        Check(!a.Ok && !(ConfigManager.Game.ActiveMods ?? []).Contains("alpha"), "withdrawn mod cannot be enabled", a.Error);
        list = await ModStore.ListAsync(refresh: false, ct);
        var wi = list.Value?.FirstOrDefault(i => i.Entry.Id == "alpha");
        Check(wi is { State: InstallState.Installed, ManagedByStore: true, BlockedReason: "test reason" },
            "installed withdrawn mod stays listed with its reason");
        Check(list.Value!.All(i => i.Entry.Id != "hand-made"), "withdrawn mod that the store did not install is not listed");

        PublishIndex(s, "\"b2\"", baseMods);
        await ModStore.RefreshBlockedAsync(ct);
        Check(ModStore.BlockedReason("alpha") == null, "withdrawal lifted");

        baseMods[0] = Entry(s,
            new Pub("alpha", "1.1.0", ModZip("alpha", "1.1.0", extraName: "new.txt")),
            new Pub("alpha", "1.2.0", ModZip("alpha", "1.2.0", extraName: "new.txt")));
        var badSha = Convert.ToHexStringLower(SHA256.HashData(s.Files["alpha-1.1.0.zip"]));
        var receiptSha = JsonDocument.Parse(File.ReadAllText(Path.Combine(mods, ".store", "alpha.json")))
            .RootElement.GetProperty("sha256").GetString()!;
        PublishIndex(s, "\"b3\"", [new { id = "alpha", sha256 = new[] { badSha, receiptSha }, reason = "bad build" }], baseMods);
        list = await ModStore.ListAsync(refresh: true, ct);
        wi = list.Value?.FirstOrDefault(i => i.Entry.Id == "alpha");
        Check(wi is { State: InstallState.UpdateAvailable, BlockedReason: "bad build" } && wi.Entry.Version == "1.2.0",
            "one withdrawn file: update to the good version offered");
        r = await ModStore.UpdateAsync("alpha", null, ct);
        Check(r.Ok && r.Value && ModStore.BlockedReason("alpha") == null, "after the update it is not withdrawn", r.Error);
        PublishIndex(s, "\"b4\"", [new { id = "slow-mod", reason = "gone" }], baseMods);
        await ModStore.ListAsync(refresh: true, ct);
        r = await ModStore.InstallAsync("slow-mod", null, ct);
        Check(!r.Ok && r.Error!.Contains("not in the mod store"), "withdrawn mod cannot be installed", r.Error);
        PublishIndex(s, "\"b5\"", baseMods);

        Console.WriteLine("stale list");
        var metaPath = Path.Combine(mods, ".store", "cache", "index.meta.json");
        await ModStore.ListAsync(refresh: true, ct);
        ModStore.ForgetIndex();
        var meta = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(metaPath))!;
        meta["CheckedUtc"] = DateTime.UtcNow.AddHours(-1);
        File.WriteAllText(metaPath, meta.ToJsonString());
        gets = s.IndexGets;
        await ModStore.ListAsync(refresh: false, ct);
        Check(s.IndexGets == gets + 1, "saved list older than 15 minutes is checked again");

        await ValidatorTests(s);
        await DetailsTests(s, root);

        CreatorTests(root, mods);
        ModApiTests(mods);

        Console.WriteLine("uninstall");
        var u = ModStore.Uninstall("lib-core");
        Check(!u.Ok && u.Error!.Contains("needed"), "uninstall refuses a dependency in use", u.Error);
        u = ModStore.Uninstall("hand-made");
        Check(!u.Ok && Directory.Exists(Path.Combine(mods, "hand-made")), "uninstall refuses hand-added mod");
        u = ModStore.Uninstall("needs-lib");
        Check(u.Ok && !Directory.Exists(Path.Combine(mods, "needs-lib")), "uninstall needs-lib", u.Error);
        u = ModStore.Uninstall("lib-core");
        Check(u.Ok && !Directory.Exists(Path.Combine(mods, "lib-core")), "uninstall lib-core afterwards", u.Error);
        u = ModStore.Uninstall("alpha");
        Check(u.Ok && !Directory.Exists(Path.Combine(mods, "alpha")) && !File.Exists(Path.Combine(mods, ".store", "alpha.json")),
            "uninstall alpha removes folder + receipt", u.Error);
        Check(!(ConfigManager.Game.ActiveMods ?? []).Contains("alpha"), "uninstall drops alpha from ActiveMods");

        Console.WriteLine("offline");
        s.Dispose();
        ModStore.ForgetIndex();
        list = await ModStore.ListAsync(refresh: true, ct);
        Check(list.Ok && list.Warning != null && list.Value!.Count > 0, "offline refresh falls back to cache with warning",
            list.Error);
        ModStore.ForgetIndex();
        list = await ModStore.ListAsync(refresh: false, ct);
        Check(list.Ok && list.Warning == null && list.Value!.Count > 0, "cold start reads disk cache", list.Error);
        r = await ModStore.InstallAsync("alpha", null, ct);
        Check(!r.Ok && !Directory.Exists(Path.Combine(mods, "alpha")), "offline install fails cleanly", r.Error);

        Console.WriteLine("local index / schema");
        var localIndex = Path.Combine(root, "local-index.json");
        File.WriteAllText(localIndex, "{ \"schemaVersion\": 1, \"mods\": [] }");
        ConfigManager.Game.StoreIndexUrl = localIndex;
        list = await ModStore.ListAsync(refresh: true, ct);
        Check(list.Ok && list.Value!.Count == 0, "local path index (empty)", list.Error);
        File.WriteAllText(localIndex, "{ \"schemaVersion\": 2, \"mods\": [] }");
        list = await ModStore.ListAsync(refresh: true, ct);
        Check(!list.Ok && list.Error!.Contains("update the launcher"), "newer schema asks for a launcher update", list.Error);
        ConfigManager.Game.StoreIndexUrl = "http://example.com/index.json";
        list = await ModStore.ListAsync(refresh: true, ct);
        Check(!list.Ok && list.Error!.Contains("https"), "plain http index refused", list.Error);
        ConfigManager.Game.StoreEnabled = false;
        list = await ModStore.ListAsync(refresh: true, ct);
        Check(!list.Ok, "StoreEnabled=false blocks the store");

        Console.WriteLine("versions");
        Check(StoreVersion.Compare("1.10.0", "1.9") > 0, "1.10.0 > 1.9");
        Check(StoreVersion.Compare("1.0.0-beta", "1.0.0") < 0, "1.0.0-beta < 1.0.0");
        Check(StoreVersion.Compare("3.0", "3.0.0") == 0, "3.0 == 3.0.0");
    }

    static string IndexText(params object[] mods) => JsonSerializer.Serialize(new { schemaVersion = 1, mods });

    static async Task ValidatorTests(Server s)
    {
        Console.WriteLine("index validator");
        StoreValidator.AllowLoopback = true;

        async Task Expect(string what, string json, string? baseJson, string? error, string? look = null)
        {
            var rep = new StoreValidator.Report();
            await StoreValidator.CheckAsync(json, baseJson, offline: false, rep);
            var text = rep.ToString();
            bool ok = error == null ? rep.Ok : !rep.Ok && text.Contains(error, StringComparison.OrdinalIgnoreCase);
            if (look != null) ok &= text.Contains(look, StringComparison.OrdinalIgnoreCase);
            Check(ok, what, text);
        }

        object V(string id, string version, byte[]? zip = null, string[]? deps = null, string? sha = null, string? file = null) =>
            Entry(s, new Pub(id, version, zip ?? ModZip(id, version, deps), Deps: deps, ShaOverride: sha, File: file));

        var one = IndexText(V("val-a", "1.0.0"));
        await Expect("good index passes", one, null, null);
        await Expect("empty index passes", IndexText(), null, null);
        await Expect("unknown field refused", one.Replace("\"kind\"", "\"knd\""), null, "knd");
        await Expect("double id refused", IndexText(V("val-a", "1.0.0"), V("VAL-A", "1.0.0")), null, "listed twice");
        await Expect("Windows device name refused", IndexText(V("con", "1.0.0")), null, "invalid id");
        await Expect("shell text in version refused", IndexText(V("val-a", "1.0.0-$(id)", file: "v.zip")), null, "invalid version");
        await Expect("wrong sha refused", IndexText(V("val-a", "1.0.0", sha: new string('1', 64))), null, "sha256");
        await Expect("missing dependency refused", IndexText(V("val-a", "1.0.0", deps: ["ghost"])), null, "not in the store");
        await Expect("dependency loop refused",
            IndexText(V("val-a", "1.0.0", deps: ["val-b"]), V("val-b", "1.0.0", deps: ["val-a"])), null, "loop");
        await Expect("dependencies must match mod.json",
            IndexText(V("val-b", "1.0.0"), V("val-a", "1.0.0", zip: ModZip("val-a", "1.0.0", ["val-b"]))), null, "differ from mod.json");
        await Expect("mod.json id must match", IndexText(V("val-a", "1.0.0", zip: ModZip("other", "1.0.0"))), null, "mod.json id");
        await Expect("mod.json version must match", IndexText(V("val-a", "1.0.0", zip: ModZip("val-a", "2.0.0"))), null, "mod.json version");
        await Expect("game data file name refused", IndexText(V("val-a", "1.0.0",
            zip: Zip(z => { Add(z, "mod.json", ModJson("val-a", "1.0.0")); Add(z, "disc/x.txt", "x"); }))), null, "game data");
        await Expect("renamed disc image refused", IndexText(V("val-a", "1.0.0",
            zip: Zip(z => { Add(z, "mod.json", ModJson("val-a", "1.0.0")); Add(z, "art.png", "MComprHD"); }))), null, "CHD");
        await Expect("network and process calls flagged", IndexText(V("val-a", "1.0.0",
            zip: Zip(z => { Add(z, "mod.json", ModJson("val-a", "1.0.0")); Add(z, "A.cs", "//\nProcess.Start(\"x\");"); }))),
            null, null, "A.cs:2 uses Process.Start");

        await Expect("released version cannot change",
            IndexText(V("val-a", "1.0.0", zip: ModZip("val-a", "1.0.0", extraName: "n.txt"), file: "val-a-new.zip")), one, "must not change");
        var two = IndexText(Entry(s, new Pub("val-a", "1.0.0", ModZip("val-a", "1.0.0")), new Pub("val-a", "1.1.0", ModZip("val-a", "1.1.0"))));
        s.Files.Remove("val-a-1.0.0.zip");
        await Expect("new version passes, old file not downloaded again", two, two.Replace("1.1.0", "1.0.9"), null);
        await Expect("removal is flagged", IndexText(), one, null, "removed from the store");
        await Expect("other owner refused", one.Replace("http://localhost", "http://127.0.0.1"), one, "earlier versions are on");
        await Expect("reason needed for a withdrawal", "{\"schemaVersion\":1,\"mods\":[],\"blocked\":[{\"id\":\"val-a\"}]}", null, "reason is missing");

        Console.WriteLine("submission form");
        s.Files["sub.zip"] = ModZip("val-new", "1.0.0");
        string Form(string link, string box = "- [x] yes", string desc = "Nice \"mod\" `$(id)` @someone") =>
            $"### Zip download link\n\n{link}\n\n### Category\n\nqol\n\n### Platforms\n\nAll platforms\n\n### Mod page\n\n_No response_\n\n"
            + $"### Oldest launcher version\n\n3.0\n\n### No game data\n\n{box}\n\n### Description\n\n{desc}\n\n### What is new in this version\n\n_No response_\n";
        async Task<(string? Json, string Title, StoreValidator.Report Rep)> Submit(string body, string index)
        {
            var rep = new StoreValidator.Report();
            var (json, title) = await StoreValidator.SubmitAsync(body, "someone", index, rep);
            return (json, title, rep);
        }
        var sub = await Submit(Form(s.Base + "sub.zip"), one);
        Check(sub.Json != null && sub.Title == "Store: add val-new 1.0.0", "new mod becomes an entry", sub.Rep.ToString());
        var parsed = StoreIndex.Parse(sub.Json ?? "{}", out _);
        var added = parsed.Mods.FirstOrDefault(m => m.Id == "val-new");
        Check(parsed.Mods.Count == 2 && added is { Category: "qol", Kind: "code", NoGameData: true, Homepage: null }
              && added.Description.Contains("$(id)") && added.Versions[0].Downloads[0].Platforms.Length == 0, "entry fields");
        var again = await Submit(Form(s.Base + "sub.zip"), sub.Json ?? one);
        Check(again.Json == null && again.Rep.ToString().Contains("already in the store"), "same version twice refused");
        s.Files["sub2.zip"] = ModZip("val-new", "1.1.0");
        var upd = await Submit(Form(s.Base + "sub2.zip"), sub.Json ?? one);
        Check(upd.Title == "Store: update val-new 1.1.0"
              && StoreIndex.Parse(upd.Json ?? "{}", out _).Mods.First(m => m.Id == "val-new").Versions.Count == 2,
            "new version added to the same entry", upd.Rep.ToString());
        Check((await Submit(Form(s.Base + "sub.zip", box: "- [ ] yes"), one)).Json == null, "box not ticked refused");
        StoreValidator.AllowLoopback = false;
        Check((await Submit(Form(s.Base + "sub.zip"), one)).Json == null, "link that is not a GitHub release refused");
        Check((await Submit(Form("https://github.com/a/b/raw/main/x.zip"), one)).Json == null, "GitHub link outside releases refused");
        var other = await Submit(Form("https://github.com/victim/b/releases/download/v1/x.zip"), one);
        Check(other.Json == null && other.Rep.ToString().Contains("account 'victim'"), "form sent from another account refused", other.Rep.ToString());

        Console.WriteLine("author and id");
        async Task Identity(string what, string id, string author, string account, string? error, bool listed = false)
        {
            var hex = new string('a', 64);
            string Index(params string[] versions) => IndexText(new
            {
                id, name = "N", author, noGameData = true,
                versions = versions.Select(v => new
                {
                    version = v,
                    downloads = new[] { new { url = $"https://github.com/{account}/r/releases/download/{v}/m.zip", sha256 = hex, size = 1 } },
                }),
            });
            var rep = new StoreValidator.Report();
            await StoreValidator.CheckAsync(listed ? Index("1.1.0", "1.0.0") : Index("1.0.0"), listed ? Index("1.0.0") : IndexText(), offline: true, rep);
            Check(error == null ? rep.Ok : !rep.Ok && rep.ToString().Contains(error), what, rep.ToString());
        }
        await Identity("account as author and in the id passes", "some-one.mod", "Some-One", "some-one", null);
        await Identity("another author name refused", "some-one.mod", "Famous", "some-one", "the author is 'Famous'");
        await Identity("id without the account refused", "mod", "some-one", "some-one", "must start with 'some-one.'");
        await Identity("id of another account refused", "famous.mod", "some-one", "some-one", "must start with 'some-one.'");
        await Identity("mod already listed with an older id can be updated", "mod", "some-one", "some-one", null, listed: true);
        var clean = new StoreValidator.Report();
        clean.Error("a```b~~~c\n\u202Ed");
        Check(!clean.ToString().Contains('`') && !clean.ToString().Contains('~') && !clean.ToString().Contains('\u202E'),
            "report text cannot leave its code block");
    }

    static async Task Rejected(string id, string expect)
    {
        var r = await ModStore.InstallAsync(id, null, CancellationToken.None);
        bool clean = !Directory.Exists(Path.Combine(AppPaths.ModsDir, id))
                     && !File.Exists(Path.Combine(AppPaths.ModsDir, ".store", id + ".json"));
        Check(!r.Ok && r.Error!.Contains(expect, StringComparison.OrdinalIgnoreCase) && clean,
            $"{id} refused ({expect})", r.Error);
    }

    sealed class SyncProgress(Action<double> on) : IProgress<double>
    {
        public void Report(double value) => on(value);
    }
}
