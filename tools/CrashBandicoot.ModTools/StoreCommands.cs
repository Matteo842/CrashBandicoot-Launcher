using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.Modding.Store;

namespace CrashBandicoot.ModTools;

/// <summary><c>pack</c> and <c>index-entry</c>: author side of the mod store.</summary>
static class StoreCommands
{
    static readonly string[] SkippedFolders = [".git", ".vs", ".vscode", ".idea", ".cache", ".store", "bin", "obj"];
    static readonly DateTimeOffset FixedTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    static readonly JsonSerializerOptions _read = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ------------------------------------------------------------------ pack

    public static int Pack(CliArgs cli)
    {
        var modDir = Path.GetFullPath(cli.Require("mod"));
        if (!Directory.Exists(modDir))
            return Fail($"Mod folder not found: {modDir}");

        var jsonPath = Path.Combine(modDir, "mod.json");
        if (!File.Exists(jsonPath))
            return Fail("mod.json not found in the mod folder.");
        ModInfo? info;
        try { info = JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(jsonPath), _read); }
        catch (JsonException ex) { return Fail($"mod.json is not valid JSON: {ex.Message}"); }
        if (info == null || !StoreIndex.IsValidId(info.Id))
            return Fail("mod.json needs an \"id\": letters, digits, '.', '_', '-' (max 64, starts with a letter or digit).");
        if (!StoreVersion.IsValid(info.Version))
            return Fail("mod.json needs a \"version\" like 1.0.0.");
        if (string.IsNullOrWhiteSpace(info.Name))
            return Fail("mod.json needs a \"name\".");

        var outArg = cli.Get("out");
        var outPath = string.IsNullOrWhiteSpace(outArg) || outArg == "true"
            ? Path.GetFullPath($"{info.Id}-{info.Version}.zip")
            : Path.GetFullPath(outArg);
        if (Directory.Exists(outPath))
            outPath = Path.Combine(outPath, $"{info.Id}-{info.Version}.zip");

        var files = new List<(string Full, string Rel)>();
        var refused = new List<string>();
        var skipped = new List<string>();
        Collect(modDir, modDir, outPath, files, refused, skipped);

        if (refused.Count > 0)
        {
            Console.Error.WriteLine("error: refusing to pack files that look like game data:");
            foreach (var r in refused) Console.Error.WriteLine($"  {r}");
            Console.Error.WriteLine("Store mods must contain only your own work. Remove these files and pack again.");
            return 1;
        }
        foreach (var s in skipped) Console.WriteLine($"  skipped {s}");

        long total = files.Sum(f => new FileInfo(f.Full).Length);
        if (total > SafeZip.MaxTotalBytes)
            return Fail("mod is larger than 2 GiB unpacked.");

        files.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var tmpOut = outPath + ".tmp";
        using (var fs = new FileStream(tmpOut, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (full, rel) in files)
            {
                var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                entry.LastWriteTime = FixedTime;
                entry.ExternalAttributes = 0;
                using var src = File.OpenRead(full);
                using var dst = entry.Open();
                src.CopyTo(dst);
            }
        }
        File.Move(tmpOut, outPath, overwrite: true);

        var verify = VerifyInstallable(outPath, info.Id);
        if (verify != null)
        {
            File.Delete(outPath);
            return Fail($"packed zip would not install: {verify}");
        }

