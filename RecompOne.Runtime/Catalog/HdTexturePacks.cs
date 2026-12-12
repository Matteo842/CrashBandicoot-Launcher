using System.IO.Compression;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Modding;

namespace RecompOne.Runtime.Catalogs;

/// <summary>
/// Collects the HD texture packs of loaded mods (<c>assets.hdTextures</c>, default folder
/// <c>textures-hd/</c>) into <see cref="HdTextures"/>. Files are named by texture hash
/// (<c>&lt;tex16&gt;-&lt;pal8&gt;.png</c> or <c>&lt;tex16&gt;.png</c>); subfolders are allowed.
/// Only names and paths are read here; PNGs decode on first use.
/// </summary>
public static class HdTexturePacks
{
    public const string DefaultFolder = "textures-hd";

    static readonly object Gate = new();
    static Dictionary<string, HdSource> _sources = new(StringComparer.OrdinalIgnoreCase);

    public static void Clear()
    {
        lock (Gate)
        {
            _sources = new Dictionary<string, HdSource>(StringComparer.OrdinalIgnoreCase);
            HdTextures.ClearPacks();
        }
    }

    /// <summary>
    /// Register the mod's HD pack. With an <c>assets</c> block only a declared
    /// <c>hdTextures</c> counts; without one, a <c>textures-hd/</c> folder is scanned.
    /// First mod wins per name. Returns the number of names added.
    /// </summary>
    public static int RegisterFromMod(ModInfo mod)
    {
        string? folder = mod.Assets != null
            ? mod.Assets.HdTextures is { } hd ? (string.IsNullOrWhiteSpace(hd.Folder) ? DefaultFolder : hd.Folder) : null
            : DefaultFolder;
        if (folder == null) return 0;
        var rel = ModAssetFiles.NormalizeRel(folder);
        if (rel.Length == 0)
        {
            Console.Error.WriteLine($"[HdTextures] {mod.Id}: bad hdTextures folder '{folder}'");
            return 0;
        }

        var found = Scan(mod, rel);
        if (found.Count == 0) return 0;

        lock (Gate)
        {
            var next = new Dictionary<string, HdSource>(_sources, StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (var src in found)
            {
                if (next.TryAdd(src.Name, src)) n++;
                else Console.WriteLine($"[HdTextures] skip {src.Display}: '{src.Name}' already set by {next[src.Name].ModId}");
            }
            _sources = next;
            HdTextures.SetPacks(next);
            Console.WriteLine($"[HdTextures] {mod.Id}: {n} HD texture(s) in {rel}/");
            return n;
        }
    }

    static bool IsHashName(string stem)
    {
        // <16 hex> or <16 hex>-<8 hex>
        if (stem.Length != 16 && stem.Length != 25) return false;
        for (int i = 0; i < stem.Length; i++)
        {
            char c = stem[i];
            if (i == 16) { if (c != '-') return false; continue; }
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }

    static List<HdSource> Scan(ModInfo mod, string rel)
    {
        var list = new List<HdSource>();
        var root = mod.SourcePath;
        if (string.IsNullOrWhiteSpace(root)) return list;

        if (Directory.Exists(root))
        {
            var dir = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) return list;
            foreach (var file in Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!IsHashName(stem)) continue;
                var path = file;
                list.Add(new HdSource(stem.ToLowerInvariant(), mod.Id,
                    $"{mod.Id}/{Path.GetRelativePath(root, file).Replace('\\', '/')}",
                    () => { try { return File.ReadAllBytes(path); } catch { return null; } }));
            }
            return list;
        }

        if (!File.Exists(root) || !root.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return list;
        try
        {
            using var zip = ZipFile.OpenRead(root);
            var prefix = rel + "/";
            foreach (var e in zip.Entries)
            {
                var name = e.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                var stem = Path.GetFileNameWithoutExtension(name);
                if (!IsHashName(stem)) continue;
                var entryName = name;
                list.Add(new HdSource(stem.ToLowerInvariant(), mod.Id, $"{Path.GetFileName(root)}:{name}",
                    () => ModAssetFiles.TryRead(root, entryName, out var data, out _) ? data : null));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[HdTextures] {mod.Id}: zip scan failed: {ex.Message}");
        }
        return list;
    }
}
