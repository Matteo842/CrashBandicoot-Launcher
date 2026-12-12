using System.Collections.Concurrent;
using System.Text.Json;

namespace RecompOne.Runtime.Hle;

/// <summary>
/// In-game texture dump: each newly seen texture once, as RGBA PNG plus a JSON sidecar,
/// into <see cref="HdTextures.DumpDir"/> (git-ignored, never shipped). The GPU thread
/// only decodes to RGBA and queues; PNG encoding and disk I/O run on one background thread.
/// <para>Alpha: texel 0x0000 = 0 (transparent), STP bit set = 128 (blends on
/// semi-transparent polygons), else 255.</para>
/// </summary>
internal static class HdTextureDump
{
    const int MaxPerSession = 50000;

    sealed record Job(string Name, uint[] Rgba, int W, int H, string Json);

    static readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    static readonly BlockingCollection<Job> _queue = new(new ConcurrentQueue<Job>(), 4096);
    static Thread? _worker;
    static bool _warnedDir;

    public static void Offer(string name, ReadOnlySpan<byte> texels, ReadOnlySpan<ushort> palette,
        int mode, int w, int h, ushort tpage, ushort clut, int u0, int v0)
    {
        if (_seen.Count >= MaxPerSession || !_seen.Add(name)) return;

        var rgba = new uint[w * h];
        for (int i = 0; i < rgba.Length; i++)
        {
            ushort p = mode == 2
                ? (ushort)(texels[i * 2] | (texels[i * 2 + 1] << 8))
                : palette[texels[i]];
            rgba[i] = Rgba(p);
        }

        uint lid = 0;
        try { lid = Runtime.Mem?.ReadU32(Host.GameRegion.LevelIdAddr) ?? 0; } catch { }
        string json = JsonSerializer.Serialize(new
        {
            name,
            format = mode switch { 0 => "4bit", 1 => "8bit", _ => "15bit" },
            width = w,
            height = h,
            level = $"0x{lid:X2}",
            // Where it was seen first: VRAM placement can differ next time, the name does not.
            vram = new
            {
                page = new { x = (tpage & 0xF) * 64, y = ((tpage >> 4) & 1) * 256 },
                clut = mode == 2 ? null : new { x = (clut & 0x3F) * 16, y = (clut >> 6) & 0x1FF },
                uv = new { u = u0, v = v0 },
            },
            anyPalette = name.Length > 16 ? name[..16] : null,
        }, new JsonSerializerOptions { WriteIndented = true });

        EnsureWorker();
        if (!_queue.TryAdd(new Job(name, rgba, w, h, json)))
            _seen.Remove(name); // queue full: try again next time it is drawn
    }

    static uint Rgba(ushort p)
    {
        if (p == 0) return 0;
        uint r = (uint)((p & 0x1F) * 255 / 31);
        uint g = (uint)(((p >> 5) & 0x1F) * 255 / 31);
        uint b = (uint)(((p >> 10) & 0x1F) * 255 / 31);
        uint a = (p & 0x8000) != 0 ? 128u : 255u;
        return r | (g << 8) | (b << 16) | (a << 24);
    }

    static void EnsureWorker()
    {
        if (_worker != null) return;
        _worker = new Thread(Run) { IsBackground = true, Name = "HdTextureDump", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    static void Run()
    {
        foreach (var job in _queue.GetConsumingEnumerable())
        {
            try
            {
                var dir = HdTextures.DumpDir;
                Directory.CreateDirectory(dir);
                var png = Path.Combine(dir, job.Name + ".png");
                if (File.Exists(png)) continue; // dumped by an earlier session
                var bytes = new byte[job.Rgba.Length * 4];
                Buffer.BlockCopy(job.Rgba, 0, bytes, 0, bytes.Length);
                var tmp = png + ".tmp";
                using (var fs = File.Create(tmp))
                    new StbImageWriteSharp.ImageWriter().WritePng(bytes, job.W, job.H,
                        StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, fs);
                File.Move(tmp, png, overwrite: true);
                File.WriteAllText(Path.Combine(dir, job.Name + ".json"), job.Json);
                HdTextures.NoteDumped();
            }
            catch (Exception ex)
            {
                if (_warnedDir) continue;
                _warnedDir = true;
                Console.Error.WriteLine($"[HdTextures] dump failed: {ex.Message}");
            }
        }
    }
}
