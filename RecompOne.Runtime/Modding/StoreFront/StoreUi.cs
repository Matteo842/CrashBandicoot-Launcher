using System.Text.Json;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Modding.Store;

namespace RecompOne.Runtime.Modding.StoreFront;

/// <summary>Where an installed mod came from (Mods → Installed tab).</summary>
public enum ModSource { Manual, Store, Sample }

/// <summary>
/// UI-agnostic helpers shared by every Mods/Store screen (WinForms, Avalonia, Android, in-game ImGui):
/// texts, filtering, enable/disable through settings.json, and install/update jobs.
/// Only calls the <see cref="ModStore"/> contract; owns no networking.
/// </summary>
public static class StoreUi
{
    public const string NoticeTitle = "Before you install mods";

    /// <summary>One-time notice before the first install (docs/MOD_STORE_PLAN.md, "Legal shape of the store").</summary>
    public const string NoticeText =
        "Mods in the store are made by third parties, not by this project. " +
        "The project does not review mod code line by line.\n\n" +
        "Mods marked \"Runs code\" contain C# that runs on your computer with your permissions. " +
        "Install them only from authors you trust.\n\n" +
        "Store mods must be the author's own work. Mods that contain game data (textures, audio or disc files " +
        "from the original game) are not allowed. The store lists only names and links; files download " +
        "from each author's own page.";

    public const string RestartNote = "C# mods and hooks apply after a game restart. Asset packs can hot-reload.";

    public const string RunsCodeNote = "Runs code: this mod contains C# that runs on your computer.";

    public const string ManualHint = "Mods you drop into the mods folder by hand are never changed by the store.";

    public static readonly string[] CategoryKeys = ["all", "gameplay", "textures", "audio", "qol", "tools"];

    public static string CategoryTitle(string key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "all" => "All",
        "gameplay" => "Gameplay",
        "textures" => "Textures",
        "audio" => "Audio",
        "qol" => "Quality of life",
        "tools" => "Tools",
        var k => char.ToUpperInvariant(k[0]) + k[1..],
    };

    /// <summary>Category filter keys: the fixed set plus any extra category found in the list.</summary>
    public static IReadOnlyList<string> Categories(IEnumerable<StoreItem>? items)
    {
        var keys = new List<string>(CategoryKeys);
        if (items != null)
            foreach (var c in items.Select(i => (i.Entry.Category ?? "").Trim().ToLowerInvariant()).Distinct())
                if (c.Length > 0 && !keys.Contains(c))
                    keys.Add(c);
        return keys;
    }

