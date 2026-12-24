using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.ModTools;

/// <summary>
/// <c>validate-index</c> and <c>submit-entry</c>: the checks behind the store's GitHub workflows.
/// Index text, issue text and zips are untrusted: zips are only unpacked with the installer's own
/// <see cref="SafeZip"/> and read as data. Mod code is never compiled or run here.
/// </summary>
static partial class StoreValidator
{
    const int MaxName = 64, MaxDescription = 500, MaxChangelog = 2000;
    static readonly string[] Categories = ["gameplay", "textures", "audio", "qol", "tools"];
    static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Self-test only: accept http://localhost links.</summary>
    internal static bool AllowLoopback;

    [GeneratedRegex(@"^[0-9]{1,9}(\.[0-9]{1,9}){0,3}(-[0-9A-Za-z.-]{1,32})?$")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceNameRegex();

    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9-]+)/([A-Za-z0-9._-]+)/releases/download/[^/?#\s]+/[^/?#\s]+\.zip$",
        RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseRegex();

    /// <summary>C# calls worth a look in review. A hit is not an accusation, no hit is not a clearance.</summary>
    [GeneratedRegex(@"\b(Process\.Start|ProcessStartInfo|HttpClient|WebClient|TcpClient|UdpClient|Socket|DllImport|LibraryImport|NativeLibrary|Assembly\.Load\w*|FromBase64String|Registry(Key)?|File\.Delete|Directory\.Delete|Environment\.GetFolderPath)\b")]
    private static partial Regex LookAtRegex();

    static readonly JsonSerializerOptions _strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    static readonly JsonSerializerOptions _write = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static readonly JsonSerializerOptions _modJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    static readonly Lazy<HttpClient> _http = new(() =>
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("CrashBandicoot-ModTools");
        return c;
    });

    /// <summary>Result lines. Everything is cleaned so the text can go into a fenced comment.</summary>
    internal sealed class Report
    {
        readonly List<string> _lines = [];
        public int Errors { get; private set; }
        public int Checks { get; private set; }
        public bool Ok => Errors == 0;

        public void Error(string s) { Errors++; Add("ERROR  " + s); }
        /// <summary>Not wrong, but a person should look before merging.</summary>
        public void Look(string s) { Checks++; Add("CHECK  " + s); }
        public void Info(string s) => Add("ok     " + s);

        void Add(string s)
        {
            if (_lines.Count < 200) _lines.Add(Clean(s, 300));
            else if (_lines.Count == 200) _lines.Add("...    more lines left out");
        }

        public override string ToString() =>
            string.Join('\n', _lines) + $"\n{Errors} error(s), {Checks} thing(s) to check by hand\n";
    }

    static string Clean(string s, int max)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var c in s)
        {
            if (sb.Length >= max) { sb.Append("..."); break; }
            sb.Append(char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' '
                : c is '`' ? '\'' : c is '~' ? '-' : c);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ validate-index

    public static int ValidateIndex(CliArgs cli)
    {
        var rep = new Report();
        var basePath = Opt(cli, "base");
        CheckAsync(File.ReadAllText(cli.Require("index")), basePath == null ? null : File.ReadAllText(basePath),
            cli.Has("offline"), rep).GetAwaiter().GetResult();
        return Finish(cli, rep);
    }

    static int Finish(CliArgs cli, Report rep)
    {
        Console.Write(rep.ToString());
        if (Opt(cli, "report") is { } path) File.WriteAllText(path, rep.ToString());
        return rep.Ok ? 0 : 1;
    }

    static string? Opt(CliArgs cli, string name) =>
        cli.Get(name) is { Length: > 0 } v && v != "true" ? v : null;

    static StoreIndexFile? Read(string json, string what, Report rep)
    {
        if (Encoding.UTF8.GetByteCount(json) > StoreIndex.MaxIndexBytes) { rep.Error($"{what} is too large"); return null; }
        try
        {
            var f = JsonSerializer.Deserialize<StoreIndexFile>(json, _strict);
            if (f == null) { rep.Error($"{what} is empty"); return null; }
            if (f.SchemaVersion != StoreIndexFile.CurrentSchema)
            {
                rep.Error($"{what}: schemaVersion must be {StoreIndexFile.CurrentSchema}");
                return null;
            }
            f.Mods ??= [];
            f.Blocked ??= [];
            return f;
        }
        catch (JsonException ex) { rep.Error($"{what} is not valid: {ex.Message}"); return null; }
    }

    internal static async Task CheckAsync(string json, string? baseJson, bool offline, Report rep)
    {
        var file = Read(json, "store index", rep);
        if (file == null) return;
        var old = baseJson == null ? null : Read(baseJson, "base index", rep);
        if (!rep.Ok) return;

        CheckStructure(file, rep);
        if (old != null) CompareWithBase(old, file, rep);
        if (!rep.Ok || offline) return;

        var known = (old?.Mods ?? []).SelectMany(m => (m.Versions ?? []).SelectMany(v => (v.Downloads ?? [])
            .Select(d => Key(m.Id, v, d)))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int fresh = 0;
        foreach (var m in file.Mods)
        {
            var shown = StoreIndex.Newest(m);
            bool sameDetails = old?.Mods.FirstOrDefault(o => string.Equals(o?.Id, m.Id, StringComparison.OrdinalIgnoreCase)) is { } o
                && (o.Details ?? "") == (m.Details ?? "") && StoreIndex.Newest(o)?.Version == shown?.Version;
            foreach (var v in m.Versions)
                foreach (var d in v.Downloads)
                {
                    bool details = v == shown && d == v.Downloads[0];
                    if (known.Contains(Key(m.Id, v, d)) && !(details && !sameDetails)) continue;
                    fresh++;
                    await CheckDownloadAsync(m, v, d, details, rep).ConfigureAwait(false);
                }
        }
        rep.Info($"{file.Mods.Count} mod(s) listed, {fresh} new download(s) checked, {file.Blocked.Count} withdrawn");
    }

    static string Key(string id, StoreIndexVersion v, StoreIndexDownload d) =>
        $"{id}|{v.Version}|{d.Url}|{d.Sha256}|{d.Size}|{string.Join(',', v.Dependencies ?? [])}";

    static bool GoodUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.UserInfo.Length == 0
        && (u.Scheme == Uri.UriSchemeHttps || (AllowLoopback && u.IsLoopback));

    static bool GoodVersion(string? v) => v != null && VersionRegex().IsMatch(v);

    static void CheckText(string where, string field, string? text, int max, bool required, bool lines, Report rep)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (required) rep.Error($"{where}: {field} is missing");
            return;
        }
        if (text.Length > max) rep.Error($"{where}: {field} is longer than {max} characters");
        if (text.Any(c => (char.IsControl(c) && !(lines && c is '\n' or '\r'))
                          || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format && c != '\u200D'))
            rep.Error($"{where}: {field} has control or invisible characters");
    }

    static void CheckStructure(StoreIndexFile file, Report rep)
    {
        var ids = new Dictionary<string, StoreIndexMod>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in file.Mods)
        {
            if (m == null) { rep.Error("an entry in mods is null"); continue; }
            if (!StoreIndex.IsValidId(m.Id) || DeviceNameRegex().IsMatch(m.Id)) { rep.Error($"invalid id '{m.Id}'"); continue; }
            var w = m.Id;
            if (!ids.TryAdd(m.Id, m)) { rep.Error($"{w}: id is listed twice"); continue; }
            if (!m.NoGameData) rep.Error($"{w}: \"noGameData\": true is missing");
            CheckText(w, "name", m.Name, MaxName, true, false, rep);
            CheckText(w, "author", m.Author, MaxName, true, false, rep);
            CheckText(w, "description", m.Description, MaxDescription, false, true, rep);
            if (m.Details != null)
            {
                if (ModDetails.Problem(m.Details) is { } problem) rep.Error($"{w}: details {problem}");
                else if (ModDetails.IsStarter(m.Details)) rep.Error($"{w}: details is still the example text of a new mod");
                else if (m.Details.Length == 0 || ModDetails.Normalize(m.Details) != m.Details)
                    rep.Error($"{w}: details must not be empty or start or end with blank lines, or have tabs");
            }
            if (m.Kind is not ("" or "code" or "assets")) rep.Error($"{w}: kind must be code or assets");
            if (!string.IsNullOrEmpty(m.Category) && !Categories.Contains(m.Category))
                rep.Look($"{w}: new category '{m.Category}'");
            foreach (var u in new[] { m.Homepage, m.IconUrl }.Concat(m.Screenshots ?? []))
                if (u != null && !GoodUrl(u)) rep.Error($"{w}: not an https link: {u}");

            if (m.Versions is not { Count: > 0 }) { rep.Error($"{w}: no versions"); m.Versions = []; continue; }
            var seen = new List<string>();
            foreach (var v in m.Versions)
            {
                if (v == null || !GoodVersion(v.Version)) { rep.Error($"{w}: invalid version '{v?.Version}'"); continue; }
                var wv = $"{w} {v.Version}";
                if (seen.Any(x => StoreVersion.Compare(x, v.Version) == 0)) rep.Error($"{wv}: version is listed twice");
                seen.Add(v.Version);
                if (!string.IsNullOrEmpty(v.MinLauncher) && !GoodVersion(v.MinLauncher))
                    rep.Error($"{wv}: invalid minLauncher '{v.MinLauncher}'");
                CheckText(wv, "changelog", v.Changelog, MaxChangelog, false, true, rep);
                if (v.Downloads is not { Count: > 0 }) { rep.Error($"{wv}: no downloads"); v.Downloads = []; continue; }
                foreach (var d in v.Downloads)
                {
                    if (d == null) { rep.Error($"{wv}: a download is null"); continue; }
                    if (!GoodUrl(d.Url)) rep.Error($"{wv}: not an https link: {d.Url}");
                    if (!StoreIndex.IsValidSha(d.Sha256)) rep.Error($"{wv}: sha256 must be 64 hex characters");
                    if (d.Size <= 0 || d.Size > StoreIndex.MaxDownloadBytes) rep.Error($"{wv}: size must be 1 byte to 1 GiB");
                    foreach (var p in d.Platforms ?? [])
                        if (!StoreIndex.KnownPlatforms.Contains(p)) rep.Error($"{wv}: unknown platform '{p}'");
                }
            }
        }

        foreach (var b in file.Blocked)
        {
            if (b == null || !StoreIndex.IsValidId(b.Id)) { rep.Error($"blocked: invalid id '{b?.Id}'"); continue; }
            CheckText($"blocked {b.Id}", "reason", b.Reason, 300, true, false, rep);
            foreach (var s in b.Sha256 ?? [])
                if (!StoreIndex.IsValidSha(s)) rep.Error($"blocked {b.Id}: sha256 must be 64 hex characters");
        }

        foreach (var m in ids.Values)
            foreach (var v in m.Versions.Where(v => v != null))
                foreach (var dep in v.Dependencies ?? [])
                {
                    if (string.Equals(dep, m.Id, StringComparison.OrdinalIgnoreCase))
                        rep.Error($"{m.Id} {v.Version}: depends on itself");
                    else if (!ids.ContainsKey(dep ?? ""))
                        rep.Error($"{m.Id} {v.Version}: needs '{dep}', which is not in the store");
                    else if (StoreIndex.BlockReason(file.Blocked, dep!, null) != null)
                        rep.Error($"{m.Id} {v.Version}: needs '{dep}', which is withdrawn");
                }
        CheckLoops(ids, rep);
    }

    static void CheckLoops(Dictionary<string, StoreIndexMod> ids, Report rep)
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 1 = open, 2 = done
        bool Visit(string id, int depth)
        {
            if (!ids.TryGetValue(id, out var m) || state.GetValueOrDefault(id) == 2) return false;
            if (state.GetValueOrDefault(id) == 1 || depth > 64) return true;
            state[id] = 1;
            bool loop = m.Versions.Where(v => v != null).SelectMany(v => v.Dependencies ?? [])
                .Any(d => d != null && Visit(d, depth + 1));
            state[id] = 2;
            return loop;
        }
        foreach (var id in ids.Keys)
            if (Visit(id, 0)) rep.Error($"{id}: dependency loop");
    }

    /// <summary>GitHub account of a github.com link, else the host name.</summary>
    static string Owner(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "";
        var first = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? $"github.com/{first}" : u.Host;
    }

    /// <summary>GitHub account that holds the release, or null for a link elsewhere.</summary>
    static string? Account(string url) => ReleaseRegex().Match(url ?? "") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>
    /// The author of a new mod is the GitHub account that holds its release, and the id starts with that
    /// account: nobody can publish under another name or take an id someone else could get.
    /// </summary>
    internal static void CheckIdentity(string id, string? author, string account, string where, Report rep)
    {
        if (!string.Equals(author, account, StringComparison.OrdinalIgnoreCase))
            rep.Error($"{where}: the author is '{author}', but the release is on the GitHub account '{account}'. Put \"author\": \"{account}\" in mod.json");
        var prefix = ModScaffold.IdPrefix(account);
        if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || id.Length == prefix.Length)
            rep.Error($"{where}: the id of a new mod must start with '{prefix}', for example '{ModScaffold.StoreId(account, id)}'");
    }

    static void CompareWithBase(StoreIndexFile old, StoreIndexFile now, Report rep)
    {
        foreach (var o in old.Mods.Where(o => o?.Versions != null))
        {
            var n = now.Mods.FirstOrDefault(m => string.Equals(m?.Id, o.Id, StringComparison.OrdinalIgnoreCase));
            if (n == null) { rep.Look($"{o.Id}: removed from the store"); continue; }
            if (n.Id != o.Id) rep.Error($"{o.Id}: id must not change (now '{n.Id}')");
            if (n.Author != o.Author) rep.Look($"{o.Id}: author changes from '{o.Author}' to '{n.Author}'");

            var owners = o.Versions.SelectMany(v => v.Downloads ?? []).Select(d => Owner(d.Url))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var ov in o.Versions)
            {
                var nv = n.Versions.FirstOrDefault(v => v != null && StoreVersion.Compare(v.Version, ov.Version) == 0);
                if (nv == null) { rep.Look($"{o.Id} {ov.Version}: version removed"); continue; }
                static string Files(StoreIndexVersion v) => string.Join('\n', (v.Downloads ?? [])
                    .Select(d => $"{d.Sha256}|{d.Size}|{string.Join(',', d.Platforms ?? [])}").Order());
                if (!string.Equals(Files(ov), Files(nv), StringComparison.OrdinalIgnoreCase))
                    rep.Error($"{o.Id} {ov.Version}: a released version must not change; add a new version instead");
            }
            foreach (var nv in n.Versions.Where(v => v != null))
            {
                foreach (var d in (nv.Downloads ?? []).Where(d => d != null && !owners.Contains(Owner(d.Url))))
                    rep.Error($"{o.Id} {nv.Version}: download is on {Owner(d.Url)}, earlier versions are on {string.Join(", ", owners)}");
                bool added = o.Versions.All(v => StoreVersion.Compare(v.Version, nv.Version) != 0);
                if (added && o.Versions.Any(v => StoreVersion.Compare(v.Version, nv.Version) > 0))
                    rep.Look($"{o.Id} {nv.Version}: new version is lower than one already listed");
            }
        }
        foreach (var m in now.Mods.Where(m => m?.Versions != null && !old.Mods.Any(o => string.Equals(o?.Id, m.Id, StringComparison.OrdinalIgnoreCase))))
        {
            var accounts = m.Versions.Where(v => v != null).SelectMany(v => v.Downloads ?? []).Where(d => d != null)
                .Select(d => Account(d.Url)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (accounts.Count > 1) rep.Error($"{m.Id}: the downloads are on different accounts");
            else if (accounts is [{ } account]) CheckIdentity(m.Id, m.Author, account, m.Id, rep);
            else rep.Look($"{m.Id}: not a GitHub release, so nothing proves who '{m.Author}' is");
        }
        foreach (var b in old.Blocked.Where(b => !now.Blocked.Any(x => string.Equals(x?.Id, b.Id, StringComparison.OrdinalIgnoreCase))))
            rep.Look($"{b.Id}: no longer withdrawn");
    }

    // ------------------------------------------------------------------ downloads

    static async Task CheckDownloadAsync(StoreIndexMod m, StoreIndexVersion v, StoreIndexDownload d, bool details, Report rep)
    {
        var w = $"{m.Id} {v.Version}";
        await WithZipAsync(d.Url, w, rep, (zip, dir, sha, size) =>
        {
            if (size != d.Size) rep.Error($"{w}: file is {size} bytes, the entry says {d.Size}");
            if (!string.Equals(sha, d.Sha256, StringComparison.OrdinalIgnoreCase))
                rep.Error($"{w}: file has sha256 {sha}, the entry says {d.Sha256}");
            if (!rep.Ok) return;
            var info = Inspect(zip, dir, w, rep, out bool hasCode);
            if (info == null) return;
            if (info.Id != m.Id) rep.Error($"{w}: mod.json id is '{info.Id}'");
            if (info.Version != v.Version) rep.Error($"{w}: mod.json version is '{info.Version}'");
            if (!string.Equals(info.Author, m.Author, StringComparison.OrdinalIgnoreCase))
                rep.Error($"{w}: mod.json author is '{info.Author}', the entry says '{m.Author}'");
            if (hasCode && m.Kind == "assets") rep.Error($"{w}: has C# files, so kind must be code");
            if (!hasCode && m.Kind != "assets") rep.Look($"{w}: kind is code but there are no C# files");
            var a = (info.Dependencies ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!a.SetEquals(v.Dependencies ?? []))
                rep.Error($"{w}: dependencies differ from mod.json ({string.Join(", ", a)})");
            if (details && (ModDetails.Read(dir) ?? "") != (m.Details ?? ""))
                rep.Error($"{w}: details must be the {ModDetails.FileName} of the newest version (index-entry prints it)");
        }).ConfigureAwait(false);
    }

    /// <summary>Download to a temp folder, hash, hand over, clean up. The size cap also covers unknown sizes.</summary>
    static async Task WithZipAsync(string url, string what, Report rep, Action<string, string, string, long> use)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cbr-validate-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var zip = Path.Combine(tmp, "mod.zip");
            using var cts = new CancellationTokenSource(DownloadTimeout);
            using var resp = await _http.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { rep.Error($"{what}: download failed, HTTP {(int)resp.StatusCode}"); return; }
            if (!GoodUrl(resp.RequestMessage?.RequestUri?.ToString())) { rep.Error($"{what}: redirected to a link that is not https"); return; }
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var dst = File.Create(zip))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                {
                    size += n;
                    if (size > StoreIndex.MaxDownloadBytes) { rep.Error($"{what}: file is larger than 1 GiB"); return; }
                    hash.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                }
            }
            use(zip, Path.Combine(tmp, "x"), Convert.ToHexStringLower(hash.GetHashAndReset()), size);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            rep.Error($"{what}: download failed, {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    /// <summary>Installer checks plus a summary of the content for the reviewer. Reads only.</summary>
    static ModInfo? Inspect(string zip, string dir, string what, Report rep, out bool hasCode)
    {
        hasCode = false;
        var err = SafeZip.ExtractMod(zip, dir);
        if (err != null) { rep.Error($"{what}: {err}"); return null; }
        ModInfo? info;
        try { info = JsonSerializer.Deserialize<ModInfo>(File.ReadAllText(Path.Combine(dir, "mod.json")), _modJson); }
        catch (JsonException ex) { rep.Error($"{what}: mod.json is not valid JSON: {ex.Message}"); return null; }
        if (info == null) { rep.Error($"{what}: mod.json is empty"); return null; }

        var types = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int looks = 0;
        var head = new byte[2048];
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
            var ext = Path.GetExtension(f).ToLowerInvariant();
            types[ext] = types.GetValueOrDefault(ext) + 1;
            int n;
            long len;
            using (var fs = File.OpenRead(f)) { n = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false); len = fs.Length; }
            if (GameDataRules.CheckContent(head.AsSpan(0, n), len) is { } gd) rep.Error($"{what}: {rel} {gd}");
            if (ext is ".dll" or ".exe" or ".so" or ".dylib" or ".zip" or ".7z" or ".rar" or ".gz")
                rep.Look($"{what}: {rel} cannot be read in review");
            if (ext != ".cs") continue;
            hasCode = true;
            int line = 0;
            foreach (var text in File.ReadLines(f))
            {
                line++;
                if (LookAtRegex().Match(text) is { Success: true } hit && ++looks <= 20)
                    rep.Look($"{what}: {rel}:{line} uses {hit.Value}");
            }
        }
        if (looks > 20) rep.Look($"{what}: {looks - 20} more such lines");
        int images = types.Where(t => t.Key is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp").Sum(t => t.Value);
        int sounds = types.Where(t => t.Key is ".wav" or ".ogg" or ".mp3" or ".flac" or ".vag").Sum(t => t.Value);
        if (images + sounds > 0)
            rep.Look($"{what}: {images} image(s) and {sounds} sound(s); look that they are the author's own work");
        if (ModDetails.Read(dir) is { } readme)
        {
            rep.Info($"{what}: {ModDetails.FileName}, {readme.Length} characters, shown as \"{ModText.Title}\"");
            if (ModDetails.HasStarterLines(readme)) rep.Look($"{what}: {ModDetails.FileName} still has example lines");
            foreach (var link in ModText.Links(ModText.Parse(readme)).Take(20))
                rep.Look($"{what}: {ModDetails.FileName} links to {link}");
        }
        rep.Info($"{what}: {string.Join(", ", types.Select(t => $"{t.Value} {(t.Key.Length == 0 ? "(no type)" : t.Key)}"))}");
        return info;
    }

    // ------------------------------------------------------------------ submit-entry

    /// <summary>
    /// Turn a "Submit a mod" issue form into an updated index. Writes the index and
    /// <c>title.txt</c> only when every check passes.
    /// </summary>
    public static int SubmitEntry(CliArgs cli)
    {
        var rep = new Report();
        var indexPath = cli.Require("index");
        var baseJson = File.ReadAllText(indexPath);
        var (json, title) = SubmitAsync(File.ReadAllText(cli.Require("body")), Opt(cli, "issue-author") ?? "", baseJson, rep)
            .GetAwaiter().GetResult();
        if (rep.Ok && json != null)
        {
            File.WriteAllText(cli.Require("out"), json);
            if (Opt(cli, "title") is { } t) File.WriteAllText(t, title + "\n");
        }
        return Finish(cli, rep);
    }

    /// <summary>Fields of a rendered issue form: "### Label", blank line, value. First one wins.</summary>
    internal static Dictionary<string, string> ParseForm(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        var value = new StringBuilder();
        void Flush()
        {
            var v = value.ToString().Trim();
            if (key != null) map.TryAdd(key, v == "_No response_" ? "" : v);
            value.Clear();
        }
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("### ", StringComparison.Ordinal)) { Flush(); key = raw[4..].Trim(); }
            else value.Append(raw).Append('\n');
        }
        Flush();
        return map;
    }

    internal static async Task<(string? Json, string Title)> SubmitAsync(string body, string issueAuthor, string baseJson, Report rep)
    {
        var file = Read(baseJson, "store index", rep);
        if (file == null) return (null, "");
        var form = ParseForm(body);
        string F(string k) => form.GetValueOrDefault(k, "");

        var url = F("Zip download link");
        var release = ReleaseRegex().Match(url);
        if (!release.Success && !(AllowLoopback && GoodUrl(url)))
        {
            rep.Error("Zip download link must be the .zip of a GitHub release: https://github.com/<you>/<repo>/releases/download/<tag>/<file>.zip");
            return (null, "");
        }
        if (!F("No game data").Contains("[x]", StringComparison.OrdinalIgnoreCase))
            rep.Error("The \"No game data\" box is not ticked.");
        var owner = release.Success ? release.Groups[1].Value : "";
        if (owner.Length > 0 && !owner.Equals(issueAuthor, StringComparison.OrdinalIgnoreCase))
        {
            rep.Error($"The issue is from '{issueAuthor}', but the zip is on the GitHub account '{owner}'. Send the form from the account that holds the release.");
            return (null, "");
        }
        var platforms = F("Platforms").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant()).Where(p => p != "all platforms").Distinct().ToArray();
        if (platforms.Length == StoreIndex.KnownPlatforms.Length) platforms = [];

        StoreIndexVersion? version = null;
        ModInfo? info = null;
        string? readme = null;
        bool code = false;
        await WithZipAsync(url, "zip", rep, (zip, dir, sha, size) =>
        {
            info = Inspect(zip, dir, "zip", rep, out code);
            readme = ModDetails.Read(dir);
            if (readme != null && ModDetails.Problem(readme) is { } problem)
                rep.Error($"{ModDetails.FileName} {problem}. Change it and pack the mod again");
            version = new StoreIndexVersion
            {
                Version = info?.Version ?? "",
                MinLauncher = F("Oldest launcher version") is { Length: > 0 } min ? min : "3.0",
                Dependencies = info?.Dependencies ?? [],
                Changelog = F("What is new in this version"),
                Downloads = [new StoreIndexDownload { Platforms = platforms, Url = url, Sha256 = sha, Size = size }],
            };
        }).ConfigureAwait(false);
        if (!rep.Ok || info == null || version == null) return (null, "");

        static string? Link(string s) => s.Length == 0 ? null : s;
        var mod = file.Mods.FirstOrDefault(m => string.Equals(m.Id, info.Id, StringComparison.OrdinalIgnoreCase));
        bool isNew = mod == null;
        if (mod == null)
        {
            mod = new StoreIndexMod { Id = info.Id, Author = info.Author ?? "", NoGameData = true };
            file.Mods.Add(mod);
            file.Mods.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));
        }
        else if (mod.Versions.Any(v => StoreVersion.Compare(v.Version, version.Version) == 0))
        {
            rep.Error($"{info.Id} {version.Version} is already in the store; raise the version in mod.json and make a new release");
            return (null, "");
        }
        else if (!string.Equals(info.Author, mod.Author, StringComparison.OrdinalIgnoreCase))
            rep.Error($"mod.json says the author is '{info.Author}', but {mod.Id} is by '{mod.Author}'. Keep the author of the earlier versions.");
        mod.Name = string.IsNullOrWhiteSpace(info.Name) ? info.Id : info.Name;
        if (F("Description") is { Length: > 0 } desc) mod.Description = desc;
        if (F("Category") is { Length: > 0 } cat) mod.Category = cat.ToLowerInvariant();
        mod.Kind = code || mod.Kind == "code" ? "code" : "assets";
        mod.Homepage = Link(F("Mod page")) ?? mod.Homepage ?? (release.Success ? $"https://github.com/{owner}/{release.Groups[2].Value}" : null);
        mod.IconUrl = Link(F("Icon")) ?? mod.IconUrl;
        mod.Versions.Insert(0, version);
        // Always the text of the newest version, also when it no longer has one.
        if (StoreIndex.Newest(mod) == version) mod.Details = readme;

        // The result goes through the same checks as a hand-made pull request.
        var json = JsonSerializer.Serialize(file, _write) + "\n";
        var check = new Report();
        await CheckAsync(json, baseJson, offline: true, check).ConfigureAwait(false);
        foreach (var line in check.ToString().Split('\n'))
        {
            if (line.StartsWith("ERROR  ", StringComparison.Ordinal)) rep.Error(line[7..]);
            else if (line.StartsWith("CHECK  ", StringComparison.Ordinal)) rep.Look(line[7..]);
        }
        if (!rep.Ok) return (null, "");
        rep.Info($"{(isNew ? "new mod" : "new version")}: {mod.Id} {version.Version} by {mod.Author}, {mod.Kind}, {version.Downloads[0].Size} bytes");
        return (json, $"Store: {(isNew ? "add" : "update")} {mod.Id} {version.Version}");
    }
}
