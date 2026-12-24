using RecompOne.Runtime.Modding.Store;

namespace RecompOne.Runtime.Modding.StoreFront;

public enum NoteTone { Info, Ok, Warning, Error }

/// <summary>One line of feedback on the Create page.</summary>
public sealed record Note(NoteTone Tone, string Text);

/// <summary>A mod folder that can be packed.</summary>
public sealed record PackChoice(string Id, string Name, string Version, string Folder, bool Installed)
{
    public string Label => Installed ? $"{Name}  ({Id})" : $"{Name}  ({Folder})";
}

/// <summary>
/// Mods → Create page, without any UI: texts, field values and the two actions. The WinForms and
/// Avalonia pages show it. The launcher keeps one for its whole run, so closing the sheet loses
/// nothing. Works with the store turned off; never uses the network.
/// </summary>
public sealed class ModCreator
{
    public const string CreateTitle = "1. Create";
    public const string CreateText =
        "Makes a new folder in mods/ with everything a mod needs to start. Existing mods are never changed. " +
        "Your GitHub name is shown as the author: to publish the mod, use the account that will hold its release.";
    public const string AuthorLabel = "GitHub name";
    public static readonly string[] KindLabels = ["Code mod (C#)", "Textures"];

    public const string PackTitle = "2. Pack";
    public const string PackText =
        "Turns a mod you made into the .zip that the store installs. Mods installed from the store are not listed here: they belong to their authors.";
    public const string NoChoices = "(no mods of yours yet: create one above, or choose a folder)";
    public const string NoOutFolder = "Asked when you press Pack";
    public const string PackBusy = "Packing…";

    public const string PublishTitle = "3. Publish";
    public const string PublishText =
        "The launcher uploads nothing. The zip stays on your own GitHub page and the store links to it.\n\n" +
        "1.  On GitHub, open the repository of your mod and make a new release, for example v1.0.0.\n" +
        "2.  Attach the zip to the release and publish it.\n" +
        "3.  Copy the link of the zip, open the form and paste it there. A bot checks it in a few minutes.";
    public const string SubmitUrl =
        "https://github.com/Matteo842/CrashBandicoot-Launcher/issues/new?template=submit-mod.yml";

    // ---- Create ----

    public string Name { get; set; } = "";

    /// <summary>GitHub user name. The id is made from it and <see cref="Name"/>; nobody types an id.</summary>
    public string Author { get; set; } = "";

    /// <summary>Index in <see cref="KindLabels"/>.</summary>
    public int Kind { get; set; }

    public IReadOnlyList<Note> CreateNotes { get; private set; } = [];

    /// <summary>Folder made by the last <see cref="Create"/>, or null.</summary>
    public string? CreatedFolder { get; private set; }

