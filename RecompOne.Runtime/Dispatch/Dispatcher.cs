using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Memory;
using BiosKernel = RecompOne.Runtime.Bios.Bios;

namespace RecompOne.Runtime.Dispatch;

public static class Dispatcher
{
    static readonly OverlayLoadedEvent _overlayEvent = new();
    static readonly Dictionary<string, IOverlay> _registry = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<int, string> _lbaToName = [];
    static readonly List<string> _active = [];
    static readonly Dictionary<uint, Action<CpuContext, IMemory>> _funcMap = [];
    private static IOverlay? _pending;
    /// <summary>True while an overlay waits for its first write (checked on every RAM write).</summary>
    internal static bool HasPending;

    /// <summary>
    /// Optional filter around <see cref="Call"/>. Pre returning false skips the target.
    /// Used for GOOL object updates that the game invokes via function pointer
    /// (MonoMod on the method does not see those <c>Dispatcher.Call</c> sites).
    /// </summary>
    public static Func<uint, CpuContext, IMemory, bool>? CallPre;
    public static Action<uint, CpuContext, IMemory>? CallPost;

    /// <summary>
    /// When MonoMod detours are unavailable (Android), wrap overlay delegates
    /// as they are copied into the call table. Direct recompiler jals still bypass this.
    /// </summary>
    public static Func<Action<CpuContext, IMemory>, Action<CpuContext, IMemory>>? FunctionWrapper;
    public static void Register(string name, IOverlay overlay)
    {
        _registry[name] = overlay;
        if (overlay.LbaStart >= 0) _lbaToName[overlay.LbaStart] = name;
    }

    public static string[] ActiveNames
    {
        get { lock (_active) return _active.ToArray(); }
    }
    
    public static IReadOnlyDictionary<string, IOverlay> Overlays => _registry;

    public static void LoadByLba(int lba)
    {
        if (!_lbaToName.TryGetValue(lba, out var name)) return;
        var overlay = _registry[name];
        if(overlay.Base == 0) {
            Load(name);
            return;
        }

        _pending = overlay;
        HasPending = true;
    }

    public static void NotifyWrite(uint phys)
    {
        var p = _pending;
        if (p == null) return;
        uint start = p.Base & 0x1FFFFFFFu;
        if (phys < start || phys >= start + 0x800u) return;
        _pending = null;
        HasPending = false;
        Load(p.Name);
    }
    public static void ClearPending()
    {
        _pending = null;
        HasPending = false;
    }

    public static void Load(string name)
    {
        if (!_registry.TryGetValue(name, out var overlay))
            throw new KeyNotFoundException($"overlay not registered: {name}");

        bool already;
        lock (_active) already = _active.Remove(name);

        if (!already) HandleRegionOverwrites(overlay);

        lock (_active) _active.Add(name);
        foreach (var (addr, fn) in overlay.Functions)
            _funcMap[addr] = MapFn(fn);

        if (already) return;
        Runtime.OverlayLog.Record(name, OverlayEventKind.Loaded);
        Console.WriteLine($"[Dispatcher] loaded overlay: {name}");

        if (Event.HasAnyListeners<OverlayLoadedEvent>())
        {
            var e = _overlayEvent;
            e.Context = Runtime.Cpu!; e.Memory = Runtime.Mem!;
            e.Name = name;
            Event.Dispatch(e);
        }
    }

    static void HandleRegionOverwrites(IOverlay overlay)
    {
        uint newStart = overlay.Base & 0x1FFFFFFFu;
        uint newEnd = newStart + overlay.Size;
        bool hasRegion = overlay.Base != 0 && overlay.Size != 0;

        List<string>? overwritten = null;
        List<(string Name, int Funcs)>? vramCollisions = null;

        lock (_active)
        {
            foreach (var activeName in _active)
            {
                var other = _registry[activeName];
                bool otherHasRegion = other.Base != 0 && other.Size != 0;

                if (hasRegion && otherHasRegion)
                {
                    uint s = other.Base & 0x1FFFFFFFu;
                    uint e = s + other.Size;

                    if (s < newEnd && e > newStart)
                    {
                        if (s >= newStart && e <= newEnd)
                        {
                            overwritten ??= [];
                            overwritten.Add(activeName);
                        }
                        continue;
                    }
                }

                int shared = CountSharedFunctions(overlay, other);
                if (shared > 0)
                {
                    vramCollisions ??= [];
                    vramCollisions.Add((activeName, shared));
                }
            }

            if (overwritten != null)
                foreach (var d in overwritten) _active.Remove(d);
        }

        if (overwritten != null)
        {
            Rebuild();
            foreach (var d in overwritten)
            {
                Runtime.OverlayLog.Record(d, OverlayEventKind.Overwritten, overlay.Name);
                Console.WriteLine($"[Dispatcher] overlay {d} overwritten by {overlay.Name}");
            }
        }

        if (vramCollisions != null)
        {
            foreach (var (otherName, n) in vramCollisions)
            {
                Runtime.OverlayLog.Record(overlay.Name, OverlayEventKind.VramCollision, $"{otherName} ({n} funcs)");
                Console.WriteLine($"[Dispatcher] overlay {overlay.Name} vvram colision with {otherName}: {n} functions");
            }
        }
    }

