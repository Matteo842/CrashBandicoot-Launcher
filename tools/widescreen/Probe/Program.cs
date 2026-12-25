// Native 16:9 probe for any Crash 1 level (generalised from the #87-#101 probes).
// Boots straight into a level, optionally flies Crash through waypoints (the camera
// follows its path), and captures frames plus the exact camera of each one, so
// `wide.py view <level> log:<run>:<render>` reproduces the view offline.
//
// WideProbe <label> <level> <seconds> [--script S] [--snap N] [--fps F] [--aspect A] [--out DIR]
//   --script "path:<startFrame>:<unitsPerSecond>:x,y,z[,speed];..."  (wide.py route prints one)
//            or "<from>-<to>:<Button>+<Button>,..." pad ranges in frames
// Environment: VOID=1 clears the side bands to magenta; NOFIX=1 drops every scene
// repair (before/after pairs); NOCANOPY=1 drops the jungle canopy backdrop; NOSKY=1 drops the sky arc repairs; NOEARLY=1 disables early ruins-object spawns; OBJLOG=<type> logs live objects of a GOOL type; DUMPVRAM=<render,...> dumps VRAM; BLOCK=<hex,...> limits
// which GOOL events to Crash are dropped while flying (default: all). STATE=<slotN.state> loads
// a save state at frame STATEAT (default 120): the exact place and camera of a player's screenshot.
// PACELOG=1 turns on the FramePacing diagnostics log. CAMTRACE=1 logs every CamFollow. SNAPFROM=<frame> skips captures before that frame.
// FREECAM="<frame>:r,u,f,yaw,pitch|r,u,f,yaw,pitch|...": from that frame the free camera, game stopped, at each
// offset from the game's camera (metres, 4096 = full turn): captures cam0.png (the game's view), cam1.png, ... and ends.
// Uses its own config/save directory under the output folder; GodMode stays off.
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using MonoMod.RuntimeDetour;
using RecompOne.Runtime;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Host.Cheats;
using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Sdk;
using StbImageWriteSharp;

string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
if (!File.Exists(Path.Combine(repo, "CrashBandicoot-Launcher.sln"))) repo = @"D:\GitHub\CrashBandicoot-Launcher";
if (args.Length < 3)
{
    Console.Error.WriteLine("WideProbe <label> <level> <seconds> [--script S] [--snap N] [--fps F] [--aspect A] [--out DIR]");
    return;
}
string label = args[0];
uint level = uint.Parse(args[1]);
int seconds = int.Parse(args[2]);
var opt = new Dictionary<string, string>();
for (int i = 3; i + 1 < args.Length; i += 2) opt[args[i].TrimStart('-')] = args[i + 1];
string script = opt.GetValueOrDefault("script", "");
int snapEvery = int.Parse(opt.GetValueOrDefault("snap", "30"));
// SNAPFROM=<frame>: no captures before that frame (fine snaps of one spot).
int snapFrom = int.TryParse(Environment.GetEnvironmentVariable("SNAPFROM"), out int sf) ? sf : 0;
int fps = int.Parse(opt.GetValueOrDefault("fps", "0"));
var Invariant = System.Globalization.CultureInfo.InvariantCulture;
float aspect = float.Parse(opt.GetValueOrDefault("aspect", "0"), Invariant);
string output = Path.GetFullPath(Path.Combine(opt.GetValueOrDefault("out", Path.Combine(repo, "artifacts", "widescreen", "runs")), label));
string disc = opt.GetValueOrDefault("disc", Path.Combine(repo, "Crash Bandicoot (USA).chd"));
string gameDll = opt.GetValueOrDefault("game", Path.Combine(repo,
    @"CrashBandicoot.Launcher\bin\Release\net10.0-windows\game\927A98F3F74CD9C1\game.recomp.dll"));

