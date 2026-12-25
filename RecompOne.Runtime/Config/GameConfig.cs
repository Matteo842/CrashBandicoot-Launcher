
namespace RecompOne.Runtime.Config;

public class KeyBindings
{
    public string Cross { get; set; } = "Z";
    public string Circle { get; set; } = "X";
    public string Square { get; set; } = "A";
    public string Triangle { get; set; } = "S";
    public string L1 { get; set; } = "Q";
    public string R1 { get; set; } = "W";
    public string L2 { get; set; } = "E";
    public string R2 { get; set; } = "R";
    public string L3 { get; set; } = "F";
    public string R3 { get; set; } = "G";
    public string Start { get; set; } = "Enter";
    public string Select { get; set; } = "ShiftRight";
    public string Up { get; set; } = "Up";
    public string Down { get; set; } = "Down";
    public string Left { get; set; } = "Left";
    public string Right { get; set; } = "Right";

    /// <summary>One-click alternative to the defaults: move with WASD, jump with Space, spin with the mouse.</summary>
    public static KeyBindings WasdMouse() => new()
    {
        Up = "W", Left = "A", Down = "S", Right = "D",
        Cross = "Space", Square = "MouseLeft", Circle = "MouseRight", Triangle = "Tab",
        L1 = "Q", R1 = "E", L2 = "Z", R2 = "C", L3 = "F", R3 = "G",
        Start = "Enter", Select = "ShiftRight",
    };

    public static KeyBindings Empty() => new()
    {
        Cross = "", Circle = "", Square = "", Triangle = "",
        L1 = "", R1 = "", L2 = "", R2 = "",
        L3 = "", R3 = "", Start = "", Select = "",
        Up = "", Down = "", Left = "", Right = ""
    };
}

public class GamepadBindings
{
    public int[] Cross { get; set; } = [0];
    public int[] Circle { get; set; } = [1];
    public int[] Square { get; set; } = [2];
    public int[] Triangle { get; set; } = [3];
    public int[] L1 { get; set; } = [9];
    public int[] R1 { get; set; } = [10];
    public int[] L2 { get; set; } = [100];
    public int[] R2 { get; set; } = [101];
    public int[] L3 { get; set; } = [7];
    public int[] R3 { get; set; } = [8];
    public int[] Start { get; set; } = [6];
    public int[] Select { get; set; } = [4];
    public int[] Up { get; set; } = [11, 104];
    public int[] Down { get; set; } = [12, 105];
    public int[] Left { get; set; } = [13, 102];
    public int[] Right { get; set; } = [14, 103];

    public static GamepadBindings Empty() => new()
    {
        Cross = [], Circle = [], Square = [], Triangle = [],
        L1 = [], R1 = [], L2 = [], R2 = [],
        L3 = [], R3 = [], Start = [], Select = [],
        Up = [], Down = [], Left = [], Right = []
    };
}

public class GameConfig
{
    public string CdPath { get; set; } = "";
    public float MasterVolume { get; set; } = 1.0f;
    public bool Muted { get; set; } = false;
    /// <summary>
    /// Desktop: short audio queues, sound ~0.15 s closer to the button (#250).
    /// Off: the deep queue of 2.9 and earlier, for PCs where low latency crackles.
    /// Read at game start.
    /// </summary>
    public bool LowLatencyAudio { get; set; } = true;
    public KeyBindings Keys { get; set; } = new();
    public KeyBindings Keys2 { get; set; } = KeyBindings.Empty();
    public GamepadBindings Pad { get; set; } = new();
    public GamepadBindings Pad2 { get; set; } = GamepadBindings.Empty();

    /// <summary>
    /// False until the launcher Mods sheet is saved once. While false, no
    /// discovered mod loads (opt-in; bundled samples like auto-spin stay off).
    /// When true, only <see cref="ActiveMods"/> load.
    /// </summary>
    public bool ModsConfigured { get; set; }

    /// <summary>Enabled mod ids when <see cref="ModsConfigured"/> is true. Empty = load none.</summary>
    public List<string> ActiveMods { get; set; } = [];

    /// <summary>Show the online mod store in the launchers (index metadata only).</summary>
    public bool StoreEnabled { get; set; } = true;

    /// <summary>
    /// Store index URL (https, loopback http, file:// or a local path). Empty = the
    /// project's <c>store/index.json</c> on GitHub main.
    /// </summary>
    public string StoreIndexUrl { get; set; } = "";

    /// <summary>True once the user accepted the one-time mod store notice (shown before the first install).</summary>
    public bool ModStoreNoticeAccepted { get; set; }

    /// <summary>
    /// When true, log unknown VRAM Load / SPU DMA uploads once per fingerprint
    /// so catalogs can be filled without a GUI tool yet.
    /// </summary>
    public bool CatalogDiscovery { get; set; }

    /// <summary>
    /// Write each texture the game draws once, as PNG named by its hash, into
    /// <c>dumps/textures/&lt;game&gt;/</c> (for HD pack authors; local only, never share dumps).
    /// </summary>
    public bool DumpTextures { get; set; }

    /// <summary>Use the HD texture packs of active mods (off = draw the original art).</summary>
    public bool HdTextures { get; set; } = true;

    /// <summary>
    /// When true (default), watch <c>mods/</c> for texture / disc / <c>mod.json</c> changes
    /// and hot-reload asset packs without restarting. C# hooks are not recompiled.
    /// </summary>
    public bool AssetHotWatch { get; set; } = true;
}
