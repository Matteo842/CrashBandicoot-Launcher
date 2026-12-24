using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Modding.Store;

/// <summary>
/// Mod store client: index fetch + cache, install / update / uninstall of store mods.
/// No UI. All calls are thread-safe and report network trouble through
/// <see cref="StoreResult{T}.Error"/> instead of throwing. Contract: docs/MOD_STORE_PLAN.md.
/// </summary>
public static class ModStore
{
    public const string DefaultIndexUrl =
        "https://raw.githubusercontent.com/Matteo842/CrashBandicoot-Launcher/main/store/index.json";

    static readonly TimeSpan IndexTimeout = TimeSpan.FromSeconds(15);
    static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    /// <summary>A list older than this is checked again (one conditional GET) when the store opens.</summary>
    static readonly TimeSpan IndexMaxAge = TimeSpan.FromMinutes(15);

    static readonly SemaphoreSlim _indexGate = new(1, 1);
    static readonly SemaphoreSlim _opGate = new(1, 1);
    static readonly object _configGate = new();
    static (string Url, StoreIndexFile File, string? Warning, DateTime AtUtc)? _mem;
    static readonly object _blockGate = new();
    static Dictionary<string, List<StoreIndexBlock>>? _blocks; // by index URL, mirrors BlocksPath
    static string? _blocksFrom;
    static string? _launcherVersion;
    static bool _launcherVersionSet;