Directory.CreateDirectory(output);
AppPaths.SetRoot(Path.Combine(output, "state")); Directory.CreateDirectory(AppPaths.Root);
Directory.SetCurrentDirectory(AppPaths.Root); ConfigManager.Load();
ConfigManager.Game.CdPath = disc; ConfigManager.Game.Muted = true;
// WIDE=0 runs the original 4:3 view (retail comparison frames).
ConfigManager.View.Widescreen = Environment.GetEnvironmentVariable("WIDE") != "0"; ConfigManager.View.InternalResolution = int.TryParse(Environment.GetEnvironmentVariable("RES"), out int res) ? res : 2;
ConfigManager.View.Fullscreen = false; ConfigManager.View.FrameRate = fps;
// VSYNC=0: no vsync, so --fps above the monitor rate really presents that often.
if (Environment.GetEnvironmentVariable("VSYNC") == "0") ConfigManager.View.VSync = false;
// INTERP=1: "Exact 30 FPS logic" (30 Hz steps + interpolated draw passes).
if (Environment.GetEnvironmentVariable("INTERP") == "1") ConfigManager.View.InterpolatedFps = true;
// DEJITTER=1 / DEJITTER=0: force the Dejitter setting (subpixel world vertices).
if (Environment.GetEnvironmentVariable("DEJITTER") is "0" or "1") ConfigManager.View.Dejitter = Environment.GetEnvironmentVariable("DEJITTER") == "1";
ConfigManager.View.HideTopBar = true;
// Frames are read back from the OpenGL backend (Windows Auto now starts on Vulkan).
ConfigManager.View.GraphicsApi = ViewConfig.GraphicsApiOpenGl;
CheatConfig.GodMode = false; CheatConfig.Fly = false;
// LEVELSELECT=1: every map node open (walk the whole island map, #189).
CheatConfig.LevelSelect = Environment.GetEnvironmentVariable("LEVELSELECT") == "1";
bool gemStamp = Environment.GetEnvironmentVariable("GEMSTAMP") == "1";
int flyStop = int.TryParse(Environment.GetEnvironmentVariable("FLYSTOP"), out int fs) ? fs : 0;
uint mapLevel = uint.TryParse(Environment.GetEnvironmentVariable("MAPLEVEL"), out uint ml) ? ml : 0;
bool mapLevelSet = false;
// TITLESTATE=<n>: once the main menu (title state 5) shows, request title state n
// (6 options, 12 game over, 13/14 password/load; #189 menu worlds).
uint titleStateReq = uint.TryParse(Environment.GetEnvironmentVariable("TITLESTATE"), out uint tsr) ? tsr : 0;
int titleMenuRenders = 0;
// PACELOG=1 writes state/logs/pacing.txt (unlock arm, land-lock gates).
if (Environment.GetEnvironmentVariable("PACELOG") == "1") ConfigManager.View.SetBool("Diagnostics.FramePacing", true);
// CAMTRACE=1 writes state/logs/camtrace.txt (one line per CamFollow: progress, LevelUpdate branch, cam_speed).
if (Environment.GetEnvironmentVariable("CAMTRACE") == "1") FramePacing.CameraTrace = true;
// VIEWBOOL=<Key,...>: turn on ViewConfig bool settings (e.g. GemSparkle, #244); !Key turns one off.
foreach (string key in (Environment.GetEnvironmentVariable("VIEWBOOL") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
    ConfigManager.View.SetBool(key.TrimStart('!'), !key.StartsWith('!'));
// POKE=<hexaddr>=<hexval>,...: RAM words written before every render (e.g. 80061988=3FFFFFFE owns every gem).
var pokes = (Environment.GetEnvironmentVariable("POKE") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(p => p.Split('=')).Select(p => (Addr: Convert.ToUInt32(p[0], 16), Value: Convert.ToUInt32(p[1], 16))).ToArray();
ConfigManager.SaveGame(); ConfigManager.SaveView([]);
string? stateFile = Environment.GetEnvironmentVariable("STATE");
int stateAt = int.TryParse(Environment.GetEnvironmentVariable("STATEAT"), out int sa) ? sa : 120;
bool stateRequested = false;
if (stateFile != null)
{
    Directory.CreateDirectory(AppPaths.StatesDir);
    File.Copy(stateFile, Path.Combine(AppPaths.StatesDir, "slot1.state"), true);
}

var buttonNames = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
{
    ["Up"] = Controller.Up, ["Down"] = Controller.Down, ["Left"] = Controller.Left, ["Right"] = Controller.Right,
    ["Cross"] = Controller.Cross, ["Square"] = Controller.Square, ["Circle"] = Controller.Circle,
    ["Triangle"] = Controller.Triangle, ["Start"] = Controller.Start,
};
var inputs = new List<(int From, int To, ushort Mask)>();
string[]? path = script.StartsWith("path:") ? script.Split(':') : null;
(double X, double Y, double Z, double S)[] waypoints = path == null ? [] : [.. path[3].Split(';')
    .Select(w => w.Split(',').Select(v => double.Parse(v, Invariant)).ToArray())
    .Select(w => (w[0], w[1], w[2], w.Length > 3 ? w[3] : double.Parse(path[2], Invariant)))];
if (path == null)
    foreach (string part in script.Split(',', StringSplitOptions.RemoveEmptyEntries))
    {
        var (range, names) = (part.Split(':')[0], part.Split(':')[1]);
        ushort mask = 0;
        foreach (string n in names.Split('+')) mask |= buttonNames[n];
        inputs.Add((int.Parse(range.Split('-')[0]), int.Parse(range.Split('-')[1]), mask));
    }

var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(gameDll);
var game = assembly.GetType("Recompiled.CrashBandicoot")!;
const uint CrashPointer = 0x800566B4u, CamZone = 0x80057914u;
// While flying, hazards must not kill Crash: drop GOOL events sent to him and any
// change into a death/warp state.
bool flying = false;
var blockEvents = (Environment.GetEnvironmentVariable("BLOCK") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(e => Convert.ToUInt32(e, 16)).ToHashSet();
using var noEvents = new Hook(game.GetMethod("func_80024040")!,
    (Action<Action<CpuContext, IMemory>, CpuContext, IMemory>)((original, c, m) =>
    {
        if (flying && c.A1 == m.ReadU32(CrashPointer) && (blockEvents.Count == 0 || blockEvents.Contains(c.A2)))
        {
            c.V0 = 0;
            return;
        }
        original(c, m);
    }));
using var noDeath = new Hook(game.GetMethod("func_8001D698")!,
    (Action<Action<CpuContext, IMemory>, CpuContext, IMemory>)((original, c, m) =>
    {
        if (flying && c.A0 == m.ReadU32(CrashPointer) && c.A1 is (>= 22 and <= 31) or 40 or 41) return;
        original(c, m);
    }));
// OBJHIDE=<entity id,...> skips drawing those objects' SVTX meshes; OBJSIZE=<entity id>:<value>
// draws those objects (ids comma-separated) with another OT bias (obj->size, 0x138, the GOOL zindex).
var hideIds = (Environment.GetEnvironmentVariable("OBJHIDE") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(int.Parse).ToHashSet();
string[] sizeSpec = (Environment.GetEnvironmentVariable("OBJSIZE") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
var sizeIds = sizeSpec.Length == 2 ? sizeSpec[0].Split(',').Select(int.Parse).ToHashSet() : [];
int EntityId(IMemory m, uint obj)
{
    uint entity = m.ReadU32(obj + 0x110);
    return (entity & 0xFFE00000u) == 0x80000000u ? m.ReadU16(entity + 8) : -1;
}
using var svtxHook = hideIds.Count > 0 || sizeSpec.Length == 2
    ? new Hook(game.GetMethod("func_80018964")!,
        (Action<Action<CpuContext, IMemory>, CpuContext, IMemory>)((original, c, m) =>
        {
            int id = (c.A2 & 0xFFE00000u) == 0x80000000u ? EntityId(m, c.A2) : -1;
            if (hideIds.Contains(id)) return;
            if (sizeIds.Contains(id))
            {
                uint saved = m.ReadU32(c.A2 + 0x138);
                m.WriteU32(c.A2 + 0x138, (uint)int.Parse(sizeSpec[1]));
                original(c, m);
                m.WriteU32(c.A2 + 0x138, saved);
                return;
            }
            original(c, m);
        }))
    : null;
const string Alpha = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_!";
static string Eid(uint e) => new([.. new[] { 25, 19, 13, 7, 1 }.Select(s => Alpha[(int)(e >> s) & 63])]);

string[] freeCamSpec = (Environment.GetEnvironmentVariable("FREECAM") ?? "").Split(':');
int freeCamAt = freeCamSpec.Length == 2 ? int.Parse(freeCamSpec[0]) : 0, freeCamRenders = 0, freeCamWait = 0;
double[][]? freeCam = freeCamSpec.Length == 2
    ? [.. freeCamSpec[1].Split('|').Select(o => o.Split(',').Select(v => double.Parse(v, Invariant)).ToArray())] : null;

bool booted = false;
int frames = 0, renders = 0;
int[]? origin = null;
var frameLog = new List<object>();
// cpu.txt: the native-wide pass's CPU time (wideCpu, ms) of every render, one per line.
var cpuLog = new System.Text.StringBuilder();
var hashLog = new System.Text.StringBuilder();
int verifyFrames = 0, verifyBad = 0;
var verifyLog = new System.Text.StringBuilder();
void Save()
{
    File.WriteAllText(Path.Combine(output, "log.json"),
        JsonSerializer.Serialize(frameLog, new JsonSerializerOptions { WriteIndented = true }));
    File.WriteAllText(Path.Combine(output, "cpu.txt"), cpuLog.ToString());
    if (hashLog.Length > 0) File.WriteAllText(Path.Combine(output, "hash.txt"), hashLog.ToString());
    if (verifyFrames > 0) File.WriteAllText(Path.Combine(output, "verify.txt"), $"frames {verifyFrames} differing {verifyBad}{Environment.NewLine}{verifyLog}");
}

using var boot = new Hook(typeof(FramePacing).GetMethod(nameof(FramePacing.PreNsInit))!,
    (Func<Func<CpuContext, IMemory, bool>, CpuContext, IMemory, bool>)((original, c, m) =>
    {
        if (!booted) { c.A1 = level; booted = true; }
        CheatManager.SetAllGems(true);
        return original(c, m);
    }));
Event.AddListener<VSyncEvent>(_ => frames++);
Event.AddListener<PadReadEvent>(e =>
{
    if (e.Port != 0) return;
    ushort mask = 0;
    foreach (var r in inputs) if (frames >= r.From && frames < r.To) mask |= r.Mask;
    e.Buttons = (ushort)~mask;
});

int[] CrashPos(IMemory m)
{
    uint crash = m.ReadU32(CrashPointer);
    if ((crash & 0xFF000000u) != 0x80000000u) return [];
    return [(int)m.ReadU32(crash + 0x80) >> 8, (int)m.ReadU32(crash + 0x84) >> 8, (int)m.ReadU32(crash + 0x88) >> 8];
}

var landAcc = typeof(FramePacing).GetField("_crashLandAcc", BindingFlags.Static | BindingFlags.NonPublic)!;
int crashMeshHash = 0;
int CrashWord(IMemory m, uint off)
{
    uint crash = m.ReadU32(CrashPointer);
    return (crash & 0xFF000000u) == 0x80000000u ? (int)m.ReadU32(crash + off) : -1;
}

// OBJLOG=<gool type> logs that type's live objects per frame: entity id, spawn, state, anim frame, x/y/z.
// OBJDUMP=1: every object as [gool type, state, status_b, scale x, y, z].
bool objDump = Environment.GetEnvironmentVariable("OBJDUMP") == "1";
var goolClass = typeof(FramePacing).GetMethod("TryReadGoolClass", BindingFlags.Static | BindingFlags.NonPublic)!;
int objLogType = int.TryParse(Environment.GetEnvironmentVariable("OBJLOG"), out int olt) ? olt : -1;
List<int[]> LiveObjects(IMemory m)
{
    var found = new List<int[]>();
    void Walk(uint obj, int depth)
    {
        for (int n = 0; (obj & 0xFFE00000u) == 0x80000000u && n < 96 && depth < 8; n++)
        {
            if (m.ReadU32(obj) == 2) Walk(m.ReadU32(obj + 4), depth + 1);
            else
            {
                if (objDump)
                {
                    var args = new object[] { m, obj, 0u, 0u };
                    bool ok = (bool)goolClass.Invoke(null, args)!;
                    found.Add([ok ? (int)(uint)args[2] : -1, (int)m.ReadU32(obj + 0x2C), (int)m.ReadU32(obj + 0xCC),
                        (int)m.ReadU32(obj + 0x98), (int)m.ReadU32(obj + 0x9C), (int)m.ReadU32(obj + 0xA0)]);
                }
                uint entity = m.ReadU32(obj + 0x110);
                if ((entity & 0xFFE00000u) == 0x80000000u && m.ReadU8(entity + 18) == objLogType)
                    found.Add([m.ReadU16(entity + 8), m.ReadU8(entity + 19), (int)m.ReadU32(obj + 0x2C),
                        (int)m.ReadU32(obj + 0x10C) >> 8, (int)m.ReadU32(obj + 0x80) >> 8, (int)m.ReadU32(obj + 0x84) >> 8,
                        (int)m.ReadU32(obj + 0x88) >> 8]);
                Walk(m.ReadU32(obj + 0x6C), depth + 1);
            }
            obj = m.ReadU32(obj + 0x68);
        }
    }
    try { for (int h = 0; h < 8; h++) Walk(m.ReadU32(0x80060DB8u + (uint)h * 8 + 4), 0); } catch { }
    return found;
}

object Describe(IMemory m)
{
    uint zoneEntry = m.ReadU32(CamZone);
    var worlds = new List<object>();
    string zoneName = "";
    try
    {
        if ((zoneEntry & 0xFFE00000u) == 0x80000000u)
        {
            zoneName = Eid(m.ReadU32(zoneEntry + 4));
            uint zone = m.ReadU32(zoneEntry + 0x10);
            if ((zone & 0xFFE00000u) != 0x80000000u) zone += zoneEntry;
            int count = (int)m.ReadU32(zone);
            for (int i = 0; i < count && i < 8; i++)
            {
                uint w = zone + 4 + (uint)i * 0x40;
                uint header = m.ReadU32(w + 0x10);
                worlds.Add(new
                {
                    eid = Eid(m.ReadU32(w)), polys = (int)m.ReadU32(header + 0x0C), backdrop = m.ReadU32(header + 0x1C),
                    hx = (int)m.ReadU32(header), hy = (int)m.ReadU32(header + 4), hz = (int)m.ReadU32(header + 8),
                });
            }
        }
    }
    catch { }
    var mat = Enumerable.Range(0, 9).Select(i => (int)(short)m.ReadU16(0x800577E4u + (uint)i * 2)).ToArray();
    return new
    {
        render = renders, frame = frames, zone = zoneName, crash = CrashPos(m),
        st = CrashWord(m, 0x2C), anim = CrashWord(m, 0x10C), acc = Math.Round((double)landAcc.GetValue(null)!, 2), mesh = crashMeshHash,
        cam = new[] { (int)m.ReadU32(0x80057864u) >> 8, (int)m.ReadU32(0x80057868u) >> 8, (int)m.ReadU32(0x8005786Cu) >> 8 },
        proj = (int)m.ReadU32(0x800578D0u), matrix = mat, worlds, cpu = FramePacing.LastNativeWideCpuMs,
        objs = objLogType >= 0 || objDump ? LiveObjects(m) : null,
    };
}

var fogField = typeof(FramePacing).GetField("_nativeWideFogBackground", BindingFlags.Static | BindingFlags.NonPublic)!;
using var voidHook = Environment.GetEnvironmentVariable("VOID") == "1"
    ? new Hook(typeof(FramePacing).GetMethod(nameof(FramePacing.DrawNativeWideWorld))!,
        (Action<Action>)(original => { fogField.SetValue(null, (uint?)0xFF00FFu); original(); }))
    : null;
// WIDEHASH=1: hash.txt gets "<render> <hash>" of the side/core triangles each DrawNativeWideWorld
// submits (FramePacing.NativeWidePendingHash): two builds' runs show whether they draw the same.
using var hashHook = Environment.GetEnvironmentVariable("WIDEHASH") == "1"
    ? new Hook(typeof(FramePacing).GetMethod(nameof(FramePacing.DrawNativeWideWorld))!,
        (Action<Action>)(original => { hashLog.Append(renders).Append(' ').Append(FramePacing.NativeWidePendingHash().ToString("X16")).AppendLine(); original(); }))
    : null;
// WIDEVERIFY=1: every native-wide pass runs twice, original slow paths then fast paths
// (FramePacing._nativeWideFastPaths); verify.txt counts frames whose triangles differ.
const BindingFlags Priv = BindingFlags.Static | BindingFlags.NonPublic;
var fastField = typeof(FramePacing).GetField("_nativeWideFastPaths", Priv);
using var verifyHook = Environment.GetEnvironmentVariable("WIDEVERIFY") == "1"
    ? new Hook(typeof(FramePacing).GetMethod("RenderNativeWideWorldSides", Priv)!,
        (Func<Func<IMemory, bool>, IMemory, bool>)((original, m) =>
        {
            fastField!.SetValue(null, false);
            bool slowOk = original(m);
            ulong slow = FramePacing.NativeWidePendingHash();
            foreach (string list in new[] { "_nativeWidePending", "_nativeWideCorePending" })
                ((System.Collections.IList)typeof(FramePacing).GetField(list, Priv)!.GetValue(null)!).Clear();
            typeof(FramePacing).GetMethod("ClearNativeWideUserCore", Priv)!.Invoke(null, null);
            fastField.SetValue(null, true);
            bool fastOk = original(m);
            ulong fast = FramePacing.NativeWidePendingHash();
            verifyFrames++;
            if (slow != fast || slowOk != fastOk) { verifyBad++; verifyLog.Append(renders).Append(' ').Append(slow.ToString("X16")).Append(' ').Append(fast.ToString("X16")).AppendLine(); }
            return fastOk;
        }))
    : null;
var repairType = typeof(FramePacing).GetNestedType("NativeWideRepair", BindingFlags.NonPublic)!;
using var noFix = Environment.GetEnvironmentVariable("NOFIX") == "1"
    ? new Hook(typeof(FramePacing).GetMethod("NativeWideSceneRepairs", BindingFlags.Static | BindingFlags.NonPublic)!,
        typeof(NoFix).GetMethod(nameof(NoFix.Empty))!.MakeGenericMethod(repairType))
    : null;
// NOEARLY=1 keeps the game's own spawn timing for ruins objects (no early 16:9 spawns).
var ruinsRadius = typeof(FramePacing).GetMethod("NativeWideRuinsRadius", BindingFlags.Static | BindingFlags.NonPublic);
using var noEarly = Environment.GetEnvironmentVariable("NOEARLY") == "1" && ruinsRadius != null
    ? new Hook(ruinsRadius, (Func<Func<byte, byte, int>, byte, byte, int>)((original, type, spawn) => 0))
    : null;
var canopyOf = typeof(FramePacing).GetMethod("NativeWideCanopyOf", BindingFlags.Static | BindingFlags.NonPublic)!;
using var noCanopy = Environment.GetEnvironmentVariable("NOCANOPY") == "1"
    ? new Hook(canopyOf, typeof(NoFix).GetMethod(nameof(NoFix.None))!.MakeGenericMethod(canopyOf.ReturnType))
    : null;
// NOSKY=1 drops the sky arc repairs, so with VOID=1 holes the extended sky hid show magenta.
using var noSky = Environment.GetEnvironmentVariable("NOSKY") == "1"
    ? new Hook(typeof(FramePacing).GetMethod("NativeWideSkyArc", BindingFlags.Static | BindingFlags.NonPublic)!,
        typeof(NoFix).GetMethod(nameof(NoFix.NoArc))!)
    : null;

// NOWARPBLEND=1 turns off the #224 warp-in mesh blend (before/after pairs).
using var noWarpBlend = Environment.GetEnvironmentVariable("NOWARPBLEND") == "1"
    ? new Hook(typeof(FramePacing).GetMethod("PatchWarpMesh", BindingFlags.Static | BindingFlags.NonPublic)!,
        (Action<Action<CpuContext, IMemory, uint, uint, bool>, CpuContext, IMemory, uint, uint, bool>)
        ((original, c, m, obj, drawn, blend) => { }))
    : null;
// WARPSNAP=1 captures only while Crash is in Warp_In (NTSC-U 40) / Warp_Out (32), plus 4 renders after.
bool warpSnap = Environment.GetEnvironmentVariable("WARPSNAP") == "1";
int warpTail = 0;
bool CrashWarping(IMemory m)
{
    uint crash = m.ReadU32(CrashPointer);
    if ((crash & 0xFF000000u) != 0x80000000u) return false;
    uint st = m.ReadU32(crash + 0x2C);
    if (st is 40 or 41 or 32) warpTail = 4;
    else if (warpTail > 0) warpTail--;
    else return false;
    return true;
}

// Hash of Crash's mesh as drawn (after the pacing patch) on the last draw: shows whether
// a present drew a new pose (#224).
using var meshHook = warpSnap
    ? new Hook(typeof(FramePacing).GetMethod(nameof(FramePacing.PreGfxTransformMesh))!,
        (Func<Func<CpuContext, IMemory, bool>, CpuContext, IMemory, bool>)((original, c, m) =>
        {
            bool run = original(c, m);
            if (c.A2 == m.ReadU32(CrashPointer) && (c.A0 & 0xFF000000u) == 0x80000000u)
            {
                var h = new HashCode();
                for (uint i = 0; i < 1024; i += 4) h.Add(m.ReadU32(c.A0 + i));
                crashMeshHash = h.ToHashCode();
            }
            return run;
        }))
    : null;

// TRILOG=<render> writes every triangle the backend gets during that render to tris<render>.txt.
int triLogRender = int.TryParse(Environment.GetEnvironmentVariable("TRILOG"), out int tlr) ? tlr : -1;
// WEDGE=1 (#221): on the island map, keep tris<render>.txt + w<render>.png for renders where a
// triangle covers the top-left corner of the frame (only the sky fill belongs there). At most 12.
bool wedge = Environment.GetEnvironmentVariable("WEDGE") == "1";
int wedgeKept = 0;
using var triHook = triLogRender >= 0 || wedge
    ? new Hook(typeof(GlBackend).GetMethod(nameof(GlBackend.DrawTri))!, (TriLog.Hook)TriLog.Draw)
    : null;
using var draw = new Hook(typeof(LibGpu).GetMethod(nameof(LibGpu.DrawOTag))!,
    (Action<Action<CpuContext, IMemory>, CpuContext, IMemory>)((original, c, m) =>
    {
        foreach (var (pa, pv) in pokes) m.WriteU32(pa, pv);
        if (aspect > 0 && GpuHle.WideAspect != aspect) { GpuHle.WideAspect = aspect; GpuHle.RefreshWideFov(); }
        // MAPLEVEL=<slot>: after New Game, the island map opens at that node (written
        // every frame until IsldC has started, so it wins over the new game's 99).
        if (mapLevel != 0 && !mapLevelSet)
        {
            if (FramePacing.IslandMapShowing(m)) mapLevelSet = true;
            else { m.WriteU32(0x800618DCu, mapLevel); m.WriteU32(0x8006194Cu, mapLevel); }
        }
        if (titleStateReq != 0 && titleMenuRenders >= 0 && m.ReadU32(RecompOne.Runtime.Catalogs.Catalog.LevelIdAddr) == 25u)
        {
            uint ts = m.ReadU32(0x800566E0u);
            if ((ts & 0xFF000000u) == 0x80000000u && m.ReadU32(ts + 0x35D0u) == 5u && ++titleMenuRenders > 60)
            { m.WriteU32(0x800618D4u, titleStateReq); titleMenuRenders = -1; }
        }
        if (renders + 1 == triLogRender) TriLog.Start(Path.Combine(output, $"tris{renders + 1:D5}.txt"));
        else if (wedge && FramePacing.IslandMapShowing(m)) TriLog.StartProbe();
        original(c, m); renders++;
        cpuLog.Append(FramePacing.LastNativeWideCpuMs.ToString("0.000", Invariant)).AppendLine();
        if (wedge && TriLog.Probing)
        {
            string buf = TriLog.TakeBuffer();
            // Kept when NO opaque triangle covers the corner: the sky band left a gap there.
            if (!TriLog.Hit && frames >= 1500) File.AppendAllText(Path.Combine(output, "wedge.txt"), $"{renders} {frames} prog={m.ReadU32(0x80057920u):X} path={m.ReadU32(0x8005791Cu):X} len={m.ReadU16(m.ReadU32(0x8005791Cu) + 0x1Eu)} mode={m.ReadU16(m.ReadU32(0x8005791Cu) + 0x20u)} zone={m.ReadU32(0x80057914u):X}" + Environment.NewLine);
            if (!TriLog.Hit && frames >= 1500 && wedgeKept < 12 && GpuHle.Backend is GlBackend wb)
            {
                wedgeKept++;
                File.WriteAllText(Path.Combine(output, $"tris{renders:D5}.txt"), buf);
                var wenv = Runtime.Gpu!.CurrentHleDrawEnv;
                wb.PresentDisplay(wenv.ClipX0, wenv.ClipY0, wenv.ClipX1 - wenv.ClipX0 + 1, wenv.ClipY1 - wenv.ClipY0 + 1);
                Capture(wb, Path.Combine(output, $"w{renders:D5}.png"));
                frameLog.Add(Describe(m));
            }
        }
        TriLog.Stop();
        if (stateFile != null && !stateRequested && frames >= stateAt) { SaveStates.RequestLoad(1); stateRequested = true; }
        // FLYSTOP=<frame>: the flight ends there and Crash falls and lands on his own
        // (cutscene triggers that need him grounded, e.g. Tawna in the Great Hall).
        if (path != null && flyStop > 0 && frames >= flyStop) { flying = false; path = null; }
        if (path != null && frames >= int.Parse(path[1]))
        {
            flying = true;
            uint crash = m.ReadU32(CrashPointer);
            if ((crash & 0xFF000000u) == 0x80000000u)
            {
                origin ??= [(int)m.ReadU32(crash + 0x80), (int)m.ReadU32(crash + 0x84), (int)m.ReadU32(crash + 0x88)];
                double time = (frames - int.Parse(path[1])) / 60.0;
                var at = (X: origin[0] / 256.0, Y: origin[1] / 256.0, Z: origin[2] / 256.0);
                (double X, double Y, double Z) dir = (0, 0, 0);
                foreach (var w in waypoints)
                {
                    double len = Math.Sqrt((w.X - at.X) * (w.X - at.X) + (w.Y - at.Y) * (w.Y - at.Y) + (w.Z - at.Z) * (w.Z - at.Z));
                    if (len < 1) continue;
                    double d = time * w.S, t = Math.Min(d, len) / len;
                    if (d > 0 && d < len) dir = ((w.X - at.X) / len, (w.Y - at.Y) / len, (w.Z - at.Z) / len);
                    at = (at.X + (w.X - at.X) * t, at.Y + (w.Y - at.Y) * t, at.Z + (w.Z - at.Z) * t);
                    time -= Math.Min(d, len) / w.S;
                }
                // GEMSTAMP=1: the Great Hall's gem path cameras follow only while a gem
                // platform carries Crash (gem_stamp = frames_elapsed, as in #87).
                if (gemStamp) m.WriteU32(0x80061990u, m.ReadU32(0x80060E04u));
                // A small velocity keeps StopAtZone re-homing Crash's zone.
                m.WriteU32(crash + 0xCC, m.ReadU32(crash + 0xCC) & ~0x20u);
                m.WriteU32(crash + 0xA4, (uint)(int)(dir.X * 0x8000)); m.WriteU32(crash + 0xA8, (uint)(int)(dir.Y * 0x8000));
                m.WriteU32(crash + 0xAC, (uint)(int)(dir.Z * 0x8000));
                m.WriteU32(crash + 0x80, (uint)(int)(at.X * 256)); m.WriteU32(crash + 0x84, (uint)(int)(at.Y * 256));
                m.WriteU32(crash + 0x88, (uint)(int)(at.Z * 256));
                // As the Fly cheat does: Crash's zone follows the camera's.
                uint zone = m.ReadU32(CamZone);
                if ((zone & 0xFF000000u) == 0x80000000u) m.WriteU32(crash + 0x28, zone);
            }
        }
        if (renders % snapEvery == 0 && frames >= snapFrom && (!warpSnap || CrashWarping(m))
            && GpuHle.Backend is GlBackend backend)
        {
            var env = Runtime.Gpu!.CurrentHleDrawEnv;
            backend.PresentDisplay(env.ClipX0, env.ClipY0, env.ClipX1 - env.ClipX0 + 1, env.ClipY1 - env.ClipY0 + 1);
            // WARPSNAP keeps pixels in memory: PNG encoding per present slowed the
            // presents it was measuring to under 30 FPS (no skip presents left).
            if (warpSnap) Deferred.Grab(backend, Path.Combine(output, $"r{renders:D5}.png"));
            else Capture(backend, Path.Combine(output, $"r{renders:D5}.png"));
            frameLog.Add(Describe(m));
            Save();
        }
        if (Environment.GetEnvironmentVariable("DUMPVRAM") is string dump && dump.Split(',').Select(int.Parse).Contains(renders))
        {
            var vram = new ushort[1024 * 512];
            if (GpuHle.Backend is GlBackend vb) vb.ReadVram(0, 0, 1024, 512, vram); else Runtime.Gpu!.Vram.CopyTo(vram, 0);
            var bytes = new byte[vram.Length * 2];
            Buffer.BlockCopy(vram, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(Path.Combine(output, $"vram{renders:D5}.bin"), bytes);
        }
        if (freeCam != null && frames >= freeCamAt)
        {
            const int hold = 12;
            int shot = freeCamRenders / hold, step = freeCamRenders % hold;
            if (step == hold - 2 && GpuHle.Backend is GlBackend fb)
            {
                var fe = Runtime.Gpu!.CurrentHleDrawEnv;
                fb.PresentDisplay(fe.ClipX0, fe.ClipY0, fe.ClipX1 - fe.ClipX0 + 1, fe.ClipY1 - fe.ClipY0 + 1);
                Capture(fb, Path.Combine(output, $"cam{shot}.png"));
                frameLog.Add(Describe(m));
            }
            if (shot >= freeCam.Length + 1) { Save(); throw new Finished(); }
            if (step == 0 && shot >= 1)
            {
                var o = freeCam[shot - 1];
                FreeCam.Nudge(o[0], o[1], o[2], o[3], o[4]);
                if (!FreeCam.Start()) { File.WriteAllText(Path.Combine(output, "error.txt"), "free camera refused"); throw new Finished(); }
            }
            // The first pass needs a few steps at 30 Hz before it can start.
            if (shot != 1 || step != 1 || FreeCam.Drawing || freeCamWait++ > 60) freeCamRenders++;
        }
        if (frames >= seconds * 60) { Save(); throw new Finished(); }
    }));

try { assembly.GetType("Recompiled.Entry")!.GetMethod("Run")!.Invoke(null, [new PSMemory(), disc]); }
catch (TargetInvocationException ex) when (ex.InnerException is Finished) { }
catch (Finished) { }
catch (Exception ex) { File.WriteAllText(Path.Combine(output, "error.txt"), ex.ToString()); }
finally { Save(); Deferred.Flush(); Runtime.Shutdown(); }

static void Capture(GlBackend backend, string file)
{
    if (!Deferred.Read(backend, out int[] pixels, out int width, out int height)) return;
    Deferred.Write(pixels, width, height, file);
}

static class Deferred
{
    static readonly List<(int[] Pixels, int W, int H, string File)> _shots = [];
    public static void Grab(GlBackend backend, string file)
    {
        if (Read(backend, out int[] pixels, out int w, out int h)) _shots.Add((pixels, w, h, file));
    }
    public static void Flush()
    {
        foreach (var s in _shots) Write(s.Pixels, s.W, s.H, s.File);
        _shots.Clear();
    }
    public static bool Read(GlBackend backend, out int[] pixels, out int width, out int height)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        width = (int)typeof(GlBackend).GetField("_presentW", fields)!.GetValue(backend)!;
        height = (int)typeof(GlBackend).GetField("_presentH", fields)!.GetValue(backend)!;
        pixels = new int[width * height];
        return backend.ReadPresentArgb(pixels);
    }
    public static void Write(int[] pixels, int width, int height, string file)
    {
    var rgba = new byte[pixels.Length * 4];
    for (int i = 0; i < pixels.Length; i++)
    {
        rgba[i * 4] = (byte)(pixels[i] >> 16);
        rgba[i * 4 + 1] = (byte)(pixels[i] >> 8);
        rgba[i * 4 + 2] = (byte)pixels[i];
        rgba[i * 4 + 3] = 255;
    }
    using var stream = File.Create(file);
    new ImageWriter().WritePng(rgba, width, height, ColorComponents.RedGreenBlueAlpha, stream);
    }
}

sealed class Finished : Exception { }

static class NoFix
{
    public static IReadOnlyList<T> Empty<T>(Func<IMemory, object, IReadOnlyList<T>> original, IMemory m, object world) => [];
    public static T? None<T>(Func<uint, T> original, uint level) => default;
    public static bool NoArc(Func<IMemory, object, uint, bool> original, IMemory m, object world, uint level) => false;
}

static class TriLog
{
    public delegate void Orig(GlBackend self, in HleVertex a, in HleVertex b, in HleVertex c, in PrimFlags f);
    public delegate void Hook(Orig orig, GlBackend self, in HleVertex a, in HleVertex b, in HleVertex c, in PrimFlags f);
    static TextWriter? _out;
    static int _n;
    // WEDGE mode (#221): every render buffered, kept only if a triangle covers (PX, PY).
    static bool _probe;
    public static bool Hit { get; private set; }
    public static void Start(string file) { _out = new StreamWriter(file); _n = 0; _probe = false; }
    public static bool Probing => _probe && _out != null;
    public static void StartProbe() { _out = new StringWriter(); _n = 0; _probe = true; Hit = false; }
    public static void Stop() { _out?.Dispose(); _out = null; _probe = false; }
    public static string TakeBuffer() { string s = _out?.ToString() ?? ""; _out = null; _probe = false; return s; }
    static bool Covers(in HleVertex a, in HleVertex b, in HleVertex c, float x, float y)
    {
        float d1 = (x - b.X) * (a.Y - b.Y) - (a.X - b.X) * (y - b.Y);
        float d2 = (x - c.X) * (b.Y - c.Y) - (b.X - c.X) * (y - c.Y);
        float d3 = (x - a.X) * (c.Y - a.Y) - (c.X - a.X) * (y - a.Y);
        bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }
    public static void Draw(Orig orig, GlBackend self, in HleVertex a, in HleVertex b, in HleVertex c, in PrimFlags f)
    {
        bool hit = false;
        if (_probe && !f.SemiTrans)
        {
            var env = Runtime.Gpu!.CurrentHleDrawEnv;
            hit = Covers(a, b, c, env.ClipX0 + 2, env.ClipY0 + 8);
        }
        if (hit) Hit = true;
        _out?.WriteLine($"{_n++}{(hit ? " HIT" : "")} {f.WideMode} ot={GpuHle.CurrentOtSlot} kind={GpuHle.CurrentPrimitiveKind} tex={f.Textured} semi={f.SemiTrans} tp={f.TPage:X} clut={f.Clut:X} "
            + $"{a.X:F1},{a.Y:F1},{a.Z:F0} {b.X:F1},{b.Y:F1},{b.Z:F0} {c.X:F1},{c.Y:F1},{c.Z:F0} uv {a.U},{a.V} {b.U},{b.V} {c.U},{c.V} "
            + $"rgb {a.R},{a.G},{a.B} {b.R},{b.G},{b.B} {c.R},{c.G},{c.B}");
        orig(self, a, b, c, f);
    }
}