    public static IReadOnlyList<StoreItem> Filter(IEnumerable<StoreItem>? items, string? search, string? category)
    {
        if (items == null) return [];
        var q = (search ?? "").Trim();
        var cat = (category ?? "all").Trim().ToLowerInvariant();
        return items
            .Where(i => cat is "" or "all" || string.Equals(i.Entry.Category, cat, StringComparison.OrdinalIgnoreCase))
            .Where(i => q.Length == 0
                || i.Entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Entry.Author.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Entry.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Entry.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.State == InstallState.Incompatible ? 1 : 0)
            .ThenBy(i => i.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool RunsCode(StoreEntry e) => string.Equals(e.Kind, "code", StringComparison.OrdinalIgnoreCase);

    public static string KindLabel(StoreEntry e) => RunsCode(e) ? "C# code" : "Assets only";

    /// <summary>Text shown on a withdrawn mod, or null.</summary>
    public static string? BlockedNote(StoreItem item) =>
        item.BlockedReason == null ? null : BlockedNote(item.BlockedReason);

    public static string BlockedNote(string reason) => "Withdrawn, the game does not load it. " + reason;

    /// <summary>Why an installed mod is withdrawn, or null.</summary>
    public static string? BlockedReason(string id) => ModStore.BlockedReason(id);

    /// <summary>
    /// Launcher start: refresh the withdrawn list, then (through <paramref name="onUi"/>, on the UI
    /// thread) turn withdrawn mods off and hand over a message when one of them was on.
    /// </summary>
    public static void CheckBlockedAtStart(Action<Action> onUi, Action<string> show)
    {
        _ = Task.Run(async () =>
        {
            await ModStore.RefreshBlockedAsync(CancellationToken.None).ConfigureAwait(false);
            onUi(() =>
            {
                var off = ModStore.DisableBlocked();
                if (off.Count > 0) show(string.Join("\n\n", off.Select(m => $"{m.Name}: {m.Reason}")));
            });
        }).ContinueWith(t => Console.WriteLine($"[Store] withdrawn check failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public const string BlockedTitle = "Mod turned off";
    public const string BlockedHelp =
        "The mod store withdrew this mod, so it was turned off. Open Mods, Store to update or uninstall it.";

    /// <summary>
    /// "How to use" text of the details page, or null. The installed version shows its own file;
    /// before an install or an update it is the store's copy.
    /// </summary>
    public static string? Details(StoreItem item)
    {
        var own = item.State == InstallState.Installed
            ? ModDetails.Read(Path.Combine(AppPaths.ModsDir, item.Entry.Id)) : null;
        return own ?? (item.Entry.Details.Length > 0 ? item.Entry.Details : null);
    }

    public static string StateLabel(StoreItem item) => item.BlockedReason != null ? "Withdrawn" : item.State switch
    {
        InstallState.Installed => "Installed",
        InstallState.UpdateAvailable => "Update " + item.Entry.Version,
        InstallState.Incompatible => "Not compatible",
        _ => "",
    };

    public static string FormatSize(long bytes) => bytes switch
    {
        <= 0 => "?",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} MB",
    };

    public static string PlatformsLabel(StoreEntry e) =>
        e.Platforms is { Length: > 0 } p ? string.Join(", ", p) : "All platforms";

    public static string NeedsLabel(StoreEntry e) =>
        $"Platforms: {PlatformsLabel(e)}" + (e.MinLauncher.Length > 0 ? $"    Needs launcher {e.MinLauncher}+" : "");

    // ---- Installed mods ----

    public static ModSource SourceOf(string id, string? author)
    {
        if (!string.IsNullOrWhiteSpace(id) && File.Exists(Path.Combine(AppPaths.ModsDir, ".store", id + ".json")))
            return ModSource.Store;
        if (string.Equals(author, "CrashBandicoot.Launcher", StringComparison.OrdinalIgnoreCase))
            return ModSource.Sample;
        return ModSource.Manual;
    }

    public static string SourceLabel(ModSource s) => s switch
    {
        ModSource.Store => "Store",
        ModSource.Sample => "Sample",
        _ => "Manual",
    };

    // ---- Mods with a window of their own (IModTool) ----

    /// <summary>Installed mods that can be opened now: they have a tool and are turned on (saved).</summary>
    public static HashSet<string> OpenableTools() => OperatingSystem.IsAndroid() ? []
        : ModLoader.DiscoverInfos().Where(m => m.Tool && IsEnabled(m.Id)).Select(m => m.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long the Open button stays off: the first time the tool is compiled, about ten seconds.</summary>
    public const int ToolStartMs = 8000;

    public const string ToolFailedTitle = "The tool did not open";
    public const string ToolFailedHelp =
        "Check in Mods, Store that the mod is up to date. If it is, tell its author what the log file says.";

    /// <summary>Opens the mod's tool. <paramref name="failed"/> gets a message (through
    /// <paramref name="onUi"/>) when it does not start or ends with an error.</summary>
    public static void OpenTool(string id, Action<Action> onUi, Action<string> failed)
    {
        var process = ModLoader.StartTool(id);
        string message = $"{id} stopped with an error. Details are in the file logs/{Path.GetFileName(ModLoader.ToolLogPath)} of the game folder.";
        if (process == null)
        {
            failed(message);
            return;
        }
        _ = Task.Run(async () =>
        {
            using (process)
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                if (process.ExitCode != 0) onUi(() => failed(message));
            }
        });
    }

    // ---- Last store list (update badges on the Installed tab) ----

    static volatile IReadOnlyList<StoreItem>? _last;

    public static IReadOnlyList<StoreItem>? LastList => _last;

    public static void Remember(IReadOnlyList<StoreItem>? list)
    {
        if (list != null) _last = list;
    }

    public static StoreItem? Find(string id) =>
        _last?.FirstOrDefault(i => string.Equals(i.Entry.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool HasUpdate(string id) => Find(id)?.State == InstallState.UpdateAvailable;

    // ---- settings.json ----

    public static bool NoticeAccepted => ConfigManager.Game.ModStoreNoticeAccepted;

    public static void AcceptNotice()
    {
        ConfigManager.Game.ModStoreNoticeAccepted = true;
        ConfigManager.SaveGame();
    }

    public static bool IsEnabled(string id) =>
        ConfigManager.Game.ModsConfigured
        && BlockedReason(id) == null
        && (ConfigManager.Game.ActiveMods ?? []).Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Enable/disable one mod the way the Mods sheets save: <c>ModsConfigured = true</c> and the id in or
    /// out of <c>ActiveMods</c>. Before the first save nothing loads, so the list then starts empty.
    /// </summary>
    public static void SetEnabled(string id, bool enabled)
    {
        var g = ConfigManager.Game;
        var list = g.ModsConfigured ? new List<string>(g.ActiveMods ?? []) : [];
        list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (enabled && BlockedReason(id) == null) list.Add(id);
        g.ModsConfigured = true;
        g.ActiveMods = list;
        ConfigManager.SaveGame();
    }

    // ---- Icons (optional; https only, small, memory cache, never blocks the UI thread) ----

    const int MaxImageBytes = 1024 * 1024;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<byte[]?>> _images = new();
    static readonly Lazy<HttpClient> _http = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(8) });

    /// <summary>Bytes of a store icon/screenshot, or null (bad URL, too big, offline). Cached per URL.</summary>
    public static Task<byte[]?> FetchImageAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
            return Task.FromResult<byte[]?>(null);
        return _images.GetOrAdd(url, static u => Task.Run(async () =>
        {
            try
            {
                using var resp = await _http.Value.GetAsync(u, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                if (resp.Content.Headers.ContentLength is > MaxImageBytes) return null;
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                return bytes.Length is > 0 and <= MaxImageBytes ? bytes : null;
            }
            catch
            {
                return null;
            }
        }));
    }

    /// <summary>Start an install or update. <paramref name="done"/> runs on a pool thread.</summary>
    public static StoreJob Start(StoreItem item, Action<StoreJob>? done = null)
    {
        var job = new StoreJob(item.Entry.Id, item.Entry.Name, item.State == InstallState.UpdateAvailable);
        job.Run(done);
        return job;
    }
}

/// <summary>
/// One running install/update: progress, cancel and result as plain fields, so callback UIs
/// (WinForms, Avalonia, Android) and polled UIs (ImGui) use the same object.
/// </summary>
public sealed class StoreJob
{
    readonly CancellationTokenSource _cts = new();
    double _progress;

    internal StoreJob(string id, string name, bool update)
    {
        Id = id;
        Name = name;
        IsUpdate = update;
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsUpdate { get; }
    public double Progress => Volatile.Read(ref _progress);
    public bool Done { get; private set; }
    public bool Succeeded { get; private set; }
    public bool Cancelled => _cts.IsCancellationRequested;
    public string? Error { get; private set; }

    public string Verb => IsUpdate ? "Updating" : "Installing";

    public void Cancel()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal void Run(Action<StoreJob>? done)
    {
        var progress = new SyncProgress(this);
        _ = Task.Run(async () =>
        {
            StoreResult<bool> r;
            try
            {
                r = IsUpdate
                    ? await ModStore.UpdateAsync(Id, progress, _cts.Token).ConfigureAwait(false)
                    : await ModStore.InstallAsync(Id, progress, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                r = new(false, "Cancelled.");
            }
            catch (Exception ex)
            {
                r = new(false, ex.Message);
            }
            Succeeded = r.Error == null && r.Value;
            Error = Succeeded ? null : (_cts.IsCancellationRequested ? "Cancelled." : r.Error ?? "Install failed.");
            Done = true;
            try { done?.Invoke(this); } catch { /* UI callback */ }
        });
    }

    /// <summary>Plain IProgress (no SynchronizationContext capture): UIs read <see cref="Progress"/>.</summary>
    sealed class SyncProgress(StoreJob job) : IProgress<double>
    {
        public void Report(double value) => Volatile.Write(ref job._progress, Math.Clamp(value, 0, 1));
    }
}
