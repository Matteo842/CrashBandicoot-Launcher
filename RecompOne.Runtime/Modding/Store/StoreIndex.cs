using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RecompOne.Runtime.Modding.Store;

/// <summary>store/index.json, schemaVersion 1. Format doc: store/README.md.</summary>
public sealed class StoreIndexFile
{
    public const int CurrentSchema = 1;

    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("mods")] public List<StoreIndexMod> Mods { get; set; } = [];
    /// <summary>Withdrawn mods: hidden from the list, and switched off where the store installed them.</summary>
    [JsonPropertyName("blocked")] public List<StoreIndexBlock> Blocked { get; set; } = [];
}

/// <summary>One withdrawn mod. Without <see cref="Sha256"/> every version is withdrawn.</summary>
public sealed class StoreIndexBlock
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("sha256")] public string[] Sha256 { get; set; } = [];
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
}

public sealed class StoreIndexMod
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    /// <summary>Copy of the newest version's README.md, at most <see cref="ModDetails.MaxLength"/> characters.</summary>
    [JsonPropertyName("details")] public string? Details { get; set; }
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("homepage")] public string? Homepage { get; set; }
    [JsonPropertyName("iconUrl")] public string? IconUrl { get; set; }
    [JsonPropertyName("screenshots")] public string[] Screenshots { get; set; } = [];
    [JsonPropertyName("noGameData")] public bool NoGameData { get; set; }
    [JsonPropertyName("versions")] public List<StoreIndexVersion> Versions { get; set; } = [];
}

public sealed class StoreIndexVersion
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("minLauncher")] public string MinLauncher { get; set; } = "";
    [JsonPropertyName("dependencies")] public string[] Dependencies { get; set; } = [];
    [JsonPropertyName("changelog")] public string Changelog { get; set; } = "";
    [JsonPropertyName("downloads")] public List<StoreIndexDownload> Downloads { get; set; } = [];
}

public sealed class StoreIndexDownload
{
    [JsonPropertyName("platforms")] public string[] Platforms { get; set; } = [];
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}

/// <summary>Index mod resolved for one launcher version + platform.</summary>
internal sealed record ResolvedMod(
    StoreEntry Entry, bool Compatible, StoreIndexDownload? Download);

public static partial class StoreIndex
{
    public const long MaxIndexBytes = 8L << 20;
    public const long MaxDownloadBytes = 1L << 30;

    static readonly JsonSerializerOptions _json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex IdRegex();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex ShaRegex();

    public static readonly string[] KnownPlatforms = ["windows", "linux", "macos", "android"];

    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && IdRegex().IsMatch(id) && !id.EndsWith('.');

    public static bool IsValidSha(string? sha) => !string.IsNullOrEmpty(sha) && ShaRegex().IsMatch(sha);

