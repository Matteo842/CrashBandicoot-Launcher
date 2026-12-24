namespace RecompOne.Runtime.Modding;

/// <summary>Where a line of <see cref="ModHud"/> goes. Lines of one place are stacked.</summary>
public enum HudSpot
{
    /// <summary>Top centre, large: a message that comes and goes.</summary>
    Top,

    /// <summary>Top right, smaller: a value that stays on screen.</summary>
    TopRight,
}

public enum HudColor { Normal, Good, Muted }

/// <summary>
/// Text on the game picture for mods, on every system (desktop overlay, Android view).
/// <code>
/// ModHud.Show("my-mod.timer", "1:23.45", HudSpot.TopRight);
/// ModHud.Show("my-mod.note", "NEW RECORD", HudSpot.Top, HudColor.Good, seconds: 3);
/// ModHud.Hide("my-mod.timer");
/// </code>
/// Showing the same key again replaces its text; calling it every frame is fine. Any thread.
/// </summary>
public static class ModHud
{
    const int MaxLines = 16, MaxLength = 48;

    public sealed record Line(string Key, string Text, HudSpot Spot, HudColor Color)
    {
        internal long Until { get; init; } = long.MaxValue;
    }

    static readonly object _gate = new();
    static readonly List<Line> _lines = [];
    static Line[] _shown = [];

    /// <param name="key">Name of this line; start it with the mod's id.</param>
    /// <param name="seconds">Goes away by itself after this time; 0 = stays until <see cref="Hide"/>.</param>
    public static void Show(string key, string text, HudSpot spot = HudSpot.TopRight,
        HudColor color = HudColor.Normal, double seconds = 0)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Hide(key);
            return;
        }
        text = text.ReplaceLineEndings(" ");
        if (text.Length > MaxLength) text = text[..MaxLength];
        long until = seconds > 0 ? Environment.TickCount64 + (long)(Math.Min(seconds, 3600) * 1000) : long.MaxValue;
        var line = new Line(key, text, spot, color) { Until = until };
        lock (_gate)
        {
            int i = _lines.FindIndex(l => l.Key == key);
            if (i >= 0 && _lines[i] == line) return;
            if (i >= 0) _lines[i] = line;
            else if (_lines.Count < MaxLines) _lines.Add(line);
            else return;
            _shown = [.. _lines];
        }
    }

    public static void Hide(string key)
    {
        lock (_gate)
            if (_lines.RemoveAll(l => l.Key == key) > 0) _shown = [.. _lines];
    }

    /// <summary>For the hosts that draw it. The same array comes back until something changes.</summary>
    public static IReadOnlyList<Line> Lines()
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (_lines.Count > 0 && _lines.RemoveAll(l => l.Until <= now) > 0) _shown = [.. _lines];
            return _shown;
        }
    }
}
