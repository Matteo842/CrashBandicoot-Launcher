// PAL boot harness. Args: recomp | run <seconds>
using System.Reflection;
using System.Runtime.Loader;
using CrashBandicoot.Launcher.Recomp;
using RecompOne.Recompiler.CodeGen;
using RecompOne.Recompiler.Config;
using RecompOne.Runtime;
using RecompOne.Runtime.Cdrom;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Memory;

string root = @"D:\GitHub\CrashBandicoot-Launcher\artifacts\pal";
string disc = @"D:\GitHub\CrashBandicoot-Launcher\Crash Bandicoot (Europe, Australia).cue";
string src = Path.Combine(root, "game", "src"), dll = Path.Combine(root, "game", "game.recomp.dll");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
if (args[0] == "post") { PostPassApplier.Apply(Path.Combine(src, "main.cs"), args[1], Convert.ToUInt32(args[2], 16)); Console.WriteLine("post OK"); return; }
if (args[0] == "compile") { GameCompiler.CompileToDll(src, dll, new Progress<string>(Console.WriteLine)); return; }
if (args[0] == "recomp")
{
    Directory.CreateDirectory(src);
    foreach (var f in Directory.EnumerateFiles(src, "*.cs")) File.Delete(f);
    var config = ConfigLoader.Load(Path.Combine(root, "CrashBandicoot.pal.json"));
    config.Cue = disc; config.Game.Output = src;
    using (var fs = CueFs.Open(disc)) OverlayWriter.Write(config, fs, src);
    if (args.Length > 1) PostPassApplier.Apply(Path.Combine(src, "main.cs"), args[1]);
    GameCompiler.CompileToDll(src, dll, new Progress<string>(Console.WriteLine));
    Console.WriteLine("DLL " + dll);
    return;
}
int seconds = int.Parse(args[1]); File.WriteAllText(Path.Combine(root, "run.pid"), Environment.ProcessId.ToString());
string state = Path.Combine(root, "run", "state");
AppPaths.SetRoot(state); Directory.CreateDirectory(state); Directory.SetCurrentDirectory(state);
ConfigManager.Load(); RecompOne.Runtime.Host.GameRegion.Set("SCES-00344");
ConfigManager.Game.CdPath = disc; ConfigManager.Game.Muted = true;
ConfigManager.View.Widescreen = false; ConfigManager.View.InternalResolution = 1; ConfigManager.View.Fullscreen = false;
ConfigManager.SaveGame(); ConfigManager.SaveView([]);
new Thread(() => { Thread.Sleep(seconds * 1000); Console.WriteLine("TIMEOUT alive"); Environment.Exit(0); }) { IsBackground = true }.Start();
var presses = args.Skip(2).Select(a => a.Split(':')).Select(a => (t: double.Parse(a[0]), d: a.Length > 2 ? double.Parse(a[2]) : 0.25, b: a[1] switch { "x" => RecompOne.Runtime.Hardware.Controller.Cross, "start" => RecompOne.Runtime.Hardware.Controller.Start, "down" => (ushort)(1 << 6), "right" => (ushort)(1 << 5), "left" => (ushort)(1 << 7), "up" => (ushort)(1 << 4), _ => (ushort)0 })).ToList();
var sw = System.Diagnostics.Stopwatch.StartNew();
RecompOne.Runtime.Events.Event.AddListener<RecompOne.Runtime.Events.PadReadEvent>(e =>
{
    if (e.Port != 0) return; double now = sw.Elapsed.TotalSeconds; ushort b = 0;
    foreach (var p in presses) if (now >= p.t && now < p.t + p.d) b |= p.b;
    e.Buttons = (ushort)~b;
});
var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
var game = asm.GetType("Recompiled.CrashBandicoot")!;
uint? level = Environment.GetEnvironmentVariable("PAL_LEVEL") is { Length: > 0 } lv ? uint.Parse(lv) : null;
bool booted = false;
using var nsHook = level == null ? null : new MonoMod.RuntimeDetour.Hook(game.GetMethod("func_80015FFC")!,
    (Action<Action<RecompOne.Runtime.Context.CpuContext, IMemory>, RecompOne.Runtime.Context.CpuContext, IMemory>)((orig, c, m) =>
    {
        if (!booted) { Console.WriteLine($"NsInit lid={c.A1} -> {level}"); c.A1 = level.Value; booted = true; }
        orig(c, m);
    }));
try { asm.GetType("Recompiled.Entry")!.GetMethod("Run")!.Invoke(null, [new PSMemory(), disc]); }
catch (TargetInvocationException ex) { Console.WriteLine("CRASH " + ex.InnerException); Environment.Exit(2); }
Console.WriteLine("Entry returned");
