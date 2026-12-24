using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RecompOne.Runtime.Modding.Store;

public sealed class PackOptions
{
    /// <summary>Exact zip path. Wins over <see cref="OutFolder"/>.</summary>
    public string? OutFile { get; init; }

    /// <summary>Folder that gets <c>&lt;id&gt;-&lt;version&gt;.zip</c>. Null: the current folder.</summary>
    public string? OutFolder { get; init; }

    /// <summary>Pack under this version and save it in the mod's <c>mod.json</c>. Null: keep the one there.</summary>
    public string? Version { get; init; }
}

public sealed class PackResult
{
    /// <summary>Why nothing was packed, or null on success.</summary>
    public string? Error { get; internal set; }

    /// <summary>Files that look like game data. Not empty: nothing was packed.</summary>
    public IReadOnlyList<string> Refused { get; internal set; } = [];

    /// <summary>Files left out of the zip (hidden files, build output, other zips, links).</summary>
    public IReadOnlyList<string> Skipped { get; internal set; } = [];

    /// <summary>The zip is good to install, but the author should look at these.</summary>
    public IReadOnlyList<string> Warnings { get; internal set; } = [];

    /// <summary>Not wrong, only what would make the mod better for players.</summary>
    public IReadOnlyList<string> Hints { get; internal set; } = [];

    public string ZipPath { get; internal set; } = "";
    public string Id { get; internal set; } = "";
    public string Version { get; internal set; } = "";
    public int FileCount { get; internal set; }
    public bool HasCode { get; internal set; }
    public long Size { get; internal set; }
    public string Sha256 { get; internal set; } = "";

    public bool Ok => Error == null;
    public string Kind => HasCode ? "code" : "assets";
}

/// <summary>
/// Turns a mod folder into the zip the store installs. The launcher's Create page and
/// <c>CrashBandicoot.ModTools pack</c> both call this. Same files, same zip, same sha256.
/// </summary>
public static partial class ModPackager
{
    public const string RefusedError = "refusing to pack files that look like game data:";
    public const string RefusedHelp =
        "Store mods must contain only your own work. Remove these files and pack again.";

    /// <summary>Longest name / author the store takes (same limit as the submission check).</summary>
    public const int MaxNameLength = 64;

