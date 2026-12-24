using System.Numerics;
using System.Text.Json;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Host;

public static partial class FramePacing
{
    // Hand-made 16:9 fixes from the Wide Editor (tools/WideEditor), one JSON file
    // per level: extra triangles textured like a polygon of their mesh, retail
    // polygons hidden in the side bands, and automatic repairs switched off.
    // The built-in copy (WideEdits/level_NN.json, embedded) is replaced by a loose
    // WideEdits/level_NN.json next to the executable, re-read when it changes, so
    // an edit saved in the editor shows in the running game.
    sealed class NativeWideUserMesh
    {
        public readonly List<NativeWideRepair> Triangles = [];
        public readonly List<int> Hidden = [];
        public readonly HashSet<int> Removed = [];
        public readonly Dictionary<int, (int Source, int Turn)> Retexture = [];
        // Switched-off automatic repairs, by polygon (the editor's camera clean-up can switch
        // off thousands, so the lookup must not scan them all for each repair).
        public readonly Dictionary<int, List<Vector3>> HiddenRepairs = [];
    }

    static Dictionary<NativeWideSceneryKey, NativeWideUserMesh> _nativeWideUserEdits = [];
    static uint _nativeWideUserLevel = uint.MaxValue;
    static DateTime _nativeWideUserStamp;
    static long _nativeWideUserNextCheck;
    static int _nativeWideUserVersion;
    // Any triangle of this level marked for the 4:3 core (NativeWideAddUserCore).
    static bool _nativeWideUserAnyCore;
    static readonly Dictionary<(NativeWideSceneryKey, bool), (int Version, IReadOnlyList<NativeWideRepair> Source,
        IReadOnlyList<NativeWideRepair> Result)> _nativeWideUserRepairs = [];
    static readonly Dictionary<NativeWideSceneryKey, (int Version, int[]? Source, int[]? Result)> _nativeWideUserHidden = [];

    static void NativeWideUserEditsRefresh(uint level)
    {
        long now = Environment.TickCount64;
        if (level == _nativeWideUserLevel && now < _nativeWideUserNextCheck) return;
        _nativeWideUserNextCheck = now + 500;
        string path = Path.Combine(AppPaths.Root, "WideEdits", $"level_{level:D2}.json");
        DateTime stamp = default;
        try { if (File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path); }
        catch (IOException) { }
        if (level == _nativeWideUserLevel && stamp == _nativeWideUserStamp) return;
        _nativeWideUserLevel = level;
        _nativeWideUserStamp = stamp;
        string? json = null;
        try
        {
            if (stamp != default) json = File.ReadAllText(path);
            else
            {
                using var stream = typeof(FramePacing).Assembly.GetManifestResourceStream(
                    $"RecompOne.Runtime.WideEdits.level_{level:D2}.json");
                if (stream != null) json = new StreamReader(stream).ReadToEnd();
            }
        }
        catch (IOException)
        {
            // Saved by the editor this instant: read it on the next check.
            _nativeWideUserStamp = default;
            return;
        }
        var edits = new Dictionary<NativeWideSceneryKey, NativeWideUserMesh>();
        if (json != null)
        {
            try { NativeWideParseUserEdits(level, json, edits); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException
                or FormatException or IndexOutOfRangeException)
            {
                PaceLog($"native-wide user edits level={level}: unreadable ({e.Message})");
                edits.Clear();
            }
        }
        _nativeWideUserEdits = edits;
        _nativeWideUserAnyCore = edits.Values.Any(e => e.Triangles.Any(t => t.Core));
        _nativeWideUserVersion++;
        if (edits.Count > 0)
            PaceLog($"native-wide user edits level={level} meshes={edits.Count} "
                + $"triangles={edits.Values.Sum(e => e.Triangles.Count)} {(stamp != default ? path : "built-in")}");
    }

