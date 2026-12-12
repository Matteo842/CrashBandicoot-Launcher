namespace RecompOne.Runtime.Modding.Store;

/// <summary>Lenient numeric version compare: "1.10.0" &gt; "1.9", "1.0.0-beta" &lt; "1.0.0".</summary>
public static class StoreVersion
{
    public static int Compare(string? a, string? b)
    {
        Split(a, out var aNums, out var aPre);
        Split(b, out var bNums, out var bPre);
        int n = Math.Max(aNums.Length, bNums.Length);
        for (int i = 0; i < n; i++)
        {
            string x = i < aNums.Length ? aNums[i] : "0";
            string y = i < bNums.Length ? bNums[i] : "0";
            int c = ComparePart(x, y);
            if (c != 0) return c;
        }
        if (aPre.Length == 0 && bPre.Length == 0) return 0;
        if (aPre.Length == 0) return 1;   // release > prerelease
        if (bPre.Length == 0) return -1;
        var ap = aPre.Split('.');
        var bp = bPre.Split('.');
        for (int i = 0; i < Math.Max(ap.Length, bp.Length); i++)
        {
            if (i >= ap.Length) return -1;
            if (i >= bp.Length) return 1;
            int c = ComparePart(ap[i], bp[i]);
            if (c != 0) return c;
        }
        return 0;
    }

    public static bool IsValid(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return false;
        Split(v, out var nums, out _);
        return nums.Length > 0 && nums.All(p => p.Length > 0 && p.All(char.IsAsciiDigit));
    }

    static void Split(string? v, out string[] nums, out string pre)
    {
        v = (v ?? "").Trim();
        if (v.StartsWith('v') || v.StartsWith('V')) v = v[1..];
        int plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        int dash = v.IndexOf('-');
        pre = dash >= 0 ? v[(dash + 1)..] : "";
        var main = dash >= 0 ? v[..dash] : v;
        nums = main.Length == 0 ? [] : main.Split('.');
    }

    static int ComparePart(string x, string y)
    {
        bool xn = long.TryParse(x, out var xi);
        bool yn = long.TryParse(y, out var yi);
        if (xn && yn) return xi.CompareTo(yi);
        if (xn) return -1;
        if (yn) return 1;
        return string.CompareOrdinal(x, y);
    }
}
