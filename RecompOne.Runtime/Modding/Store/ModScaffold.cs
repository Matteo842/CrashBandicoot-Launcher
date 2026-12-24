using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RecompOne.Runtime.Modding.Store;

public enum ModTemplate
{
    /// <summary>mod.json and a small C# starter that compiles as it is.</summary>
    Code,

    /// <summary>mod.json, textures-hd/ and textures/: only files the store can list.</summary>
    Textures,

    /// <summary>Command line <c>scaffold</c>: textures/, disc/ and audio/ with empty asset lists.</summary>
    AssetPack,
}

public sealed record ScaffoldRequest(string Id, string Name, string Author, ModTemplate Template)
{
    /// <summary>Command line only: a folder without mod.json may be filled in.</summary>
    public bool AllowFolderWithoutManifest { get; init; }
}

public sealed record ScaffoldResult(string? Error, string Folder = "", ModInfo? Info = null, string? CodeFile = null)
{
    public bool Ok => Error == null;
}

/// <summary>Creates the folder of a new mod. Never touches a folder that exists.</summary>
public static class ModScaffold
{
    public const string GuideUrl = "https://github.com/Matteo842/CrashBandicoot-Launcher/blob/main/docs/MODDING.md";
    public const string InvalidId =
        "The id can hold letters, digits, '.', '_' and '-' (max 64) and must start with a letter or digit.";

    static readonly JsonSerializerOptions _full = new() { WriteIndented = true };

