using System.Diagnostics;
using System.Runtime.Loader;
using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Config;

namespace RecompOne.Runtime.Modding;

public static partial class ModLoader
{
    const string ToolArgument = "--mod-tool";

    public static bool IsToolRun(string[] args) => args.Length >= 2 && args[0] == ToolArgument;

    /// <summary>Opens the <see cref="IModTool"/> of a mod in its own process.</summary>
    public static bool StartTool(string modId, params string[] args)
    {
        if (OperatingSystem.IsAndroid() || Environment.ProcessPath is not { } program) return false;
        try
        {
            var start = new ProcessStartInfo(program) { WorkingDirectory = AppPaths.Root, UseShellExecute = false };
            start.ArgumentList.Add(ToolArgument);
            start.ArgumentList.Add(modId);
            foreach (var a in args) start.ArgumentList.Add(a);
            using var process = Process.Start(start);
            return process != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"[Mods] {modId}: tool not started: {ex.Message}");
            return false;
        }
    }

    /// <summary>The started process: only a mod the user turned on, and never a withdrawn one, as in the game.</summary>
    public static int RunTool(string[] args)
    {
        string id = args[1];
        try
        {
            ConfigManager.Load();
            Catalog.Initialize();
            var mod = FilterActive(Discover(AppPaths.ModsDir))
                .FirstOrDefault(c => string.Equals(c.Info.Id, id, StringComparison.OrdinalIgnoreCase));
            if (mod == null)
            {
                Console.Error.WriteLine($"[Mods] {id}: not installed or not enabled");
                return 1;
            }
            if (Store.ModStore.BlockedReason(mod.Info) is { } why)
            {
                Console.Error.WriteLine($"[Mods] {id}: withdrawn from the mod store, not loading: {why}");
                return 1;
            }
            if (Build(mod, Path.Combine(AppPaths.ModsDir, ".cache")) is not { } bytes) return 1;
            using var stream = new MemoryStream(bytes);
            var assembly = new AssemblyLoadContext($"tool-{id}").LoadFromStream(stream);
            var type = assembly.GetTypes().FirstOrDefault(t => !t.IsAbstract && typeof(IModTool).IsAssignableFrom(t));
            if (type == null || Activator.CreateInstance(type) is not IModTool tool)
            {
                Console.Error.WriteLine($"[Mods] {id}: has no tool");
                return 1;
            }
            tool.Run(args[2..]);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Mods] {id}: {ex}");
            return 1;
        }
    }
}