    /// <summary>https anywhere; plain http only to this machine (local testing).</summary>
    public static bool IsAllowedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        return u.Scheme == Uri.UriSchemeHttp && u.IsLoopback;
    }

    static string? OptionalHttps(string? url) =>
        !string.IsNullOrWhiteSpace(url) && IsAllowedDownloadUrl(url) ? url.Trim() : null;

    public static StoreIndexFile Parse(string json, out string? error)
    {
        error = null;
        StoreIndexFile? file;
        try { file = JsonSerializer.Deserialize<StoreIndexFile>(json, _json); }
        catch (JsonException ex)
        {
            error = $"store index is not valid JSON: {ex.Message}";
            return new StoreIndexFile();
        }
        if (file == null)
        {
            error = "store index is empty";
            return new StoreIndexFile();
        }
        if (file.SchemaVersion <= 0)
        {
            error = "store index has no schemaVersion";
            return new StoreIndexFile();
        }
        if (file.SchemaVersion > StoreIndexFile.CurrentSchema)
        {
            error = $"store index uses format {file.SchemaVersion}; update the launcher to read it";
            return new StoreIndexFile();
        }
        file.Mods ??= [];
        file.Blocked = (file.Blocked ?? []).Where(b => b != null && IsValidId(b.Id)).ToList();
        return file;
    }

    /// <summary>The highest version, or null. Its first download holds the README.md that <c>details</c> copies.</summary>
    public static StoreIndexVersion? Newest(StoreIndexMod mod) => (mod.Versions ?? [])
        .Where(v => v != null).MaxBy(v => v.Version, Comparer<string>.Create(StoreVersion.Compare));

    /// <summary>Why this exact download is withdrawn, or null. <paramref name="sha256"/> null = the whole mod.</summary>
    public static string? BlockReason(IEnumerable<StoreIndexBlock>? blocks, string id, string? sha256)
    {
        if (blocks == null) return null;
        foreach (var b in blocks)
        {
            if (!string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
            bool whole = b.Sha256 is not { Length: > 0 };
            if (!whole && (sha256 == null
                    || !b.Sha256.Any(s => string.Equals(s?.Trim(), sha256.Trim(), StringComparison.OrdinalIgnoreCase))))
                continue;
            return string.IsNullOrWhiteSpace(b.Reason) ? "Withdrawn from the mod store." : b.Reason.Trim();
        }
        return null;
    }

    /// <summary>
    /// Validate and resolve every mod. Invalid entries (no noGameData, bad id, no valid
    /// download) are dropped with a log line. Duplicate ids: first wins.
    /// </summary>
    internal static List<ResolvedMod> Resolve(StoreIndexFile file, string? launcherVersion, string platform)
    {
        var list = new List<ResolvedMod>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in file.Mods)
        {
            if (mod == null) continue;
            var why = ValidateMod(mod);
            if (why != null)
            {
                Console.WriteLine($"[Store] skipping index entry '{mod.Id}': {why}");
                continue;
            }
            if (!seen.Add(mod.Id)) continue;
            if (BlockReason(file.Blocked, mod.Id, null) != null) continue;
            var r = ResolveMod(mod, file.Blocked, launcherVersion, platform);
            if (r != null) list.Add(r);
        }
        list.Sort((a, b) => string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    static string? ValidateMod(StoreIndexMod mod)
    {
        if (!IsValidId(mod.Id)) return "invalid id";
        if (!mod.NoGameData) return "missing \"noGameData\": true";
        if (string.IsNullOrWhiteSpace(mod.Name)) return "missing name";
        if (mod.Versions == null || mod.Versions.Count == 0) return "no versions";
        return null;
    }

    static bool ValidDownload(StoreIndexDownload? d) =>
        d != null
        && IsAllowedDownloadUrl(d.Url)
        && IsValidSha(d.Sha256)
        && d.Size > 0 && d.Size <= MaxDownloadBytes;

    static bool MatchesPlatform(StoreIndexDownload d, string platform) =>
        d.Platforms == null || d.Platforms.Length == 0
        || d.Platforms.Any(p => string.Equals(p?.Trim(), platform, StringComparison.OrdinalIgnoreCase));

    static ResolvedMod? ResolveMod(StoreIndexMod mod, List<StoreIndexBlock> blocked,
        string? launcherVersion, string platform)
    {
        var versions = mod.Versions
            .Where(v => v != null && StoreVersion.IsValid(v.Version))
            .Select(v => (v, downloads: (v.Downloads ?? [])
                .Where(d => ValidDownload(d) && BlockReason(blocked, mod.Id, d.Sha256) == null).ToList()))
            .Where(x => x.downloads.Count > 0)
            .OrderByDescending(x => x.v.Version, Comparer<string>.Create(StoreVersion.Compare))
            .ToList();
        if (versions.Count == 0)
        {
            Console.WriteLine($"[Store] skipping index entry '{mod.Id}': no version with a valid download");
            return null;
        }

        foreach (var (v, downloads) in versions)
        {
            if (!LauncherOk(v.MinLauncher, launcherVersion)) continue;
            var d = downloads.FirstOrDefault(x => MatchesPlatform(x, platform));
            if (d == null) continue;
            return new ResolvedMod(ToEntry(mod, v, downloads, d), true, d);
        }

        var (newest, newestDl) = versions[0];
        return new ResolvedMod(ToEntry(mod, newest, newestDl, newestDl[0]), false, null);
    }

    static bool LauncherOk(string? minLauncher, string? launcherVersion)
    {
        if (string.IsNullOrWhiteSpace(minLauncher)) return true;
        if (string.IsNullOrWhiteSpace(launcherVersion)) return true; // unknown host version
        return StoreVersion.Compare(launcherVersion, minLauncher) >= 0;
    }

    static StoreEntry ToEntry(StoreIndexMod mod, StoreIndexVersion v,
        List<StoreIndexDownload> downloads, StoreIndexDownload chosen)
    {
        string[] platforms = downloads.Any(d => d.Platforms == null || d.Platforms.Length == 0)
            ? []
            : downloads.SelectMany(d => d.Platforms)
                .Select(p => p.Trim().ToLowerInvariant())
                .Where(p => p.Length > 0)
                .Distinct()
                .ToArray();
        string kind = (mod.Kind ?? "").Trim().ToLowerInvariant();
        if (kind != "assets") kind = "code";
        string category = string.IsNullOrWhiteSpace(mod.Category) ? "gameplay" : mod.Category.Trim().ToLowerInvariant();

        return new StoreEntry(
            mod.Id, mod.Name.Trim(), (mod.Author ?? "").Trim(), v.Version.Trim(),
            (mod.Description ?? "").Trim(), category, kind, platforms,
            (v.MinLauncher ?? "").Trim(),
            chosen.Url.Trim(), chosen.Sha256.Trim().ToLowerInvariant(), chosen.Size,
            OptionalHttps(mod.Homepage), OptionalHttps(mod.IconUrl),
            (mod.Screenshots ?? []).Select(OptionalHttps).Where(s => s != null).Select(s => s!).ToArray(),
            (v.Dependencies ?? []).Where(IsValidId).ToArray())
        {
            Changelog = (v.Changelog ?? "").Trim(),
            Details = ModDetails.Normalize(mod.Details),
        };
    }
}
