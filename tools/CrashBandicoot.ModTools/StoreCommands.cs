using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.Modding.Store;

namespace CrashBandicoot.ModTools;

/// <summary><c>pack</c> and <c>index-entry</c>: author side of the mod store.</summary>
static class StoreCommands
{
    static readonly JsonSerializerOptions _read = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ------------------------------------------------------------------ pack

    /// <summary>Same packer as the launcher's Create page: <see cref="ModPackager"/>.</summary>
    public static int Pack(CliArgs cli)
    {
        var modDir = cli.Require("mod");
        var outArg = Opt(cli, "out");
        bool folder = outArg != null && Directory.Exists(outArg);
        var r = ModPackager.Pack(modDir, new PackOptions
        {
            OutFile = folder ? null : outArg,
            OutFolder = folder ? outArg : null,
            Version = Opt(cli, "version"),
        });

        if (r.Refused.Count > 0)
        {
            Console.Error.WriteLine($"error: {r.Error}");
            foreach (var f in r.Refused) Console.Error.WriteLine($"  {f}");
            Console.Error.WriteLine(ModPackager.RefusedHelp);
            return 1;
        }
        foreach (var s in r.Skipped) Console.WriteLine($"  skipped {s}");
        if (r.Error != null) return Fail(r.Error);

        Console.WriteLine($"Packed {r.FileCount} file(s): {r.ZipPath}");
        Console.WriteLine($"  id      {r.Id}");
        Console.WriteLine($"  version {r.Version}");
        Console.WriteLine($"  kind    {r.Kind}");
        Console.WriteLine($"  size    {r.Size}");
        Console.WriteLine($"  sha256  {r.Sha256}");
        Console.WriteLine("Next: upload the zip to a GitHub release, then run index-entry --zip <zip> --url <release asset url>.");
        foreach (var w in r.Warnings) Console.Error.WriteLine($"warning: {w}");
        foreach (var h in r.Hints) Console.WriteLine($"hint: {h}");
        return 0;
    }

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

        var verify = ModPackager.VerifyInstallable(zipPath, info.Id);
        if (verify != null) return Fail($"zip would not install: {verify}");

        var (sha, size) = ModPackager.HashFile(zipPath);
        if (size > 1L << 30) return Fail("zip is larger than 1 GiB.");

        var details = ModDetails.Read(zipPath);
        if (details != null && ModDetails.Problem(details) is { } problem) return Fail($"{ModDetails.FileName} {problem}.");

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
            Details = details,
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
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Console.Error.WriteLine();
        Console.Error.WriteLine("New mod: add this object to \"mods\" in store/index.json.");
        Console.Error.WriteLine("New version of a listed mod: add only the object inside \"versions\",");
        Console.Error.WriteLine("and replace \"details\" (remove it when the new version has no README.md).");
        Console.Error.WriteLine("\"noGameData\": true means you confirm the zip holds only your own work.");
        return 0;
    }

    static string? Opt(CliArgs cli, string name) =>
        cli.Get(name) is { Length: > 0 } v && v != "true" ? v.Trim() : null;

    static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }
}
