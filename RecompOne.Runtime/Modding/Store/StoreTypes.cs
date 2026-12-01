// STUB: replaced by store-backend branch.
// Contract types copied from docs/MOD_STORE_PLAN.md so the store UI compiles on its own branch.
// The coordinator drops this file at merge and keeps the backend's version.

namespace RecompOne.Runtime.Modding.Store;

public sealed record StoreEntry(
    string Id, string Name, string Author, string Version, string Description,
    string Category,            // "gameplay" | "textures" | "audio" | "qol" | "tools" ...
    string Kind,                // "code" (has C#) | "assets" (no C#)
    string[] Platforms,         // "windows","linux","macos","android"; empty = all
    string MinLauncher,         // e.g. "3.0"
    string DownloadUrl, string Sha256, long SizeBytes,
    string? Homepage, string? IconUrl, string[] Screenshots,
    string[] Dependencies);

public enum InstallState { NotInstalled, Installed, UpdateAvailable, Incompatible }

public sealed record StoreItem(StoreEntry Entry, InstallState State, string? InstalledVersion);

public sealed record StoreResult<T>(T? Value, string? Error);
