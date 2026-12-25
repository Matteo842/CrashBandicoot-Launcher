using System.Diagnostics;

namespace RecompOne.Runtime.Diagnostics;

/// <summary>
/// A guest access outside every mapped area, or a call to an address with no function.
/// Either one used to end the whole process: a single bad pointer closed the game.
/// Now a bad read gives 0, a bad write is dropped and a bad call returns, like an
/// emulator without bus errors, and the first ones are written to the log. A guest stuck
/// in a loop of them still ends with the error. CRASH_STRICT=1 brings back the old stop
/// at the first one (for debugging).
/// </summary>
public static class GuestFault
{
    const int MaxLogged = 12;
    const int RunawayPerSecond = 200_000;

    static readonly bool Strict = Environment.GetEnvironmentVariable("CRASH_STRICT") == "1";
    static readonly HashSet<ulong> _logged = [];
    static readonly object _gate = new();
    static long _windowStart;
    static int _inWindow;
    static int _total;

    /// <summary>Faults since the program started.</summary>
    public static int Count => Volatile.Read(ref _total);

    /// <summary>
    /// Note one fault. <paramref name="key"/> tells faults apart in the log (address and
    /// caller). Throws when strict or when the guest does nothing else.
    /// </summary>
    internal static void Note(ulong key, Func<string> describe)
    {
        if (Strict) throw new InvalidOperationException(describe());
        bool log, runaway;
        lock (_gate)
        {
            _total++;
            long now = Stopwatch.GetTimestamp();
            if (now - _windowStart > Stopwatch.Frequency)
            {
                _windowStart = now;
                _inWindow = 0;
            }
            runaway = ++_inWindow > RunawayPerSecond;
            log = _logged.Count < MaxLogged && _logged.Add(key);
        }
        if (runaway) throw new InvalidOperationException(describe());
        if (log) Console.Error.WriteLine($"[GuestFault] {describe()} (ignored, the game goes on)");
    }
}