    /// <summary>True when a mod was made: the caller refreshes the Installed list.</summary>
    public bool Create()
    {
        CreatedFolder = null;
        if (Name.Trim().Length == 0)
        {
            CreateNotes = [new(NoteTone.Error, "Give the mod a name first.")];
            return false;
        }
        if (ModScaffold.GitHubName(Author) is not { } account)
        {
            CreateNotes = [new(NoteTone.Error, "Enter your GitHub user name: letters, digits and '-', as in github.com/your-name.")];
            return false;
        }
        Author = account;
        var id = ModScaffold.StoreId(account, Name);
        if (Directory.Exists(Path.Combine(AppPaths.ModsDir, id)))
        {
            CreateNotes = [new(NoteTone.Error, $"You already have a mod with this name (mods/{id}). Choose another name.")];
            return false;
        }
        var template = Kind == 1 ? ModTemplate.Textures : ModTemplate.Code;
        var r = ModScaffold.Create(AppPaths.ModsDir, new ScaffoldRequest(id, Name, account, template));
        if (!r.Ok)
        {
            CreateNotes = [new(NoteTone.Error, r.Error!)];
            return false;
        }

        CreatedFolder = r.Folder;
        var notes = new List<Note>
        {
            new(NoteTone.Ok, $"Created mods/{r.Info!.Id}. It is in the Installed list, turned off."),
            new(NoteTone.Info, template == ModTemplate.Code
                ? $"Open {Path.GetFileName(r.CodeFile)} in any text editor: it works as it is and shows where to start. "
                  + "Turn the mod on in Installed and restart the game to try it."
                : "Put your PNG files in textures-hd/. Each one needs the name of the game texture it replaces: "
                  + "docs/MODDING.md, \"HD textures\", says how to find it. Only textures you drew yourself can be published."),
        };
        notes.Add(new(NoteTone.Info, $"Then write in {ModDetails.FileName} how to use the mod. Players read it in the store and in Installed."));
        if (StoreUi.Find(r.Info.Id) != null)
            notes.Add(new(NoteTone.Warning, "The store already has this mod from this GitHub account. A new mod needs another name."));
        CreateNotes = notes;

        // Ready for the next mod, and the new one is selected below.
        Name = "";
        RefreshChoices();
        Select(r.Folder);
        return true;
    }

    // ---- Pack ----

    readonly List<PackChoice> _extra = [];

    public IReadOnlyList<PackChoice> Choices { get; private set; } = [];

    /// <summary>Index in <see cref="Choices"/>, -1 when there is none.</summary>
    public int Selected { get; private set; } = -1;

    public PackChoice? Current => Selected >= 0 && Selected < Choices.Count ? Choices[Selected] : null;

    public string Version { get; set; } = "1.0.0";
    public string OutFolder { get; set; } = "";
    public bool Packing { get; private set; }
    public IReadOnlyList<Note> PackNotes { get; private set; } = [];

    /// <summary>Zip made by the last pack, or null.</summary>
    public string? ZipPath { get; private set; }

    /// <summary>Re-read the hand-made mods in mods/. Keeps the selection and a typed version.</summary>
    public void RefreshChoices()
    {
        var before = Current;
        var installed = ModLoader.DiscoverInfos()
            .Where(m => Directory.Exists(m.SourcePath)
                        && StoreUi.SourceOf(m.Id, m.Author) == ModSource.Manual
                        && !ModPackager.IsStoreInstalled(m.SourcePath, m.Id))
            .Select(m => ToChoice(m, m.SourcePath, installed: true));
        Choices = [.. installed, .. _extra.Where(e => File.Exists(Path.Combine(e.Folder, "mod.json")))];
        Selected = Choices.ToList().FindIndex(c => SameFolder(c.Folder, before?.Folder));
        if (Selected < 0) Select(0);
        if (Author.Length == 0)
            Author = Choices.Select(c => c.Installed ? ModScaffold.GitHubName(ReadInfo(c.Folder)?.Author) : null)
                .FirstOrDefault(a => a != null) ?? "";
    }

    public void Select(int index)
    {
        Selected = Choices.Count == 0 ? -1 : Math.Clamp(index, 0, Choices.Count - 1);
        if (Current is { } c) Version = c.Version.Length > 0 ? c.Version : "1.0.0";
        ClearPack();
    }

    void Select(string folder) => Select(Choices.ToList().FindIndex(c => SameFolder(c.Folder, folder)));

    /// <summary>A mod folder outside mods/. A folder that is not a mod gives an error line.</summary>
    public void AddFolder(string folder)
    {
        RefreshChoices();
        if (Choices.Any(c => SameFolder(c.Folder, folder)))
        {
            Select(folder);
            return;
        }
        ClearPack();
        if (!File.Exists(Path.Combine(folder, "mod.json")))
        {
            PackNotes = [new(NoteTone.Error, "That folder has no mod.json, so it is not a mod. Choose the folder that holds mod.json.")];
            return;
        }
        if (ReadInfo(folder) is not { } info)
        {
            PackNotes = [new(NoteTone.Error, "The mod.json in that folder is not valid. Fix it and choose the folder again.")];
            return;
        }
        if (ModPackager.IsStoreInstalled(folder, info.Id))
        {
            PackNotes = [new(NoteTone.Error, $"\"{info.Name}\" was installed from the mod store. It belongs to its author and cannot be packed here.")];
            return;
        }
        _extra.Add(ToChoice(info, folder, installed: false));
        RefreshChoices();
        Select(folder);
    }