        var (sha, size) = HashFile(outPath);
        Console.WriteLine($"Packed {files.Count} file(s): {outPath}");
        Console.WriteLine($"  id      {info.Id}");
        Console.WriteLine($"  version {info.Version}");
        Console.WriteLine($"  kind    {(files.Any(f => f.Rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ? "code" : "assets")}");
        Console.WriteLine($"  size    {size}");
        Console.WriteLine($"  sha256  {sha}");
        Console.WriteLine("Next: upload the zip to a GitHub release, then run index-entry --zip <zip> --url <release asset url>.");
        return 0;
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
            var why = GameDataRules.Check(rel);
            if (why != null) { refused.Add(why); continue; }
            files.Add((file, rel));
        }
    }

    static string Rel(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    // ------------------------------------------------------------------ index-entry

    public static int IndexEntry(CliArgs cli)
    {
        var zipPath = Path.GetFullPath(cli.Require("zip"));
        if (!File.Exists(zipPath)) return Fail($"Zip not found: {zipPath}");
        var url = cli.Require("url").Trim();
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            return Fail("--url must be the https:// download URL of the zip (your GitHub release asset).");

        ModInfo? info;
        bool hasCode;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var manifest = zip.GetEntry("mod.json");
            if (manifest == null) return Fail("mod.json not found at the zip root (use the pack command).");
            using (var r = new StreamReader(manifest.Open()))
                info = JsonSerializer.Deserialize<ModInfo>(r.ReadToEnd(), _read);
            hasCode = zip.Entries.Any(e => e.FullName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) { return Fail($"cannot read zip: {ex.Message}"); }
        if (info == null || !StoreIndex.IsValidId(info.Id)) return Fail("mod.json has no valid id.");
        if (!StoreVersion.IsValid(info.Version)) return Fail("mod.json has no valid version.");

        var verify = VerifyInstallable(zipPath, info.Id);
        if (verify != null) return Fail($"zip would not install: {verify}");

        var (sha, size) = HashFile(zipPath);
        if (size > 1L << 30) return Fail("zip is larger than 1 GiB.");

        string[] platforms = (cli.Get("platforms") is { Length: > 0 } p && p != "true")
            ? p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x.ToLowerInvariant()).ToArray()
            : [];
        var unknown = platforms.Where(x => !StoreIndex.KnownPlatforms.Contains(x)).ToList();
        if (unknown.Count > 0) return Fail($"unknown platform(s): {string.Join(", ", unknown)}");

        var entry = new StoreIndexMod
        {
            Id = info.Id,
            Name = info.Name,
            Author = string.IsNullOrWhiteSpace(cli.Get("author")) ? info.Author : cli.Get("author")!,
            Description = Opt(cli, "description") ?? "",
            Category = Opt(cli, "category") ?? (string.IsNullOrWhiteSpace(info.Category) ? "gameplay" : info.Category),
            Kind = hasCode ? "code" : "assets",
            Homepage = Opt(cli, "homepage"),
            IconUrl = Opt(cli, "icon"),
            Screenshots = [],
            NoGameData = true,
            Versions =
            [
                new StoreIndexVersion
                {
                    Version = info.Version,
                    MinLauncher = Opt(cli, "min-launcher") ?? "3.0",
                    Dependencies = info.Dependencies ?? [],
                    Changelog = Opt(cli, "changelog") ?? "",
                    Downloads = [new StoreIndexDownload { Platforms = platforms, Url = url, Sha256 = sha, Size = size }],
                },
            ],
        };

        Console.WriteLine(JsonSerializer.Serialize(entry, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));
        Console.Error.WriteLine();
        Console.Error.WriteLine("New mod: add this object to \"mods\" in store/index.json.");
        Console.Error.WriteLine("New version of a listed mod: add only the object inside \"versions\".");
        Console.Error.WriteLine("\"noGameData\": true means you confirm the zip holds only your own work.");
        return 0;
    }

    static string? Opt(CliArgs cli, string name) =>
        cli.Get(name) is { Length: > 0 } v && v != "true" ? v.Trim() : null;

    // ------------------------------------------------------------------ shared

    /// <summary>Run the installer's own zip checks on a temp folder.</summary>
    static string? VerifyInstallable(string zipPath, string id)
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
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
    }

    internal static (string Sha, long Size) HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        var sha = Convert.ToHexStringLower(SHA256.HashData(fs));
        return (sha, fs.Length);
    }

    static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }
}
