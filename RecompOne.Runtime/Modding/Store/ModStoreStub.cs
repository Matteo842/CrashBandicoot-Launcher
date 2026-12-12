// STUB: replaced by store-backend branch.
// Fake ModStore so the store UI can be built and tested without the backend.
// No networking: a fixed list, simulated download progress, and a tiny mod.json
// (no code, no assets) plus a mods/.store/<id>.json receipt per "install".
// Test switches: CRASH_STORE_STUB_OFF=1 (store hidden), CRASH_STORE_STUB_OFFLINE=1 (list fails).

using System.Text.Json;

namespace RecompOne.Runtime.Modding.Store;

public static class ModStore
{
    static readonly object Gate = new();

    static readonly StoreEntry[] Fake =
    [
        new("stub-spin-trail", "Spin Trail", "Example Author", "1.2.0",
            "Draws a short colour trail behind Crash's spin attack. Original effect drawn by the author; no game art.",
            "gameplay", "code", [], "3.0", "https://example.invalid/spin-trail.zip", new string('0', 64), 48_000,
            "https://example.invalid/spin-trail", null, [], []),
        new("stub-hd-hud", "HD HUD Font", "Pixel Person", "0.9.1",
            "Redrawn HUD digits and lives counter at 4x resolution. Every glyph is the author's own drawing.",
            "textures", "assets", [], "3.0", "https://example.invalid/hd-hud.zip", new string('1', 64), 3_400_000,
            null, null, [], []),
        new("stub-quick-retry", "Quick Retry", "QoL Crew", "2.0.0",
            "Hold Select for one second to restart from the last checkpoint. Needs the Spin Trail helper library (installed with it).",
            "qol", "code", ["windows", "linux", "macos"], "3.0", "https://example.invalid/quick-retry.zip", new string('2', 64), 22_500,
            null, null, [], ["stub-spin-trail"]),
        new("stub-ambient-pack", "Ambient Jungle Loops", "Sound Maker", "1.0.0",
            "Original ambient loops recorded by the author for jungle levels.",
            "audio", "assets", [], "3.0", "https://example.invalid/ambient.zip", new string('3', 64), 12_800_000,
            null, null, [], []),
        new("stub-broken-download", "Broken Download (test)", "Stub", "1.0.0",
            "Test entry: the simulated download always fails at 60% so error handling can be checked.",
            "tools", "assets", [], "3.0", "https://example.invalid/broken.zip", new string('4', 64), 1_000_000,
            null, null, [], []),
        new("stub-future-mod", "Future Mod (test)", "Stub", "5.0.0",
            "Test entry: needs launcher 9.0, so it shows as incompatible.",
            "gameplay", "code", [], "9.0", "https://example.invalid/future.zip", new string('5', 64), 10_000,
            null, null, [], []),
    ];

    // Versions the stub pretends are newer than the installed copy (update test).
    static readonly Dictionary<string, string> NewerVersion = new(StringComparer.OrdinalIgnoreCase)
    {
        ["stub-hd-hud"] = "1.0.0",
    };

    public static bool StoreEnabled => Environment.GetEnvironmentVariable("CRASH_STORE_STUB_OFF") != "1";

    public static string IndexUrl => "https://example.invalid/store/index.json";

    static string ReceiptDir => Path.Combine(AppPaths.ModsDir, ".store");