    static int CountSharedFunctions(IOverlay a, IOverlay b)
    {
        var smaller = a.Functions.Count <= b.Functions.Count ? a : b;
        var larger = ReferenceEquals(smaller, a) ? b : a;

        int n = 0;
        foreach (var addr in smaller.Functions.Keys)
            if (larger.Functions.ContainsKey(addr)) n++;
        return n;
    }

    public static void TryLoad(string name)
    {
        if (_registry.ContainsKey(name))
            Load(name);
    }

    public static void Unload(string name)
    {
        bool removed;
        lock (_active) removed = _active.Remove(name);
        if (!removed) return;
        Rebuild();
        Runtime.OverlayLog.Record(name, OverlayEventKind.Unloaded);
    }

    /// <summary>Last address called through <see cref="Call"/> (freeze log).</summary>
    internal static uint LastCall;

    public static void Call(CpuContext c, IMemory m, uint addr)
    {
        LastCall = addr;
        Sdk.LibEtc.MaybeCatchUpVBlank();
        if (BiosKernel.TryDispatch(c, m, addr)) return;
        if (!_funcMap.TryGetValue(addr, out var fn))
        {
            Diagnostics.GuestFault.Note(((ulong)c.RA << 32) | addr,
                () => $"unmapped call: 0x{addr:X8} RA=0x{c.RA:X8} SP=0x{c.SP:X8} A0=0x{c.A0:X8}\n{Environment.StackTrace}");
            return;
        }
        bool skip = CallPre != null && !CallPre(addr, c, m);
        if (!skip)
            fn(c, m);
        CallPost?.Invoke(addr, c, m);
        HealGeomClobberedRegs(c, m);
    }

    /// <summary>
    /// Geom stubs save real GP/SP on scratchpad then reuse those regs as temps.
    /// A recompiler <c>return</c> instead of <c>jr</c> into a clip jump-table
    /// leaves GP as an AND mask and SP as a small index (often 0) — the next
    /// prologue then writes RA to SP+0x14 = 0xFFFFFFFC.
    /// Only heal when SP also looks like a temp. Nested geom keeps a real stack
    /// and GP as a mask; restoring GP there hangs world clip on level entry.
    /// </summary>
    internal static void HealGeomClobberedRegs(CpuContext c, IMemory m)
    {
        // Scratchpad is 1 KB (0x1F800000–0x3FF). A spawn storm can push SP
        // past that while GP is still the geom AND-mask (crash dump 0x1F8009E0).
        bool spLooksTemp = c.SP < 0x8000u
                           || (c.SP >= 0x1F800000u && c.SP < 0x1F801000u)
                           || c.SP is 0x02000000u or 0xFFFFFFDFu;
        if (!spLooksTemp) return;

        if (c.GP is 0x00FFFFFFu or 0x0000FFFFu)
            c.GP = RecompOne.Runtime.Host.GameRegion.Gp;

        uint saved = m.ReadU32(0x1F800034u);
        if (saved >= 0x80000000u && saved < 0x80800000u)
            c.SP = saved;
    }

    static Action<CpuContext, IMemory> MapFn(Action<CpuContext, IMemory> fn) =>
        FunctionWrapper != null ? FunctionWrapper(fn) : fn;

    /// <summary>Re-copy active overlay functions through <see cref="FunctionWrapper"/>.</summary>
    public static void RefreshFunctionMap() => Rebuild();

    static void Rebuild()
    {
        _funcMap.Clear();
        lock (_active)
        {
            foreach (var name in _active)
                foreach (var (addr, fn) in _registry[name].Functions)
                    _funcMap[addr] = MapFn(fn);
        }
    }
}
