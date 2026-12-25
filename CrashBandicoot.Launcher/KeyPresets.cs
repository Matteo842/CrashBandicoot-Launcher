using RecompOne.Runtime.Config;

namespace CrashBandicoot.Launcher;

/// <summary>Whole keyboard layouts for the Controls sheet, by the field ids it uses.</summary>
static class KeyPresets
{
    public static (string Id, string Key)[] Fields(KeyBindings k) =>
    [
        ("cross", k.Cross), ("circle", k.Circle), ("square", k.Square), ("triangle", k.Triangle),
        ("start", k.Start), ("select", k.Select),
        ("up", k.Up), ("down", k.Down), ("left", k.Left), ("right", k.Right),
    ];

    /// <summary>The WASD + mouse layout is the one shown.</summary>
    public static bool Matches(Func<string, string> bound) =>
        Fields(KeyBindings.WasdMouse()).All(f => bound(f.Id) == f.Key);
}