    static string? ReceiptVersion(string id)
    {
        try
        {
            var path = Path.Combine(ReceiptDir, id + ".json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : "";
        }
        catch
        {
            return null;
        }
    }

    static StoreEntry Current(StoreEntry e) =>
        NewerVersion.TryGetValue(e.Id, out var v) && ReceiptVersion(e.Id) is { } installed && installed != v
            ? e with { Version = v }
            : e;

    static IReadOnlyList<StoreItem> Snapshot()
    {
        lock (Gate)
        {
            var list = new List<StoreItem>();
            foreach (var raw in Fake)
            {
                var e = Current(raw);
                var installed = ReceiptVersion(e.Id);
                InstallState state;
                if (e.MinLauncher == "9.0") state = InstallState.Incompatible;
                else if (installed == null) state = InstallState.NotInstalled;
                else if (installed != e.Version) state = InstallState.UpdateAvailable;
                else state = InstallState.Installed;
                list.Add(new StoreItem(e, state, installed));
            }
            return list;
        }
    }

    public static async Task<StoreResult<IReadOnlyList<StoreItem>>> ListAsync(bool refresh, CancellationToken ct)
    {
        try
        {
            await Task.Delay(refresh ? 900 : 350, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(null, "Cancelled.");
        }
        if (Environment.GetEnvironmentVariable("CRASH_STORE_STUB_OFFLINE") == "1")
            return new(null, "Could not reach the store (stub offline mode).");
        return new(Snapshot(), null);
    }

    public static Task<StoreResult<IReadOnlyList<StoreItem>>> CheckUpdatesAsync(CancellationToken ct) =>
        ListAsync(false, ct);

    public static Task<StoreResult<bool>> InstallAsync(string id, IProgress<double>? progress, CancellationToken ct) =>
        FakeDownloadAsync(id, progress, ct, withDependencies: true);

    public static Task<StoreResult<bool>> UpdateAsync(string id, IProgress<double>? progress, CancellationToken ct) =>
        FakeDownloadAsync(id, progress, ct, withDependencies: false);

    static async Task<StoreResult<bool>> FakeDownloadAsync(string id, IProgress<double>? progress, CancellationToken ct, bool withDependencies)
    {
        var raw = Fake.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (raw == null) return new(false, $"Unknown mod '{id}'.");
        var entry = Current(raw);
        if (entry.MinLauncher == "9.0") return new(false, "This mod needs a newer launcher.");

        var targets = new List<StoreEntry>();
        if (withDependencies)
            foreach (var dep in entry.Dependencies)
                if (Fake.FirstOrDefault(e => e.Id == dep) is { } d && ReceiptVersion(d.Id) == null)
                    targets.Add(Current(d));
        targets.Add(entry);

        const int steps = 25;
        try
        {
            for (var i = 1; i <= steps; i++)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                var frac = (double)i / steps;
                if (entry.Id == "stub-broken-download" && frac >= 0.6)
                    return new(false, "Download failed: connection reset (simulated).");
                progress?.Report(frac);
            }
        }
        catch (OperationCanceledException)
        {
            return new(false, "Cancelled.");
        }

        try
        {
            lock (Gate)
            {
                foreach (var t in targets)
                    WriteFakeMod(t);
            }
        }
        catch (Exception ex)
        {
            return new(false, "Could not write the mod: " + ex.Message);
        }
        return new(true, null);
    }

    static void WriteFakeMod(StoreEntry e)
    {
        var dir = Path.Combine(AppPaths.ModsDir, e.Id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mod.json"), JsonSerializer.Serialize(new
        {
            id = e.Id,
            name = e.Name,
            version = e.Version,
            author = e.Author,
            category = e.Category,
        }));
        Directory.CreateDirectory(ReceiptDir);
        File.WriteAllText(Path.Combine(ReceiptDir, e.Id + ".json"), JsonSerializer.Serialize(new
        {
            id = e.Id,
            version = e.Version,
            sha256 = e.Sha256,
            source = IndexUrl,
        }));
    }

    public static StoreResult<bool> Uninstall(string id)
    {
        lock (Gate)
        {
            var receipt = Path.Combine(ReceiptDir, id + ".json");
            if (!File.Exists(receipt))
                return new(false, "Only mods installed from the store can be removed here.");
            try
            {
                var dir = Path.Combine(AppPaths.ModsDir, id);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                File.Delete(receipt);
                return new(true, null);
            }
            catch (Exception ex)
            {
                return new(false, "Could not remove the mod: " + ex.Message);
            }
        }
    }
}
