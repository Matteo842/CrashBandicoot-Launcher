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
static class StoreSelfTest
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

    static void PublishIndex(Server s, string etag, params object[] mods)
    {
        s.Files["index.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { schemaVersion = 1, mods }));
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
