using RecompOne.Runtime.Catalogs;
using System.Diagnostics;

namespace RecompOne.Runtime.Host.Diagnostics;

/// <summary>
/// Writes to the log where the game thread was when no frame has ended for
/// <see cref="FreezeSeconds"/>, and when it came back. "It froze" reports carried no
/// information before: a frozen game never reaches an exception.
/// </summary>
public static class FreezeWatch
{
    const double FreezeSeconds = 6;

    static long _beat;
    static volatile bool _suspended;
    static volatile string? _waiting;
    static Thread? _thread;

    /// <summary>A frame ended (game thread).</summary>
    public static void Beat()
    {
        Volatile.Write(ref _beat, Stopwatch.GetTimestamp());
        if (_thread != null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "freeze-watch", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>A game session starts: nothing to watch until its first frame.</summary>
    public static void SessionStart()
    {
        Volatile.Write(ref _beat, 0);
        _suspended = false;
    }

    /// <summary>The game is held on purpose (app in background) or the session ended.</summary>
    public static void Suspend() => _suspended = true;

    public static void Resume()
    {
        Volatile.Write(ref _beat, Stopwatch.GetTimestamp());
        _suspended = false;
    }

    /// <summary>What the game thread is about to block on (null = nothing), for the log line.</summary>
    public static void Waiting(string? what) => _waiting = what;

    static void Run()
    {
        long frozenBeat = 0;
        while (true)
        {
            Thread.Sleep(1000);
            long beat = Volatile.Read(ref _beat);
            if (frozenBeat != 0 && beat != frozenBeat)
            {
                Console.Error.WriteLine($"[Freeze] running again after {Seconds(beat - frozenBeat):0.0} s");
                frozenBeat = 0;
            }
            if (_suspended || beat == 0 || beat == frozenBeat) continue;
            double idle = Seconds(Stopwatch.GetTimestamp() - beat);
            if (idle < FreezeSeconds) continue;
            frozenBeat = beat;
            Console.Error.WriteLine($"[Freeze] no frame for {idle:0} s: {Describe()}");
        }
    }

    static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;

    static string Describe()
    {
        // Read without stopping the game thread: each value is only a hint.
        string text = $"last phase done {FrameTimer.LastPhase}, waiting on {_waiting ?? "nothing known"}, " +
            $"last guest call 0x{Dispatch.Dispatcher.LastCall:X8}";
        if (Runtime.Cpu is { } c)
            text += $" RA=0x{c.RA:X8} SP=0x{c.SP:X8} GP=0x{c.GP:X8}";
        if (Catalog.Levels.TryReadCurrentId(out uint level))
            text += $" level=0x{level:X}";
        return text + $" faults={RecompOne.Runtime.Diagnostics.GuestFault.Count}";
    }
}