    static readonly Lazy<HttpClient> _http = new(() =>
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("CrashBandicoot-Recompiled", SafeUaVersion()));
        return c;
    });

    // ------------------------------------------------------------------ settings

    /// <summary>settings.json <c>StoreEnabled</c> (default on).</summary>
    public static bool StoreEnabled => ConfigManager.Game.StoreEnabled;

    /// <summary>settings.json <c>StoreIndexUrl</c>, else <see cref="DefaultIndexUrl"/>.</summary>
    public static string IndexUrl =>
        string.IsNullOrWhiteSpace(ConfigManager.Game.StoreIndexUrl)
            ? DefaultIndexUrl
            : ConfigManager.Game.StoreIndexUrl.Trim();

    /// <summary>
    /// Version compared with an index version's <c>minLauncher</c>. Desktop: entry assembly
    /// informational version. Android has no usable entry assembly, so the host sets this
    /// (app version name). Null = unknown: <c>minLauncher</c> is not enforced.
    /// </summary>
    public static string? LauncherVersion
    {
        get
        {
            if (!_launcherVersionSet)
            {
                _launcherVersion = DetectLauncherVersion();
                _launcherVersionSet = true;
            }
            return _launcherVersion;
        }
        set
        {
            _launcherVersion = string.IsNullOrWhiteSpace(value) ? null : value.Split('+')[0].Trim();
            _launcherVersionSet = true;
        }
    }

    /// <summary>"windows", "linux", "macos" or "android".</summary>
    public static string Platform =>
        OperatingSystem.IsAndroid() ? "android"
        : OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsLinux() ? "linux"
        : "unknown";

    static string ModsDir => AppPaths.ModsDir;
    static string StoreDir => Path.Combine(ModsDir, ".store");
    static string TmpDir => Path.Combine(StoreDir, "tmp");
    static string CachePath => Path.Combine(StoreDir, "cache", "index.json");
    static string CacheMetaPath => Path.Combine(StoreDir, "cache", "index.meta.json");
    static string BlocksPath => Path.Combine(StoreDir, "cache", "blocked.json");

    // ------------------------------------------------------------------ public API

    public static async Task<StoreResult<IReadOnlyList<StoreItem>>> ListAsync(bool refresh, CancellationToken ct)
    {
        var (file, error, warning) = await LoadIndexAsync(refresh, ct).ConfigureAwait(false);
        if (file == null) return StoreResult<IReadOnlyList<StoreItem>>.Fail(error ?? "store index unavailable");
        try
        {
            var resolved = StoreIndex.Resolve(file, LauncherVersion, Platform);
            var local = LocalMods();
            var items = resolved.Select(r => ToItem(r, local)).ToList();
            // Installed mods that were withdrawn stay visible so the user can see why and uninstall them.
            var listed = resolved.Select(r => r.Entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, have) in local)
                if (have.Receipt != null && !listed.Contains(id) && BlockedReason(id) is { } why)
                    items.Add(WithdrawnItem(have, why));
            return StoreResult<IReadOnlyList<StoreItem>>.Success(items, warning);
        }
        catch (Exception ex)
        {
            return StoreResult<IReadOnlyList<StoreItem>>.Fail($"store list failed: {ex.Message}");
        }
    }

    public static async Task<StoreResult<IReadOnlyList<StoreItem>>> CheckUpdatesAsync(CancellationToken ct)
    {
        var all = await ListAsync(refresh: true, ct).ConfigureAwait(false);
        if (!all.Ok) return all;
        IReadOnlyList<StoreItem> updates = all.Value!.Where(i => i.State == InstallState.UpdateAvailable).ToList();
        return StoreResult<IReadOnlyList<StoreItem>>.Success(updates, all.Warning);
    }

    /// <summary>Install <paramref name="id"/> and any missing dependencies. Does not touch ActiveMods.</summary>
    public static async Task<StoreResult<bool>> InstallAsync(string id, IProgress<double>? progress, CancellationToken ct)
    {
        if (!await EnterOp(ct).ConfigureAwait(false)) return StoreResult<bool>.Fail("Cancelled.");
        try
        {
            var (byId, err) = await ResolvedIndexAsync(id, ct).ConfigureAwait(false);
            if (byId == null) return StoreResult<bool>.Fail(err!);

            var local = LocalMods();
            if (local.TryGetValue(id, out var have))
            {
                progress?.Report(1);
                return StoreResult<bool>.Success(true,
                    have.Receipt == null ? $"'{id}' is already in mods/ (added by hand)" : null);
            }

            var plan = new List<ResolvedMod>();
            var planErr = PlanInstall(id, byId, local, plan, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (planErr != null) return StoreResult<bool>.Fail(planErr);

            var runErr = await RunPlanAsync(plan, replaceId: null, progress, ct).ConfigureAwait(false);
            return runErr == null ? StoreResult<bool>.Success(true) : StoreResult<bool>.Fail(runErr);
        }
        catch (OperationCanceledException) { return StoreResult<bool>.Fail("Cancelled."); }
        catch (Exception ex) { return StoreResult<bool>.Fail($"install failed: {ex.Message}"); }
        finally { _opGate.Release(); }
    }

    /// <summary>Update a store-installed mod to the newest compatible version (and add new dependencies).</summary>
    public static async Task<StoreResult<bool>> UpdateAsync(string id, IProgress<double>? progress, CancellationToken ct)
    {
        if (!await EnterOp(ct).ConfigureAwait(false)) return StoreResult<bool>.Fail("Cancelled.");
        try
        {
            var local = LocalMods();
            if (!local.TryGetValue(id, out var have)) return StoreResult<bool>.Fail($"'{id}' is not installed");
            if (have.Receipt == null)
                return StoreResult<bool>.Fail($"'{id}' was added by hand; the store does not change it");

            var (byId, err) = await ResolvedIndexAsync(id, ct).ConfigureAwait(false);
            if (byId == null) return StoreResult<bool>.Fail(err!);
            var r = byId[id];
            if (!r.Compatible)
                return StoreResult<bool>.Fail($"no version of '{id}' runs on this launcher/platform");
            if (StoreVersion.Compare(r.Entry.Version, have.Receipt.Version) <= 0)
            {
                progress?.Report(1);
                return StoreResult<bool>.Success(false, $"'{id}' is up to date");
            }

            var plan = new List<ResolvedMod>();
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
            foreach (var dep in r.Entry.Dependencies)
            {
                var e = PlanInstall(dep, byId, local, plan, visiting, requiredBy: id);
                if (e != null) return StoreResult<bool>.Fail(e);
            }
            plan.Add(r);

            var runErr = await RunPlanAsync(plan, replaceId: id, progress, ct).ConfigureAwait(false);
            return runErr == null ? StoreResult<bool>.Success(true) : StoreResult<bool>.Fail(runErr);
        }
        catch (OperationCanceledException) { return StoreResult<bool>.Fail("Cancelled."); }
        catch (Exception ex) { return StoreResult<bool>.Fail($"update failed: {ex.Message}"); }
        finally { _opGate.Release(); }
    }

    /// <summary>
    /// Remove a mod the store installed (folder + receipt) and drop it from ActiveMods.
    /// Refuses mods added by hand and mods another installed mod depends on.
    /// </summary>
    public static StoreResult<bool> Uninstall(string id)
    {
        if (!StoreIndex.IsValidId(id)) return StoreResult<bool>.Fail($"invalid mod id '{id}'");
        if (!_opGate.Wait(TimeSpan.FromSeconds(30)))
            return StoreResult<bool>.Fail("the store is busy with another install");
        try
        {
            var receipt = StoreReceipt.Load(StoreDir, id);
            if (receipt == null)
                return StoreResult<bool>.Fail($"'{id}' was not installed by the store; remove it from mods/ by hand");

            var users = ModLoader.DiscoverInfos(ModsDir)
                .Where(m => !string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)
                            && m.Dependencies.Contains(id, StringComparer.OrdinalIgnoreCase))
                .Select(m => m.Name.Length > 0 ? m.Name : m.Id)
                .ToList();
            if (users.Count > 0)
                return StoreResult<bool>.Fail($"'{id}' is needed by: {string.Join(", ", users)}");

            var target = Path.Combine(ModsDir, id);
            if (Directory.Exists(target))
            {
                var info = ReadModJson(target);
                if (info == null || !string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase))
                    return StoreResult<bool>.Fail($"mods/{id} no longer holds the store install; leaving it alone");
                Directory.CreateDirectory(TmpDir);
                var trash = Path.Combine(TmpDir, $"{id}-{Token()}-del");
                Directory.Move(target, trash);
                DeleteTree(trash);
            }
            File.Delete(StoreReceipt.PathFor(StoreDir, id));
            RemoveFromActive(id);
            return StoreResult<bool>.Success(true);
        }
        catch (Exception ex) { return StoreResult<bool>.Fail($"uninstall failed: {ex.Message}"); }
        finally { _opGate.Release(); }
    }

    /// <summary>
    /// Enable or disable a mod in settings.json, the same way the launcher Mods sheets save:
    /// sets <c>ModsConfigured</c>, edits <c>ActiveMods</c>, saves.
    /// </summary>
    public static StoreResult<bool> SetActive(string id, bool active)
    {
        if (string.IsNullOrWhiteSpace(id)) return StoreResult<bool>.Fail("empty mod id");
        if (active && BlockedReason(id) is { } why) return StoreResult<bool>.Fail($"'{id}' was withdrawn: {why}");
        try
        {
            lock (_configGate)
            {
                var game = ConfigManager.Game;
                var list = (game.ActiveMods ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
                if (active) list.Add(id);
                game.ModsConfigured = true;
                game.ActiveMods = list;
                ConfigManager.SaveGame();
            }
            return StoreResult<bool>.Success(true);
        }
        catch (Exception ex) { return StoreResult<bool>.Fail($"saving settings failed: {ex.Message}"); }
    }

    /// <summary>Drop the in-memory index so the next list re-reads cache or network.</summary>
    public static void ForgetIndex() => _mem = null;

    // ------------------------------------------------------------------ withdrawn mods

    /// <summary>
    /// Why the installed copy of <paramref name="id"/> is withdrawn, or null. Only mods the
    /// store installed (receipt) can be withdrawn, and only by the index they came from;
    /// mods added by hand are never affected. Uses the saved list, so it works offline.
    /// </summary>
    public static string? BlockedReason(string? id)
    {
        if (!StoreIndex.IsValidId(id)) return null;
        Dictionary<string, List<StoreIndexBlock>> all;
        lock (_blockGate) all = LoadBlocks();
        if (all.Count == 0 || !all.Values.Any(l => l.Any(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase))))
            return null;
        var receipt = StoreReceipt.Load(StoreDir, id!);
        if (receipt == null || !File.Exists(Path.Combine(ModsDir, id!, "mod.json"))) return null;
        return all.TryGetValue(receipt.IndexUrl, out var blocks)
            ? StoreIndex.BlockReason(blocks, receipt.Id, receipt.Sha256)
            : null;
    }

    /// <summary>Same as <see cref="BlockedReason(string)"/>, for the copy at <paramref name="sourcePath"/> only.</summary>
    internal static string? BlockedReason(ModInfo mod) =>
        PathEquals(mod.SourcePath, Path.Combine(ModsDir, mod.Id)) ? BlockedReason(mod.Id) : null;

    /// <summary>
    /// Fetch the index once so the withdrawn list is current. Does nothing (no request) when the
    /// store is off or never installed anything. Errors are ignored: the saved list still applies.
    /// </summary>
    public static async Task RefreshBlockedAsync(CancellationToken ct)
    {
        try
        {
            if (!StoreEnabled || !HasReceipts()) return;
            await LoadIndexAsync(refresh: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { Console.WriteLine($"[Store] withdrawn list not refreshed: {ex.Message}"); }
    }

    /// <summary>
    /// Take withdrawn mods out of ActiveMods and return the ones that were on (name + reason),
    /// for a one-time message. The game refuses to load them in any case.
    /// </summary>
    public static IReadOnlyList<(string Id, string Name, string Reason)> DisableBlocked()
    {
        var hit = new List<(string, string, string)>();
        try
        {
            foreach (var id in (ConfigManager.Game.ActiveMods ?? []).ToList())
            {
                if (BlockedReason(id) is not { } why) continue;
                var name = ReadModJson(Path.Combine(ModsDir, id))?.Name;
                hit.Add((id, string.IsNullOrWhiteSpace(name) ? id : name, why));
                RemoveFromActive(id);
                Console.WriteLine($"[Store] {id} was withdrawn and is now off: {why}");
            }
        }
        catch (Exception ex) { Console.WriteLine($"[Store] disabling withdrawn mods failed: {ex.Message}"); }
        return hit;
    }

    static bool HasReceipts() =>
        Directory.Exists(StoreDir) && Directory.EnumerateFiles(StoreDir, "*.json").Any();

    /// <summary>Call with <see cref="_blockGate"/> held.</summary>
    static Dictionary<string, List<StoreIndexBlock>> LoadBlocks()
    {
        var path = BlocksPath;
        if (_blocks != null && _blocksFrom == path) return _blocks;
        Dictionary<string, List<StoreIndexBlock>>? d = null;
        try
        {
            if (File.Exists(path))
                d = JsonSerializer.Deserialize<Dictionary<string, List<StoreIndexBlock>>>(File.ReadAllText(path));
        }
        catch (Exception ex) { Console.WriteLine($"[Store] withdrawn list unreadable: {ex.Message}"); }
        _blocksFrom = path;
        return _blocks = d ?? [];
    }

    static void SaveBlocks(string url, StoreIndexFile file)
    {
        lock (_blockGate)
        {
            var all = LoadBlocks();
            var old = all.GetValueOrDefault(url);
            if (file.Blocked.Count == 0 && old == null) return;
            if (old != null && JsonSerializer.Serialize(old) == JsonSerializer.Serialize(file.Blocked)) return;
            var next = new Dictionary<string, List<StoreIndexBlock>>(all);
            if (file.Blocked.Count == 0) next.Remove(url);
            else next[url] = file.Blocked;
            _blocks = next;
            try { WriteAtomic(BlocksPath, JsonSerializer.Serialize(next)); }
            catch (Exception ex) { Console.WriteLine($"[Store] withdrawn list write failed: {ex.Message}"); }
        }
    }

    static StoreItem WithdrawnItem(LocalMod have, string why)
    {
        var info = have.Info;
        var r = have.Receipt!;
        bool code = false;
        long bytes = 0;
        try
        {
            foreach (var f in new DirectoryInfo(Path.Combine(ModsDir, r.Id)).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                bytes += f.Length;
                code |= f.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { /* details only */ }
        var entry = new StoreEntry(r.Id, string.IsNullOrWhiteSpace(info?.Name) ? r.Id : info!.Name,
            info?.Author ?? "", r.Version, "This mod is no longer in the store.",
            string.IsNullOrWhiteSpace(info?.Category) ? "gameplay" : info!.Category.Trim().ToLowerInvariant(),
            code ? "code" : "assets", [], "", r.Source, r.Sha256, bytes, null, null, [], []);
        return new StoreItem(entry, InstallState.Installed, r.Version) { ManagedByStore = true, BlockedReason = why };
    }

    // ------------------------------------------------------------------ index

    /// <summary>Remember a list that was just read, and its withdrawn mods.</summary>
    static void SetMem(string url, StoreIndexFile file, string? warning)
    {
        _mem = (url, file, warning, DateTime.UtcNow);
        SaveBlocks(url, file);
    }

    static async Task<(StoreIndexFile? File, string? Error, string? Warning)> LoadIndexAsync(bool refresh, CancellationToken ct)
    {
        if (!StoreEnabled) return (null, "The mod store is turned off in settings (StoreEnabled).", null);
        try { await _indexGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (null, "Cancelled.", null); }
        try
        {
            var url = IndexUrl;
            if (!refresh && _mem is { } m && m.Url == url && Fresh(m.AtUtc)) return (m.File, null, m.Warning);

            if (TryLocalPath(url, out var localPath))
            {
                try
                {
                    var fi = new FileInfo(localPath);
                    if (!fi.Exists) return (null, $"store index not found: {localPath}", null);
                    if (fi.Length > StoreIndex.MaxIndexBytes) return (null, "store index file is too large", null);
                    var f = StoreIndex.Parse(await File.ReadAllTextAsync(localPath, ct).ConfigureAwait(false), out var perr);
                    if (perr != null) return (null, perr, null);
                    SetMem(url, f, null);
                    return (f, null, null);
                }
                catch (OperationCanceledException) { return (null, "Cancelled.", null); }
                catch (Exception ex) { return (null, $"reading the store index failed: {ex.Message}", null); }
            }

            if (!StoreIndex.IsAllowedDownloadUrl(url))
                return (null, $"store index URL must be https: {url}", null);

            var meta = ReadMeta();
            bool cacheUsable = meta != null && meta.Url == url && File.Exists(CachePath);
            if (!refresh && cacheUsable && Fresh(meta!.CheckedUtc))
            {
                var cached = ParseCache(out var cerr);
                if (cached != null)
                {
                    SetMem(url, cached, null);
                    return (cached, null, null);
                }
                Console.WriteLine($"[Store] cached index unreadable: {cerr}");
                cacheUsable = false;
            }

            string? netError;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(IndexTimeout);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (cacheUsable && !string.IsNullOrEmpty(meta!.ETag)
                    && EntityTagHeaderValue.TryParse(meta.ETag, out var etag))
                    req.Headers.IfNoneMatch.Add(etag);
                if (cacheUsable && meta!.LastModified is { } lm)
                    req.Headers.IfModifiedSince = lm;

                using var resp = await _http.Value.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotModified && cacheUsable)
                {
                    var cached = ParseCache(out var cerr);
                    if (cached != null)
                    {
                        meta!.CheckedUtc = DateTime.UtcNow;
                        WriteMeta(meta);
                        SetMem(url, cached, null);
                        return (cached, null, null);
                    }
                    netError = $"cached index unreadable: {cerr}";
                }
                else if (!resp.IsSuccessStatusCode)
                {
                    netError = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
                }
                else
                {
                    var text = await ReadCappedStringAsync(resp, StoreIndex.MaxIndexBytes, cts.Token).ConfigureAwait(false);
                    if (text == null)
                    {
                        netError = "store index is too large";
                    }
                    else
                    {
                        var f = StoreIndex.Parse(text, out var perr);
                        if (perr == null)
                        {
                            SaveCache(text, new IndexMeta
                            {
                                Url = url,
                                ETag = resp.Headers.ETag?.ToString(),
                                LastModified = resp.Content.Headers.LastModified,
                                SavedUtc = DateTime.UtcNow,
                                CheckedUtc = DateTime.UtcNow,
                            });
                            SetMem(url, f, null);
                            return (f, null, null);
                        }
                        // A newer schema is not "offline": tell the user to update.
                        if (perr.Contains("update the launcher", StringComparison.Ordinal))
                            return (null, perr, null);
                        netError = perr;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (null, "Cancelled.", null);
            }
            catch (OperationCanceledException) { netError = "timed out"; }
            catch (HttpRequestException ex) { netError = ex.Message; }
            catch (IOException ex) { netError = ex.Message; }

            // Offline / server trouble: fall back to the last good copy of this URL.
            if (meta != null && meta.Url == url && File.Exists(CachePath))
            {
                var cached = ParseCache(out _);
                if (cached != null)
                {
                    var when = meta.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    var warn = $"Could not reach the mod store ({netError}). Showing the list saved on {when}.";
                    SetMem(url, cached, warn);
                    return (cached, null, warn);
                }
            }
            return (null, $"Could not reach the mod store: {netError}", null);
        }
        finally { _indexGate.Release(); }
    }

    /// <summary>False also for times in the future (clock changed).</summary>
    static bool Fresh(DateTime utc) => (DateTime.UtcNow - utc).Duration() < IndexMaxAge;

    static async Task<(Dictionary<string, ResolvedMod>? ById, string? Error)> ResolvedIndexAsync(string id, CancellationToken ct)
    {
        if (!StoreIndex.IsValidId(id)) return (null, $"invalid mod id '{id}'");
        for (int pass = 0; pass < 2; pass++)
        {
            var (file, error, _) = await LoadIndexAsync(refresh: pass == 1, ct).ConfigureAwait(false);
            if (file == null) return (null, error);
            var byId = StoreIndex.Resolve(file, LauncherVersion, Platform)
                .ToDictionary(r => r.Entry.Id, StringComparer.OrdinalIgnoreCase);
            if (byId.ContainsKey(id)) return (byId, null);
        }
        return (null, $"'{id}' is not in the mod store");
    }

    sealed class IndexMeta
    {
        public string Url { get; set; } = "";
        public string? ETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public DateTime SavedUtc { get; set; }
        public DateTime CheckedUtc { get; set; }
    }

    static IndexMeta? ReadMeta()
    {
        try
        {
            return File.Exists(CacheMetaPath)
                ? JsonSerializer.Deserialize<IndexMeta>(File.ReadAllText(CacheMetaPath))
                : null;
        }
        catch { return null; }
    }

    static void WriteMeta(IndexMeta meta)
    {
        try { WriteAtomic(CacheMetaPath, JsonSerializer.Serialize(meta)); }
        catch (Exception ex) { Console.WriteLine($"[Store] index cache meta write failed: {ex.Message}"); }
    }

    static void SaveCache(string text, IndexMeta meta)
    {
        try
        {
            WriteAtomic(CachePath, text);
            WriteAtomic(CacheMetaPath, JsonSerializer.Serialize(meta));
        }
        catch (Exception ex) { Console.WriteLine($"[Store] index cache write failed: {ex.Message}"); }
    }

    static StoreIndexFile? ParseCache(out string? error)
    {
        error = null;
        try
        {
            var f = StoreIndex.Parse(File.ReadAllText(CachePath), out error);
            return error == null ? f : null;
        }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    static bool TryLocalPath(string url, out string path)
    {
        path = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            if (!u.IsFile) return false;
            path = u.LocalPath;
            return true;
        }
        if (Path.IsPathRooted(url)) { path = Path.GetFullPath(url); return true; }
        return false;
    }

    static async Task<string?> ReadCappedStringAsync(HttpResponseMessage resp, long cap, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength > cap) return null;
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > cap) return null;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    // ------------------------------------------------------------------ local state

    sealed record LocalMod(ModInfo? Info, StoreReceipt? Receipt);

    /// <summary>Installed mods by id: store receipts (folder still present) + hand-added mods.</summary>
    static Dictionary<string, LocalMod> LocalMods()
    {
        var map = new Dictionary<string, LocalMod>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in ModLoader.DiscoverInfos(ModsDir))
            map.TryAdd(info.Id, new LocalMod(info, null));

        if (Directory.Exists(StoreDir))
        {
            foreach (var path in Directory.EnumerateFiles(StoreDir, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (!StoreIndex.IsValidId(id)) continue;
                var receipt = StoreReceipt.Load(StoreDir, id);
                if (receipt == null) continue;
                var folder = Path.Combine(ModsDir, id);
                if (!map.TryGetValue(id, out var have) || have.Info == null
                    || !PathEquals(have.Info.SourcePath, folder))
                    continue; // stale receipt (folder removed or replaced by hand)
                map[id] = new LocalMod(have.Info, receipt);
            }
        }
        return map;
    }

    static StoreItem ToItem(ResolvedMod r, Dictionary<string, LocalMod> local)
    {
        if (local.TryGetValue(r.Entry.Id, out var have))
        {
            if (have.Receipt != null)
            {
                bool newer = r.Compatible && StoreVersion.Compare(r.Entry.Version, have.Receipt.Version) > 0;
                return new StoreItem(r.Entry, newer ? InstallState.UpdateAvailable : InstallState.Installed,
                    have.Receipt.Version) { ManagedByStore = true, BlockedReason = BlockedReason(r.Entry.Id) };
            }
            return new StoreItem(r.Entry, InstallState.Installed, have.Info?.Version);
        }
        return new StoreItem(r.Entry, r.Compatible ? InstallState.NotInstalled : InstallState.Incompatible, null);
    }

    // ------------------------------------------------------------------ install

    /// <summary>Depth-first: dependencies first, skipping anything already in mods/.</summary>
    static string? PlanInstall(string id, Dictionary<string, ResolvedMod> byId, Dictionary<string, LocalMod> local,
        List<ResolvedMod> plan, HashSet<string> visiting, string? requiredBy = null)
    {
        if (local.ContainsKey(id)) return null;
        if (plan.Any(p => string.Equals(p.Entry.Id, id, StringComparison.OrdinalIgnoreCase))) return null;
        if (!visiting.Add(id)) return $"dependency loop at '{id}'";
        if (!byId.TryGetValue(id, out var r))
            return requiredBy == null ? $"'{id}' is not in the mod store"
                : $"'{requiredBy}' needs '{id}', which is not installed and not in the mod store";
        if (!r.Compatible)
            return requiredBy == null ? $"no version of '{id}' runs on this launcher/platform"
                : $"'{requiredBy}' needs '{id}', which has no version for this launcher/platform";
        foreach (var dep in r.Entry.Dependencies)
        {
            var e = PlanInstall(dep, byId, local, plan, visiting, id);
            if (e != null) return e;
        }
        visiting.Remove(id);
        plan.Add(r);
        return null;
    }

    static async Task<string?> RunPlanAsync(List<ResolvedMod> plan, string? replaceId,
        IProgress<double>? progress, CancellationToken ct)
    {
        long total = Math.Max(1, plan.Sum(p => p.Entry.SizeBytes));
        long done = 0;
        foreach (var r in plan)
        {
            long before = done;
            long size = r.Entry.SizeBytes;
            Action<long> report = bytes => progress?.Report(Math.Clamp((before + bytes) / (double)total, 0, 1));
            bool replace = string.Equals(r.Entry.Id, replaceId, StringComparison.OrdinalIgnoreCase);
            var err = await InstallOneAsync(r, replace, report, ct).ConfigureAwait(false);
            if (err != null)
                return plan.Count > 1 ? $"{r.Entry.Id}: {err}" : err;
            done += size;
        }
        progress?.Report(1);
        return null;
    }

    static async Task<string?> InstallOneAsync(ResolvedMod r, bool replace, Action<long> report, CancellationToken ct)
    {
        var id = r.Entry.Id;
        var dl = r.Download!;
        Directory.CreateDirectory(TmpDir);
        var token = Token();
        var zipPath = Path.Combine(TmpDir, $"{id}-{token}.zip");
        var extractDir = Path.Combine(TmpDir, $"{id}-{token}");
        try
        {
            var err = await DownloadAsync(dl, zipPath, report, ct).ConfigureAwait(false);
            if (err != null) return err;

            err = SafeZip.ExtractMod(zipPath, extractDir, ct);
            if (err != null) return err;
            TryDelete(zipPath);

            var info = ReadModJson(extractDir);
            if (info == null) return "mod.json in the download is missing or invalid";
            if (!string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase))
                return $"mod.json id '{info.Id}' does not match the store id '{id}'";

            var target = Path.Combine(ModsDir, id);
            if (File.Exists(target + ".zip"))
                return $"mods/{id}.zip already exists (added by hand)";
            var clash = ModLoader.DiscoverInfos(ModsDir).FirstOrDefault(m =>
                string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase) && !PathEquals(m.SourcePath, target));
            if (clash != null)
                return $"another mod in mods/ already uses id '{id}' ({Path.GetFileName(clash.SourcePath)})";

            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(target))
            {
                if (!replace) return $"mods/{id} already exists (added by hand)";
                var backup = Path.Combine(TmpDir, $"{id}-{token}-old");
                Directory.Move(target, backup);
                try { Directory.Move(extractDir, target); }
                catch
                {
                    Directory.Move(backup, target);
                    throw;
                }
                DeleteTree(backup);
            }
            else
            {
                Directory.Move(extractDir, target);
            }

            new StoreReceipt
            {
                Id = id,
                Version = r.Entry.Version,
                Sha256 = r.Entry.Sha256,
                Source = dl.Url,
                IndexUrl = IndexUrl,
                Folder = id,
                InstalledUtc = DateTime.UtcNow,
            }.Save(StoreDir);
            Console.WriteLine($"[Store] installed {id} {r.Entry.Version}");
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return "Cancelled."; }
        catch (Exception ex) { return ex.Message; }
        finally
        {
            TryDelete(zipPath);
            if (Directory.Exists(extractDir)) DeleteTree(extractDir);
        }
    }

    static async Task<string?> DownloadAsync(StoreIndexDownload dl, string zipPath, Action<long> report, CancellationToken ct)
    {
        long expected = dl.Size;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(StallTimeout);
            using var resp = await _http.Value.GetAsync(dl.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return $"download failed: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
            var final = resp.RequestMessage?.RequestUri?.ToString();
            if (final != null && !StoreIndex.IsAllowedDownloadUrl(final))
                return "download was redirected to a non-https address";
            if (resp.Content.Headers.ContentLength is long cl && cl != expected)
                return $"download size {cl} does not match the store ({expected} bytes)";

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long got = 0;
            await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var dst = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                {
                    cts.CancelAfter(StallTimeout);
                    got += n;
                    if (got > expected)
                    {
                        dst.Close();
                        TryDelete(zipPath);
                        return $"download is larger than the store says ({expected} bytes); deleted";
                    }
                    hash.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                    report(got);
                }
            }
            if (got != expected)
            {
                TryDelete(zipPath);
                return $"download size {got} does not match the store ({expected} bytes); deleted";
            }
            var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(sha, dl.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(zipPath);
                return "checksum (sha256) does not match the store; the file was deleted";
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(zipPath);
            return "Cancelled.";
        }
        catch (OperationCanceledException)
        {
            TryDelete(zipPath);
            return "download stalled (timed out)";
        }
        catch (HttpRequestException ex)
        {
            TryDelete(zipPath);
            return $"download failed: {ex.Message}";
        }
        catch (IOException ex)
        {
            TryDelete(zipPath);
            return $"download failed: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------ helpers

    static async Task<bool> EnterOp(CancellationToken ct)
    {
        try { await _opGate.WaitAsync(ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    static void RemoveFromActive(string id)
    {
        lock (_configGate)
        {
            var game = ConfigManager.Game;
            var list = game.ActiveMods ?? [];
            if (list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) == 0) return;
            game.ActiveMods = list;
            ConfigManager.SaveGame();
        }
    }

    static ModInfo? ReadModJson(string dir)
    {
        try
        {
            var p = Path.Combine(dir, "mod.json");
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(p), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch { return null; }
    }

    static bool PathEquals(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    static string Token() => Guid.NewGuid().ToString("N")[..12];

    static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    static void DeleteTree(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) { Console.WriteLine($"[Store] could not delete {dir}: {ex.Message}"); }
    }

    static string? DetectLauncherVersion()
    {
        if (OperatingSystem.IsAndroid()) return null; // host sets LauncherVersion
        try
        {
            var v = Assembly.GetEntryAssembly()?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return string.IsNullOrWhiteSpace(v) ? null : v.Split('+')[0].Trim();
        }
        catch { return null; }
    }

    static string SafeUaVersion()
    {
        var v = LauncherVersion ?? "0";
        var clean = new string(v.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-').ToArray());
        return clean.Length == 0 ? "0" : clean;
    }
}