    void ClearPack()
    {
        PackNotes = [];
        ZipPath = null;
    }

    /// <summary>
    /// Runs on a pool thread when a pack ends. The page that is open sets it, so a pack that
    /// outlives a closed sheet reports to the next one.
    /// </summary>
    public Action? PackDone { get; set; }

    /// <summary>
    /// Pack <see cref="Current"/> into <see cref="OutFolder"/> on a pool thread, then call
    /// <see cref="PackDone"/>. False when there is nothing to start.
    /// </summary>
    public bool StartPack()
    {
        if (Packing) return false;
        ClearPack();
        if (Current is not { } choice)
        {
            PackNotes = [new(NoteTone.Error, "Choose the mod to pack first.")];
            return false;
        }
        Packing = true;
        var options = new PackOptions { OutFolder = OutFolder, Version = Version };
        _ = Task.Run(() =>
        {
            PackResult? r = null;
            string? crash = null;
            try { r = ModPackager.Pack(choice.Folder, options); }
            catch (Exception ex) { crash = ex.Message; }
            PackNotes = r == null ? [new(NoteTone.Error, crash ?? "Packing failed.")] : Describe(r);
            ZipPath = r is { Ok: true } ? r.ZipPath : null;
            Packing = false;
            PackDone?.Invoke();
        });
        return true;
    }

    /// <summary>A finished pack in plain words.</summary>
    public static IReadOnlyList<Note> Describe(PackResult r)
    {
        const int max = 8;
        var notes = new List<Note>();
        if (r.Refused.Count > 0)
        {
            notes.Add(new(NoteTone.Error, "Not packed: these files look like game data."));
            notes.AddRange(r.Refused.Take(max).Select(f => new Note(NoteTone.Error, "•  " + f)));
            if (r.Refused.Count > max) notes.Add(new(NoteTone.Error, $"•  and {r.Refused.Count - max} more"));
            notes.Add(new(NoteTone.Info, ModPackager.RefusedHelp));
            return notes;
        }
        if (r.Error != null) return [new(NoteTone.Error, "Not packed. " + r.Error)];

        notes.Add(new(NoteTone.Ok, $"Packed {Path.GetFileName(r.ZipPath)}"));
        notes.Add(new(NoteTone.Info, $"{(r.FileCount == 1 ? "1 file" : r.FileCount + " files")}   ·   {StoreUi.FormatSize(r.Size)}   ·   "
                                     + (r.HasCode ? "C# code" : "Assets only")));
        notes.Add(new(NoteTone.Info, "sha256  " + r.Sha256));
        if (r.Skipped.Count > 0)
            notes.Add(new(NoteTone.Info, "Left out: " + string.Join(", ", r.Skipped.Take(max))
                                         + (r.Skipped.Count > max ? $" and {r.Skipped.Count - max} more" : "")));
        notes.AddRange(r.Warnings.Select(w => new Note(NoteTone.Warning, w)));
        notes.AddRange(r.Hints.Select(h => new Note(NoteTone.Info, "Tip: " + h)));
        return notes;
    }

    static PackChoice ToChoice(ModInfo m, string folder, bool installed) =>
        new(m.Id, string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name, m.Version ?? "", folder, installed);

    static ModInfo? ReadInfo(string folder) => ModPackager.ReadInfo(folder);

    static bool SameFolder(string a, string? b) => b != null && string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