    static readonly string[] SkippedFolders = [".git", ".vs", ".vscode", ".idea", ".cache", ".store", "bin", "obj"];
    static readonly DateTimeOffset FixedTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    static readonly JsonSerializerOptions _read = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // The submission check (StoreValidator) uses the same two patterns.
    [GeneratedRegex(@"^[0-9]{1,9}(\.[0-9]{1,9}){0,3}(-[0-9A-Za-z.-]{1,32})?$")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceNameRegex();

    /// <summary>Id that can be a mod folder on every system and a store id.</summary>
    public static bool IsValidId(string? id) => StoreIndex.IsValidId(id) && !DeviceNameRegex().IsMatch(id!);

    public static bool IsValidVersion(string? version) => version != null && VersionRegex().IsMatch(version);

    /// <summary>
    /// True when the store installed the mod in this folder: there is a receipt next to it
    /// (<c>mods/.store/&lt;id&gt;.json</c>), for the folder name or for the id in its mod.json.
    /// </summary>
    public static bool IsStoreInstalled(string modDir, string? id = null)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modDir));
        var parent = Path.GetDirectoryName(full);
        if (parent == null) return false;
        var store = Path.Combine(parent, ".store");
        return File.Exists(Path.Combine(store, Path.GetFileName(full) + ".json"))
               || IsValidId(id) && File.Exists(Path.Combine(store, id + ".json"));
    }

    /// <summary>The mod.json of a mod folder, or null when it is missing or not valid.</summary>
    public static ModInfo? ReadInfo(string modDir)
    {
        try { return JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(Path.Combine(modDir, "mod.json")), _read); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static PackResult Pack(string modDir, PackOptions? options = null)
    {
        var result = new PackResult();
        try
        {
            result.Error = Pack(Path.GetFullPath(modDir), options ?? new PackOptions(), result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            result.Error = ex.Message;
        }
        return result;
    }

    static string? Pack(string modDir, PackOptions options, PackResult result)
    {
        if (!Directory.Exists(modDir)) return $"Mod folder not found: {modDir}";
        var jsonPath = Path.Combine(modDir, "mod.json");
        if (!File.Exists(jsonPath)) return "mod.json not found in the mod folder.";

        var jsonText = File.ReadAllText(jsonPath);
        ModInfo? info;
        try { info = JsonSerializer.Deserialize<ModInfo>(jsonText, _read); }
        catch (JsonException ex) { return $"mod.json is not valid JSON: {ex.Message}"; }
        if (info == null || !IsValidId(info.Id))
            return "mod.json needs an \"id\": letters, digits, '.', '_', '-' (max 64, starts with a letter or digit).";

        byte[]? newManifest = null;
        if (options.Version != null)
        {
            var version = options.Version.Trim();
            if (!IsValidVersion(version)) return $"\"{version}\" is not a version. Use numbers with dots, like 1.0.0.";
            if (version != info.Version)
            {
                newManifest = WithVersion(jsonText, version);
                info.Version = version;
            }
        }
        if (!IsValidVersion(info.Version)) return "mod.json needs a \"version\" like 1.0.0.";
        if (string.IsNullOrWhiteSpace(info.Name)) return "mod.json needs a \"name\".";
        if (IsStoreInstalled(modDir, info.Id))
            return $"\"{info.Name}\" was installed from the mod store: it is its author's work and cannot be packed here.";

        var zipName = $"{info.Id}-{info.Version}.zip";
        var outPath = Path.GetFullPath(!string.IsNullOrWhiteSpace(options.OutFile) ? options.OutFile
            : !string.IsNullOrWhiteSpace(options.OutFolder) ? Path.Combine(options.OutFolder, zipName)
            : zipName);

        var files = new List<(string Full, string Rel)>();
        var refused = new List<string>();
        var skipped = new List<string>();
        Collect(modDir, modDir, outPath, files, refused, skipped);
        result.Refused = refused;
        result.Skipped = skipped;
        if (refused.Count > 0) return RefusedError;
        if (files.Sum(f => new FileInfo(f.Full).Length) > SafeZip.MaxTotalBytes)
            return "mod is larger than 2 GiB unpacked.";
        files.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));

        var oldSha = File.Exists(outPath) ? HashFile(outPath).Sha : null;
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var tmpOut = outPath + ".tmp";
        try
        {
            WriteZip(tmpOut, files, newManifest);
            if (VerifyInstallable(tmpOut, info.Id) is { } bad) return $"packed zip would not install: {bad}";
            File.Move(tmpOut, outPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpOut)) File.Delete(tmpOut);
        }

        var warnings = Warnings(modDir, info, files);
        result.Hints = CheckReadme(modDir, warnings);
        if (newManifest != null)
        {
            // The zip exists: from here on a problem is a warning, not a failed pack.
            try
            {
                var tmpJson = Path.Combine(modDir, ".mod.json.tmp");
                File.WriteAllBytes(tmpJson, newManifest);
                File.Move(tmpJson, jsonPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"The zip has version {info.Version}, but mod.json in the folder could not be changed: {ex.Message}");
            }
        }

        (result.Sha256, result.Size) = HashFile(outPath);
        if (oldSha != null && oldSha != result.Sha256)
            warnings.Add($"This replaced an older {Path.GetFileName(outPath)} with other content. If {info.Version} is already "
                         + "published, raise the version and pack again: a published file must never change.");
        if (result.Size > StoreIndex.MaxDownloadBytes)
            warnings.Add("The zip is larger than 1 GiB, which is the most the store takes.");
        result.Warnings = warnings;
        result.ZipPath = outPath;
        result.Id = info.Id;
        result.Version = info.Version;
        result.FileCount = files.Count;
        result.HasCode = files.Any(f => IsCode(f.Rel));
        return null;
    }

    static bool IsCode(string rel) => rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    static void WriteZip(string path, List<(string Full, string Rel)> files, byte[]? newManifest)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (full, rel) in files)
        {
            var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
            entry.LastWriteTime = FixedTime;
            entry.ExternalAttributes = 0;
            using Stream src = newManifest != null && rel == "mod.json"
                ? new MemoryStream(newManifest)
                : File.OpenRead(full);
            using var dst = entry.Open();
            src.CopyTo(dst);
        }
    }

    static void Collect(string root, string dir, string outPath, List<(string, string)> files,
        List<string> refused, List<string> skipped)
    {
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            var rel = Rel(root, sub);
            if (SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                skipped.Add(rel + "/");
                continue;
            }
            if (new DirectoryInfo(sub).LinkTarget != null)
            {
                skipped.Add(rel + "/ (link)");
                continue;
            }
            var why = GameDataRules.CheckFolder(rel);
            if (why != null && Directory.EnumerateFileSystemEntries(sub).Any())
            {
                refused.Add(why);
                continue;
            }
            Collect(root, sub, outPath, files, refused, skipped);
        }
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var rel = Rel(root, file);
            var name = Path.GetFileName(file);
            if (string.Equals(Path.GetFullPath(file), outPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFullPath(file), outPath + ".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.StartsWith('.') || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add(rel);
                continue;
            }
            if (new FileInfo(file).LinkTarget != null)
            {
                skipped.Add(rel + " (link)");
                continue;
            }
            var why = GameDataRules.Check(rel) ?? CheckContent(file, rel);
            if (why != null) { refused.Add(why); continue; }
            files.Add((file, rel));
        }
    }

    /// <summary>Game data under another name: the submission check refuses it too.</summary>
    static string? CheckContent(string file, string rel)
    {
        var head = new byte[2048];
        using var fs = File.OpenRead(file);
        int n = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return GameDataRules.CheckContent(head.AsSpan(0, n), fs.Length) is { } why ? $"'{rel}' {why}" : null;
    }

    static string Rel(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    static List<string> Warnings(string modDir, ModInfo info, List<(string Full, string Rel)> files)
    {
        var list = new List<string>();
        int content = files.Count(f => !ModDetails.IsReadme(f.Rel));   // mod.json and what the mod is made of
        if (content == 1)
            list.Add("The mod has no files besides mod.json, so it does nothing yet.");
        if (ModScaffold.GitHubName(info.Author) is not { } account || account != info.Author)
            list.Add("To publish this mod, \"author\" in mod.json must be your GitHub user name.");
        else if (!info.Id.StartsWith(ModScaffold.IdPrefix(account), StringComparison.OrdinalIgnoreCase))
            list.Add($"To publish this mod as a new one, its \"id\" in mod.json must start with \"{ModScaffold.IdPrefix(account)}\", "
                     + $"for example \"{ModScaffold.StoreId(account, info.Name)}\".");
        if (info.Name.Length > MaxNameLength)
            list.Add($"The name is longer than {MaxNameLength} characters. The store does not take it.");
        if (File.Exists(Path.Combine(AppPaths.ModsDir, ".store", info.Id + ".json")))
            list.Add($"The store has a mod with the id \"{info.Id}\", installed here. Publish this one only if that mod is yours.");

        if (info.Assets is not { } assets) return list;
        if (assets.Disc is { Length: > 0 })
            list.Add("The mod replaces disc files (\"disc\" in mod.json). The store does not list such mods.");
        var packed = files.Select(f => f.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = (assets.Textures ?? []).Select(t => t.File)
            .Concat((assets.Audio ?? []).Select(a => a.File))
            .Where(f => !packed.Contains(ModAssetFiles.NormalizeRel(f)))
            .ToList();
        if (missing.Count > 0)
            list.Add("mod.json lists files that are not in the mod: " + Short(missing) + ".");
        if (assets.HdTextures is { } hd)
        {
            var folder = ModAssetFiles.NormalizeRel(string.IsNullOrWhiteSpace(hd.Folder) ? "textures-hd" : hd.Folder);
            if (content > 1 && !packed.Any(p => p.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)
                                                    && p.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
                list.Add($"There are no PNG files in {folder}/.");
        }
        return list;
    }

    /// <summary>The store shows README.md as "How to use". Hints when there is nothing to show yet.</summary>
    static string[] CheckReadme(string modDir, List<string> warnings)
    {
        const string why = "Players see it as \"How to use\" in the store and in Mods.";
        if (ModDetails.Read(modDir) is not { } text)
            return [File.Exists(Path.Combine(modDir, ModDetails.FileName))
                ? $"{ModDetails.FileName} is still the example text, so it is not shown. Write there how to use the mod. {why}"
                : $"The mod has no {ModDetails.FileName}. Add one next to mod.json that says how to use the mod. {why}"];
        if (ModDetails.Problem(text) is { } problem)
            warnings.Add($"{ModDetails.FileName} {problem}. The store does not take it like this.");
        return ModDetails.HasStarterLines(text) ? [$"{ModDetails.FileName} still has lines of the example text (\"Write here …\")."] : [];
    }

    static string Short(List<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : "");

    /// <summary>
    /// The manifest text with another version, everything else (comments, order, unknown
    /// fields) left as the author wrote it. <paramref name="json"/> must already be valid.
    /// </summary>
    internal static byte[] WithVersion(string json, string version)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var value = JsonSerializer.SerializeToUtf8Bytes(version);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        int open = 0, start = -1, end = -1;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 0)
                open = (int)reader.BytesConsumed;
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1
                || !string.Equals(reader.GetString(), "version", StringComparison.OrdinalIgnoreCase))
                continue;
            reader.Read();
            start = (int)reader.TokenStartIndex;   // the last one wins, as in the deserializer
            end = (int)reader.BytesConsumed;
        }
        return start >= 0
            ? [.. bytes[..start], .. value, .. bytes[end..]]
            : [.. bytes[..open], .. "\n  \"version\": "u8, .. value, (byte)',', .. bytes[open..]];
    }

    /// <summary>Run the installer's own zip checks on a temp folder. Null = it installs.</summary>
    public static string? VerifyInstallable(string zipPath, string id)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cbr-pack-check-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var err = SafeZip.ExtractMod(zipPath, tmp);
            if (err != null) return err;
            var mj = Path.Combine(tmp, "mod.json");
            var info = JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(mj), _read);
            if (info == null || !string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase))
                return "mod.json id changed while packing";
            return null;
        }
        catch (JsonException ex) { return $"mod.json is not valid JSON: {ex.Message}"; }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
    }

    public static (string Sha, long Size) HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        var sha = Convert.ToHexStringLower(SHA256.HashData(fs));
        return (sha, fs.Length);
    }
}
