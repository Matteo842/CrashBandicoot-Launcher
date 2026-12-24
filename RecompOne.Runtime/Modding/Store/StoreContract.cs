namespace RecompOne.Runtime.Modding.Store;

/// <summary>One mod as the store shows it: the version picked for this launcher/platform.</summary>
public sealed record StoreEntry(
    string Id, string Name, string Author, string Version, string Description,
    string Category,            // "gameplay" | "textures" | "audio" | "qol" | "tools" ...
    string Kind,                // "code" (has C#) | "assets" (no C#)
    string[] Platforms,         // "windows","linux","macos","android"; empty = all
    string MinLauncher,         // e.g. "3.0"
    string DownloadUrl, string Sha256, long SizeBytes,
    string? Homepage, string? IconUrl, string[] Screenshots,
    string[] Dependencies)
{
    /// <summary>Changelog text of this version (may be empty).</summary>
    public string Changelog { get; init; } = "";

    /// <summary>README.md of the newest version (Markdown, may be empty). Show it through <c>ModText</c>.</summary>
    public string Details { get; init; } = "";
}

public enum InstallState { NotInstalled, Installed, UpdateAvailable, Incompatible }

public sealed record StoreItem(StoreEntry Entry, InstallState State, string? InstalledVersion)
{
    /// <summary>
    /// True when the store installed this mod (receipt in <c>mods/.store/</c>), so it may
    /// update or uninstall it. False for <see cref="InstallState.Installed"/> mods the user
    /// copied into <c>mods/</c> by hand: the store never touches those.
    /// </summary>
    public bool ManagedByStore { get; init; }

    /// <summary>
    /// Set when the installed copy was withdrawn from the store: the game does not load it.
    /// The user can update it (when a good version exists) or uninstall it.
    /// </summary>
    public string? BlockedReason { get; init; }
}

public sealed record StoreResult<T>(T? Value, string? Error)
{
    /// <summary>
    /// Non-fatal note, e.g. "offline: showing the list saved on ..." when the index came
    /// from the local cache. <see cref="Value"/> is valid when <see cref="Error"/> is null.
    /// </summary>
    public string? Warning { get; init; }

    public bool Ok => Error == null;

    internal static StoreResult<T> Fail(string error) => new(default, error);
    internal static StoreResult<T> Success(T value, string? warning = null) =>
        new(value, null) { Warning = warning };
}
