namespace CrashBandicoot.Launcher.Recomp;

/// <summary>
/// Supported Crash Bandicoot discs. NTSC-U is the reference build (delta time,
/// widescreen, every extra). PAL runs the original game only.
/// </summary>
public sealed record DiscRegion(
    string GameId,
    string Boot,
    string ConfigFile,
    string PatchFile,
    uint GeomDelta,
    bool IsPal)
{
    public static readonly DiscRegion NtscU =
        new("SCUS-94900", "SCUS_949.00", "CrashBandicoot.json", "main.cs.patch", 0u, false);

    /// <summary>Europe/Australia. tools/pal made the config and post-pass.</summary>
    public static readonly DiscRegion Pal =
        new("SCES-00344", "SCES_003.44", "CrashBandicoot.pal.json", "main.cs.pal.patch", 0x2C0u, true);

    public static readonly DiscRegion[] All = [NtscU, Pal];

    /// <summary>
    /// Bump when CrashBandicoot.pal.json or main.cs.pal.patch changes: PAL players
    /// then recompile once. (NTSC-U uses GameStore.PipelineVersion.)
    /// 2 = PalHooks.PreNsInit for the Dev Menu warp.
    /// </summary>
    public const string PalBuild = "pal-2";

    public static DiscRegion FromGameId(string? gameId) =>
        All.FirstOrDefault(r => string.Equals(r.GameId, gameId, StringComparison.OrdinalIgnoreCase)) ?? NtscU;

    /// <summary>Region whose boot file SYSTEM.CNF names, or null.</summary>
    public static DiscRegion? FromSystemCnf(string cnf) =>
        All.FirstOrDefault(r => cnf.Contains(r.Boot, StringComparison.OrdinalIgnoreCase));

    /// <summary>Shown once per PAL session and in the launcher.</summary>
    public const string PalNotice =
        "European version (SCES-00344), early support: you are playing the original game at 25 FPS. " +
        "Delta time (higher FPS), widescreen, the box counter, gem hints, lives on the memory card " +
        "and instant save are available only with the USA disc (SCUS-94900) for now.";
}