    static void NativeWideParseUserEdits(uint level, string json, Dictionary<NativeWideSceneryKey, NativeWideUserMesh> edits)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var mesh in doc.RootElement.GetProperty("meshes").EnumerateArray())
        {
            int x = mesh.GetProperty("x").GetInt32(), y = mesh.GetProperty("y").GetInt32(), z = mesh.GetProperty("z").GetInt32();
            var key = new NativeWideSceneryKey(level, (uint)x, (uint)y, (uint)z,
                mesh.GetProperty("polys").GetInt32(), mesh.GetProperty("verts").GetInt32());
            var user = new NativeWideUserMesh();
            var origin = new Vector3(x, y, z);
            if (mesh.TryGetProperty("triangles", out var triangles))
                foreach (var t in triangles.EnumerateArray())
                {
                    var v = t.GetProperty("v");
                    NativeWideClipVertex Corner(int i) => new(
                        v[i * 8].GetSingle() - origin.X, v[i * 8 + 1].GetSingle() - origin.Y, v[i * 8 + 2].GetSingle() - origin.Z,
                        v[i * 8 + 5].GetSingle(), v[i * 8 + 6].GetSingle(), v[i * 8 + 7].GetSingle(),
                        v[i * 8 + 3].GetSingle(), v[i * 8 + 4].GetSingle());
                    bool behind = t.TryGetProperty("behind", out var b) && b.GetBoolean();
                    user.Triangles.Add(new(t.GetProperty("poly").GetInt32(), Corner(0), Corner(1), Corner(2),
                        Boundary: !behind, Culled: t.TryGetProperty("culled", out var c) && c.GetBoolean(),
                        Rank: t.TryGetProperty("rank", out var r) ? r.GetSingle() : 0, Behind: behind, User: true,
                        Core: t.TryGetProperty("core", out var k) && k.GetBoolean()));
                }
            if (mesh.TryGetProperty("hidden", out var hidden))
                foreach (var h in hidden.EnumerateArray()) user.Hidden.Add(h.GetInt32());
            if (mesh.TryGetProperty("removed", out var removed))
                foreach (var r in removed.EnumerateArray()) user.Removed.Add(r.GetInt32());
            if (mesh.TryGetProperty("retexture", out var retexture))
                foreach (var r in retexture.EnumerateArray())
                    user.Retexture[r[0].GetInt32()] = (r[1].GetInt32(), r[2].GetInt32());
            if (mesh.TryGetProperty("hiddenRepairs", out var off))
                foreach (var h in off.EnumerateArray())
                {
                    var c = h.GetProperty("c");
                    int poly = h.GetProperty("poly").GetInt32();
                    if (!user.HiddenRepairs.TryGetValue(poly, out var centers)) user.HiddenRepairs[poly] = centers = [];
                    centers.Add(new Vector3(c[0].GetSingle(), c[1].GetSingle(), c[2].GetSingle()) - origin);
                }
            edits[key] = user;
        }
    }

    // While the Wide Editor is open (it leaves WideEdits/editor_open next to the
    // game) the game writes its camera ten times a second, so the editor can show
    // exactly the view on screen.
    static long _nativeWideEditorCheck, _nativeWideEditorWrite;
    static bool _nativeWideEditorOpen;

    static void NativeWideEditorCameraSync(IMemory m)
    {
        long now = Environment.TickCount64;
        string dir = Path.Combine(AppPaths.Root, "WideEdits");
        if (now >= _nativeWideEditorCheck)
        {
            _nativeWideEditorCheck = now + 1000;
            try { _nativeWideEditorOpen = NativeWideEditorIsOpen(dir); }
            catch (IOException) { _nativeWideEditorOpen = false; }
        }
        if (!_nativeWideEditorOpen || now < _nativeWideEditorWrite) return;
        _nativeWideEditorWrite = now + 100;
        NativeWideWriteCamera(m, Path.Combine(dir, "camera.json"));
    }

    /// <summary>An open editor writes its marker again every two seconds; an old one was left by a crash.</summary>
    static bool NativeWideEditorIsOpen(string dir)
    {
        string marker = Path.Combine(dir, "editor_open");
        return File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromSeconds(10);
    }

    static void NativeWideWriteCamera(IMemory m, string file)
    {
        uint zoneEntry = m.ReadU32(CamZoneAddr);
        uint zone = NativeWideGuestPointer(zoneEntry) ? m.ReadU32(zoneEntry + 4) : 0;
        var text = new System.Text.StringBuilder();
        text.Append(System.Globalization.CultureInfo.InvariantCulture,
            $"{{\"level\":{m.ReadU32(Catalogs.Catalog.LevelIdAddr)},\"zone\":{zone},");
        text.Append(System.Globalization.CultureInfo.InvariantCulture,
            $"\"cam\":[{(int)m.ReadU32(NativeWideCamTransAddr) >> 8},{(int)m.ReadU32(NativeWideCamTransAddr + 4) >> 8},"
            + $"{(int)m.ReadU32(NativeWideCamTransAddr + 8) >> 8}],\"matrix\":[");
        for (int i = 0; i < 9; i++)
            text.Append(i > 0 ? "," : "").Append((short)m.ReadU16(NativeWideMatrixAddr + (uint)i * 2));
        text.Append("]}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temp = file + ".tmp";
            File.WriteAllText(temp, text.ToString());
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// F12 held for 1.5 s (development only): opens the Wide Editor at the camera on screen. The
    /// camera goes to WideEdits/editor_goto.json; an open editor picks it up and comes
    /// to the front, otherwise the editor is started with it: the one of a mod
    /// (<see cref="WideEditorStarter"/>), or tools/WideEditor's build. Players
    /// without either have no editor, so nothing happens for them.
    /// </summary>
    public static void OpenWideEditor()
    {
        if (Runtime.Mem is not { } m) return;
        string dir = Path.Combine(AppPaths.Root, "WideEdits");
        string request = Path.Combine(dir, "editor_goto.json");
        bool open = NativeWideEditorIsOpen(dir);
        string? exe = open || WideEditorStarter != null ? null : NativeWideEditorExe();
        if (!open && exe == null && WideEditorStarter == null)
        {
            PaceLog("wide editor: tools/WideEditor build not found");
            return;
        }
        NativeWideWriteCamera(m, request);
        try
        {
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);
            if (!open && WideEditorStarter != null)
                WideEditorStarter(request);
            else if (exe != null)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    ArgumentList = { "--goto", request },
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                    UseShellExecute = false,
                });
            PaceLog($"wide editor: {(open ? "jump" : "started")} level={m.ReadU32(Catalogs.Catalog.LevelIdAddr)}");
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            PaceLog($"wide editor: {e.Message}");
        }
    }

    /// <summary>Set by a mod that holds the editor: opens it at the camera in the given file.</summary>
    public static Action<string>? WideEditorStarter { get; set; }

    static string? NativeWideEditorExe()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            foreach (var config in new[] { "Release", "Debug" })
            {
                string exe = Path.Combine(d.FullName, "tools", "WideEditor", "bin", config, "net10.0", "WideEditor.exe");
                if (File.Exists(exe)) return exe;
            }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    // Removed and retextured polygons, 4:3 core included, by rewriting the WGEO polygon
    // words while the mesh is resident (drawing only; collision lives elsewhere):
    // removed ones collapse onto their first corner, retextured ones take another
    // polygon's texture words (texinfo, page, animation) with their corners turned so
    // the texture sits the other way. The original words are kept, to restore them when
    // the edit goes away and to start again when the mesh is paged in from disc.
    sealed class NativeWidePatchState
    {
        public int Version = -1;
        public readonly Dictionary<int, (uint P0, uint P1, uint E0, uint E1)> Applied = [];
    }
    static readonly Dictionary<NativeWideSceneryKey, NativeWidePatchState> _nativeWidePatched = [];

    static (uint P0, uint P1) NativeWideCollapsed((uint P0, uint P1) p)
    {
        uint a = (p.P1 >> 20) & 0xFFFu;
        return ((p.P0 & ~(0xFFFu << 20)) | (a << 20), (p.P1 & ~(0xFFFu << 8)) | (a << 8));
    }

    static (uint P0, uint P1) NativeWideRetextured((uint P0, uint P1) p, (uint P0, uint P1) source, int turn)
    {
        uint p0 = (p.P0 & 0xFFF00000u) | (source.P0 & 0x000FFFFFu);
        uint p1 = (p.P1 & 0xFFFFFF00u) | (source.P1 & 0xFFu);
        // Corner slot k carries texture corner k: turning the corners moves the texture.
        Span<uint> v = [(p1 >> 20) & 0xFFFu, (p1 >> 8) & 0xFFFu, (p0 >> 20) & 0xFFFu];
        uint a = v[turn % 3], b = v[(turn + 1) % 3], c = v[(turn + 2) % 3];
        return ((p0 & 0x000FFFFFu) | (c << 20), (p1 & 0x000000FFu) | (a << 20) | (b << 8));
    }

    static void NativeWideApplyRemoved(IMemory m, NativeWideWorld world)
    {
        if (world.PolyCount == 0 || (_nativeWideUserEdits.Count == 0 && _nativeWidePatched.Count == 0)) return;
        var key = NativeWideUserKey(m, world);
        _nativeWideUserEdits.TryGetValue(key, out var user);
        bool any = user != null && (user.Removed.Count > 0 || user.Retexture.Count > 0);
        _nativeWidePatched.TryGetValue(key, out var state);
        if (!any && state == null) return;
        state ??= _nativeWidePatched[key] = new NativeWidePatchState();
        (uint, uint) Current(int poly)
        {
            uint address = world.Polygons + (uint)poly * 8u;
            return (m.ReadU32(address), m.ReadU32(address + 4u));
        }
        // The words a polygon had before any patch (a patched source counts unpatched).
        (uint P0, uint P1) Original(int poly)
        {
            var cur = Current(poly);
            return state.Applied.TryGetValue(poly, out var e) && cur == (e.E0, e.E1) ? (e.P0, e.P1) : cur;
        }
        if (state.Version != _nativeWideUserVersion)
        {
            state.Version = _nativeWideUserVersion;
            foreach (var (poly, e) in state.Applied.ToArray())
            {
                if (user != null && (user.Removed.Contains(poly) || user.Retexture.ContainsKey(poly))) continue;
                uint address = world.Polygons + (uint)poly * 8u;
                if (Current(poly) == (e.E0, e.E1))
                {
                    m.WriteU32(address, e.P0);
                    m.WriteU32(address + 4u, e.P1);
                }
                state.Applied.Remove(poly);
            }
        }
        if (user != null)
        {
            void Patch(int poly, Func<(uint P0, uint P1), (uint P0, uint P1)> target)
            {
                if ((uint)poly >= (uint)world.PolyCount) return;
                var cur = Current(poly);
                var original = Original(poly);
                var want = target(original);
                if (cur == want && state.Applied.ContainsKey(poly)) return;
                uint address = world.Polygons + (uint)poly * 8u;
                m.WriteU32(address, want.P0);
                m.WriteU32(address + 4u, want.P1);
                state.Applied[poly] = (original.P0, original.P1, want.P0, want.P1);
            }
            foreach (var (poly, (source, turn)) in user.Retexture)
                if (!user.Removed.Contains(poly) && (uint)source < (uint)world.PolyCount)
                {
                    var src = Original(source);
                    Patch(poly, o => NativeWideRetextured(o, src, turn));
                }
            foreach (int poly in user.Removed) Patch(poly, NativeWideCollapsed);
        }
        if (state.Applied.Count == 0) _nativeWidePatched.Remove(key);
    }

    static NativeWideSceneryKey NativeWideUserKey(IMemory m, NativeWideWorld world) =>
        new(m.ReadU32(Catalogs.Catalog.LevelIdAddr), m.ReadU32(world.Header), m.ReadU32(world.Header + 4),
            m.ReadU32(world.Header + 8), world.PolyCount, world.VertexCount);

    static IReadOnlyList<NativeWideRepair> NativeWideWithUserEdits(IMemory m, NativeWideWorld world,
        IReadOnlyList<NativeWideRepair> repairs)
    {
        if (_nativeWideUserEdits.Count == 0 || world.PolyCount == 0) return repairs;
        var key = NativeWideUserKey(m, world);
        if (!_nativeWideUserEdits.TryGetValue(key, out var user)) return repairs;
        if (_nativeWideUserRepairs.TryGetValue((key, world.Neighbor), out var cached)
            && cached.Version == _nativeWideUserVersion && ReferenceEquals(cached.Source, repairs))
            return cached.Result;
        var result = new List<NativeWideRepair>(repairs.Count + user.Triangles.Count);
        foreach (var repair in repairs)
        {
            bool off = false;
            if (user.HiddenRepairs.TryGetValue(repair.Polygon, out var centers))
            {
                var center = (Position(repair.A) + Position(repair.B) + Position(repair.C)) / 3;
                foreach (var at in centers)
                    if (Vector3.DistanceSquared(center, at) < 4) { off = true; break; }
            }
            if (!off) result.Add(repair);
        }
        foreach (var t in user.Triangles)
        {
            if ((uint)t.Polygon >= (uint)world.PolyCount) continue;
            if (!TryNativeWideMaterial(m, world, t.Polygon, 0, out _, out _, out _, out short v0, out _, out _, out _, out _))
                continue;
            // The editor keeps V inside the 128-row texture page; the mesh's page
            // word says which half of the VRAM page it was loaded into.
            int half = v0 & 0x80;
            result.Add(t with
            {
                A = t.A with { V = ((int)t.A.V & 0x7F) | half },
                B = t.B with { V = ((int)t.B.V & 0x7F) | half },
                C = t.C with { V = ((int)t.C.V & 0x7F) | half },
            });
        }
        _nativeWideUserRepairs[(key, world.Neighbor)] = (_nativeWideUserVersion, repairs, result);
        return result;
    }

    static int[]? NativeWideWithUserHidden(IMemory m, NativeWideWorld world, int[]? hidden)
    {
        if (_nativeWideUserEdits.Count == 0 || world.PolyCount == 0) return hidden;
        var key = NativeWideUserKey(m, world);
        if (!_nativeWideUserEdits.TryGetValue(key, out var user) || user.Hidden.Count == 0) return hidden;
        if (_nativeWideUserHidden.TryGetValue(key, out var cached) && cached.Version == _nativeWideUserVersion
            && ReferenceEquals(cached.Source, hidden))
            return cached.Result;
        int[] result = [.. (hidden ?? []).Concat(user.Hidden).Distinct()];
        _nativeWideUserHidden[key] = (_nativeWideUserVersion, hidden, result);
        return result;
    }
}