    static readonly JsonSerializerOptions _compact = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // a file people edit: keep é and '
    };

    /// <summary>"Crash's Big Mód!" → "crashs-big-mod". Empty when nothing usable is left.</summary>
    public static string SuggestId(string? name)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? "").Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (c is '\'' or '’' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length == 64) break;
        }
        var id = sb.ToString().Trim('-');
        return id.Length == 0 || ModPackager.IsValidId(id) ? id : id + "-mod";
    }

    /// <summary>
    /// "@Matteo842" or a profile link → "Matteo842". Null when it cannot be a GitHub user name.
    /// </summary>
    public static string? GitHubName(string? text)
    {
        var s = (text ?? "").Trim();
        foreach (var prefix in new[] { "https://", "http://", "www.", "github.com/", "@" })
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) s = s[prefix.Length..];
        s = s.TrimEnd('/');
        return s.Length is > 0 and <= 39 && s[0] != '-' && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? s : null;
    }

    /// <summary>
    /// Id of a mod made in the launcher: GitHub name and mod name, "matteo842.auto-spin". GitHub names
    /// are unique and have no dot, so two authors can never get the same id. No server has to hand it out.
    /// </summary>
    public static string StoreId(string gitHubName, string modName)
    {
        var slug = SuggestId(modName);
        if (slug.Length == 0)   // a name without Latin letters: a short code that stays the same for that name
            slug = "mod-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OneLine(modName))))[..8];
        var id = IdPrefix(gitHubName) + slug;
        return id.Length <= 64 ? id : id[..64].TrimEnd('-', '.');
    }

    /// <summary>What the id of every mod of this GitHub account starts with.</summary>
    public static string IdPrefix(string gitHubName) => gitHubName.ToLowerInvariant() + ".";

    public static ScaffoldResult Create(string modsDir, ScaffoldRequest request)
    {
        var id = (request.Id ?? "").Trim();
        if (!ModPackager.IsValidId(id)) return new(InvalidId);
        var name = OneLine(request.Name);
        if (name.Length == 0) name = id;

        var root = Path.GetFullPath(modsDir);
        var folder = Path.Combine(root, id);
        bool existed = Directory.Exists(folder);
        if (existed && (!request.AllowFolderWithoutManifest || File.Exists(Path.Combine(folder, "mod.json")))
            || File.Exists(folder))
            return new($"Mod already exists: {folder}");
        if (File.Exists(folder + ".zip")) return new($"Mod already exists: {folder}.zip");
        if (ModPackager.IsStoreInstalled(folder)) return new($"The mod store already installed a mod with the id \"{id}\".");
        var clash = ModLoader.DiscoverInfos(root).FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (clash != null)
            return new($"Another mod already uses the id \"{id}\": {Path.GetFileName(clash.SourcePath)}");

        var info = new ModInfo
        {
            Id = id,
            Name = name,
            Version = "1.0.0",
            Author = OneLine(request.Author),
            Category = request.Template switch
            {
                ModTemplate.Code => "gameplay",
                ModTemplate.Textures => "textures",
                _ => "",
            },
            Assets = request.Template switch
            {
                ModTemplate.Textures => new ModAssets { HdTextures = new ModHdTexturesAsset(), Textures = [] },
                ModTemplate.AssetPack => new ModAssets { Textures = [], Audio = [], Disc = [] },
                _ => null,
            },
        };

        string? codeFile = null;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var sub in request.Template switch
                     {
                         ModTemplate.Textures => new[] { "textures-hd", "textures" },
                         ModTemplate.AssetPack => ["textures", "disc", "audio"],
                         _ => [],
                     })
                Directory.CreateDirectory(Path.Combine(folder, sub));
            if (request.Template == ModTemplate.Code)
            {
                // "matteo842.auto-spin": the class is AutoSpinMod, without the account.
                var prefix = GitHubName(request.Author) is { } account ? IdPrefix(account) : null;
                var className = ClassName(prefix != null && id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id);
                codeFile = Path.Combine(folder, className + ".cs");
                File.WriteAllText(codeFile, StarterCode(id, name, className));
            }
            var readme = Path.Combine(folder, ModDetails.FileName);
            if (!File.Exists(readme)) File.WriteAllText(readme, ModDetails.Starter.ReplaceLineEndings());
            File.WriteAllText(Path.Combine(folder, "mod.json"),
                JsonSerializer.Serialize(info, request.Template == ModTemplate.AssetPack ? _full : _compact) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!existed)
                try { Directory.Delete(folder, true); } catch { }
            return new($"Could not create the mod: {ex.Message}");
        }
        return new(null, folder, info, codeFile);
    }

    /// <summary>User text on one line: safe in a C# comment and in mod.json.</summary>
    static string OneLine(string? text) =>
        new string((text ?? "").Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) is not (UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.Format)).ToArray()).Trim();

    /// <summary>"my-cool.mod" → "MyCoolMod", "3d-view" → "Mod3dView".</summary>
    internal static string ClassName(string id)
    {
        var sb = new StringBuilder();
        foreach (var part in id.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries))
            sb.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        var name = sb.ToString();
        if (char.IsAsciiDigit(name[0])) return "Mod" + name;
        if (!name.EndsWith("Mod", StringComparison.Ordinal)) name += "Mod";
        return name == "IMod" ? "MyIMod" : name;   // IMod is the interface itself
    }

    static string StarterCode(string id, string name, string className) => $$"""
        using RecompOne.Runtime.Events;
        using RecompOne.Runtime.Hardware;
        using RecompOne.Runtime.Modding;

        // {{name}}
        //
        // The game compiles every .cs file in this folder when it starts.
        // If the code has an error, the mod is not loaded and logs/last-run.txt says why.
        // Guide, events and hooks: {{GuideUrl}}
        public sealed class {{className}} : IMod
        {
            // Called once, when the game has loaded the mod.
            public void OnLoad()
            {
                Event.AddListener<PadReadEvent>(OnPad);
                Console.WriteLine("[{{id}}] loaded");
            }

            // Undo here what OnLoad did.
            public void OnUnload()
            {
                Event.RemoveListener<PadReadEvent>(OnPad);
            }

            // Called each time the game reads a controller. Change e.Buttons to change what the game sees.
            static void OnPad(PadReadEvent e)
            {
                if (e.Port != 0) return;   // 0 = first player

                // A button is held when its bit is 0.
                bool l2Held = (e.Buttons & Controller.L2) == 0;

                // Example: L2 also spins (Square). Replace it with your own idea.
                if (l2Held)
                    e.Buttons = (ushort)(e.Buttons & ~Controller.Square);
            }
        }

        """.ReplaceLineEndings();
}
