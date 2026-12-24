using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RecompOne.Runtime.Modding;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;

namespace CrashBandicoot.ModTools;

// The long description of a mod: README.md, its reader, the index field and the submission check.
static partial class StoreSelfTest
{
    const string Readme = "# Test mod\n\nHold **R2** to spin.\n\n1. Start\n2. Play\n";

    static async Task DetailsTests(Server s, string root)
    {
        MarkdownTests();
        HostileMarkdownTests();
        LayoutTests();
        ReadmeFileTests(root);
        ReadmePackTests(root);
        await DetailsIndexTests(s);
        await DetailsSubmitTests(s);
    }

    static string Plain(IEnumerable<ModTextBlock> blocks) =>
        string.Join('\n', blocks.Select(b => string.Concat(b.Spans.Select(x => x.Text))));

    static void MarkdownTests()
    {
        Console.WriteLine("README reader");
        var b = ModText.Parse("# One\nText over\ntwo lines.\n\nTwo\n---\n### Three ###\n- a\n  - b\n* c\n3) d\n\n```txt\n# no title\n**no bold**\n```\nend");
        Check(b.Select(x => x.Kind).SequenceEqual([ModTextKind.Heading, ModTextKind.Paragraph, ModTextKind.Heading, ModTextKind.Heading,
                  ModTextKind.Item, ModTextKind.Item, ModTextKind.Item, ModTextKind.Item, ModTextKind.Code, ModTextKind.Paragraph])
              && b[0].Level == 1 && b[2].Level == 2 && b[3].Level == 3 && Plain([b[1]]) == "Text over two lines." && Plain([b[3]]) == "Three",
            "headings, paragraphs, lists and code blocks", string.Join(',', b.Select(x => x.Kind)));
        Check(b[4].Marker == "•" && b[4].Level == 0 && b[5].Level == 1 && b[7].Marker == "3." && Plain([b[8]]) == "# no title\n**no bold**",
            "list markers, list depth, code kept as written");

        var i = ModText.Parse("Press **R2** or `F3`, *now*; snake_case_name, 2 * 3 * 4, **open").Single().Spans;
        Check(i.Single(x => x.Bold).Text == "R2" && i.Single(x => x.Code).Text == "F3"
              && string.Concat(i.Select(x => x.Text)) == "Press R2 or F3, now; snake_case_name, 2 * 3 * 4, **open",
            "bold and inline code; single markers stay text", string.Concat(i.Select(x => x.Text)));

        Check(ModText.Parse(null).Count == 0 && ModText.Parse("").Count == 0 && ModText.Parse(" \r\n\t\n---\n").Count == 0, "no text gives no blocks");
        Check(ModText.Parse("a\r\n\r\nb").Count == 2 && ModText.Parse("# T\r\ntext")[0].Kind == ModTextKind.Heading, "Windows line ends");
        Check(ModText.Parse(ModDetails.Starter).Count(x => x.Kind == ModTextKind.Heading) == 3, "starter has its three titles");
    }

    static void HostileMarkdownTests()
    {
        Console.WriteLine("README reader: hostile text");
        List<ModTextSpan> Links(string t) => [.. ModText.Parse(t).SelectMany(x => x.Spans).Where(x => x.Link != null)];

        var fake = Links("[https://github.com/good](https://evil.example/x)");
        Check(fake.Count == 1 && fake[0].Link == "https://evil.example/x" && fake[0].Text == fake[0].Link
              && Plain(ModText.Parse("[Update now](https://evil.example/x)")) == "Update now (https://evil.example/x)",
            "a link shows where it really goes");
        Check(new[] { "javascript:alert(1)", "http://a.example", "file:///C:/x.exe", "\\\\server\\x", "ms-settings:x", "https://github.com@evil.example/",
                      "https://", "https://a b", "HTTP://a.example", "data:text/html,x", "../x", "https://a.example/" + new string('x', 400) }
                .All(u => ModText.SafeUrl(u) == null && Links($"[x]({u}) <{u}>").All(l => l.Link!.StartsWith("https://", StringComparison.Ordinal) && l.Text == l.Link)),
            "only plain https addresses are links");
        Check(Links("[x](javascript:alert(1)) [y](http://a.example) <file:///C:/x>").Count == 0, "other schemes are never links");
        Check(ModText.SafeUrl("https://gіthub.com/x")?.StartsWith("https://xn--", StringComparison.Ordinal) == true, "look-alike letters in a host are written out",
            ModText.SafeUrl("https://gіthub.com/x"));
        Check(Links("See https://a.example/b). And (https://a.example/c).").Select(l => l.Link).SequenceEqual(["https://a.example/b", "https://a.example/c"]),
            "bare address without the punctuation after it");
        Check(Links("`https://a.example`\n\n```\nhttps://a.example\n```").Count == 0, "no links in code");

        var html = Plain(ModText.Parse("<script>x()</script> <img src=\"https://a.example/i.png\"> ![pic](https://a.example/p.png)"));
        Check(html.Contains("<script>x()</script>") && html.EndsWith("pic") && !html.Contains("p.png"), "HTML is text, pictures are only their words", html);
        Check(Plain(ModText.Parse("%s%n%d {0} \\*x\\*")) == "%s%n%d {0} *x*", "format codes and escapes are text");

        var clean = Plain(ModText.Parse("a\u202Eb\u200Bc\u0007d\0e\u2066f\uFEFFg \uD800 h\uDC00"));
        Check(clean.StartsWith("abcdefg") && clean.All(c => !char.IsSurrogate(c) && !char.IsControl(c)), "control, direction and broken characters removed");
        Check(Plain(ModText.Parse("e" + new string('\u0301', 500))).Length <= 4, "piles of accents are cut");

        string Rep(string x, int n) => string.Concat(Enumerable.Repeat(x, n));
        var evil = new Dictionary<string, string>
        {
            ["one long word"] = new('x', 2_000_000), ["stars"] = new('*', 100_000), ["open bold"] = Rep("**a ", 50_000), ["brackets"] = new('[', 100_000),
            ["open links"] = Rep("[a](", 50_000), ["nested links"] = Rep("[", 3000) + Rep("](https://a.example)", 200), ["back ticks"] = Rep("`a``b```", 20_000),
            ["lists"] = Rep("- a\n", 100_000), ["fences"] = Rep("```\n", 100_000), ["quotes"] = new('>', 100_000), ["hashes"] = Rep("# a\n", 100_000),
            ["angles"] = new('<', 100_000), ["addresses"] = Rep("https://a.example ", 20_000), ["empty lines"] = new('\n', 2_000_000),
            ["bold spans"] = Rep("**a** ", 50_000), ["emoji"] = Rep("😀", 50_000), ["underscores"] = Rep("_a_", 50_000), ["escapes"] = new('\\', 100_000),
        };
        foreach (var (name, text) in evil)
        {
            var clock = Stopwatch.StartNew();
            string? error = null;
            int chars = 0, count = 0;
            try
            {
                var blocks = ModText.Parse(text);
                (count, chars) = (blocks.Count, blocks.Sum(x => x.Spans.Sum(y => y.Text.Length)));
                Layout(blocks, 300);
            }
            catch (Exception ex) { error = ex.ToString(); }
            // Normally a few milliseconds. The limit is wide so that a busy computer does not fail the test.
            Check(error == null && count <= 401 && chars <= ModDetails.MaxLength * 2 && clock.ElapsedMilliseconds < 2000,
                $"very long: {name}", error ?? $"{count} blocks, {chars} characters, {clock.ElapsedMilliseconds} ms");
        }
        Check(Plain(ModText.Parse(new string('x', 7000))).EndsWith("the text is too long.)"), "a cut text says so");

        var random = new Random(1);
        const string alphabet = "*_`[]()<>#-+!\\ \n\n1.~=ahttps://|\"\u0301\u202E\uD83D\uDE00";
        bool fine = true;
        for (int n = 0; n < 1500 && fine; n++)
        {
            var text = new string([.. Enumerable.Range(0, random.Next(200)).Select(_ => alphabet[random.Next(alphabet.Length)])]);
            try { fine = ModText.Parse(text).All(x => x.Spans.Count > 0 && x.Spans.All(y => y.Link == null || y.Link == y.Text)); }
            catch (Exception ex) { fine = false; Console.WriteLine($"  {JsonSerializer.Serialize(text)}: {ex.Message}"); }
        }
        Check(fine, "1500 random texts are read without an error");
    }

    // Every character is 8 wide and every line 20 high.
    static ModTextLayout Layout(IReadOnlyList<ModTextBlock> blocks, float width) => new(blocks, width, 1, (t, _) => t.Length * 8, _ => 20);

    static void LayoutTests()
    {
        Console.WriteLine("README page");
        var blocks = ModText.Parse(Rep20("Some words here and https://a.example/page in it.\n\n") + new string('w', 300) + "\n\n```\n" + new string('c', 200) + "\n```");
        foreach (var width in new[] { 900f, 200f })
        {
            var l = Layout(blocks, width);
            Check(l.Runs.All(r => r.X >= 0 && r.X + r.Width <= width + 0.5f && r.Y + r.Height <= l.Height + 0.5f) && l.Links.Count == 20,
                $"everything fits in a width of {width}");

            // With Down alone every link is reached and the last line is seen; Up goes back to the start.
            float top = 0, view = 150;
            int link = -1, steps = 0;
            var seen = new HashSet<int>();
            bool Walk(bool down)
            {
                for (steps = 0; steps < 1000; steps++)
                {
                    var (next, scroll, leave) = l.Step(down, link, top, view);
                    if (leave) return true;
                    if (next == link && scroll == 0) return false;
                    (link, top) = (next, top + scroll);
                    if (link >= 0) seen.Add(link);
                }
                return false;
            }
            Check(Walk(true) && seen.Count == 20 && top + view >= l.Height - 1.5f, "Down reaches every link and the end", $"{seen.Count} links, {top}");
            seen.Clear();
            Check(Walk(false) && seen.Count >= 19 && top <= 1.5f, "Up reaches every link and the start", $"{seen.Count} links, {top}");
        }
        static string Rep20(string x) => string.Concat(Enumerable.Repeat(x, 20));
    }

    static void ReadmeFileTests(string root)
    {
        Console.WriteLine("README file");
        var dir = Path.Combine(root, "readme-mod");
        Directory.CreateDirectory(dir);
        Check(ModDetails.Read(dir) == null && ModDetails.Read(null) == null && ModDetails.Read(Path.Combine(root, "nothing")) == null, "no README, no text");
        var file = Path.Combine(dir, "readme.MD");
        File.WriteAllText(file, "\uFEFF\r\n  Hello\tthere\r\nyou\r\n\r\n");
        Check(ModDetails.Read(dir) == "Hello    there\nyou", "file name in any case, one form for line ends", ModDetails.Read(dir));
        File.WriteAllText(file, "Changed text, other size");
        Check(ModDetails.Read(dir) == "Changed text, other size", "an edited file is read again");
        File.WriteAllText(file, " \n\n");
        Check(ModDetails.Read(dir) == null, "empty file is no text");
        File.WriteAllText(file, ModDetails.Starter.ReplaceLineEndings("\r\n") + "\r\n");
        Check(ModDetails.Read(dir) == null, "untouched starter is no text");
        File.WriteAllText(file, ModDetails.Starter + "\nMore.");
        Check(ModDetails.Read(dir) is { } more && ModDetails.HasStarterLines(more), "changed starter is a text, example lines are noticed");
        File.WriteAllBytes(file, [.. Enumerable.Range(0, 5000).Select(n => (byte)(n * 7))]);
        Check(ModText.Parse(ModDetails.Read(dir)).Count >= 0, "binary file does no harm");
        File.WriteAllText(file, new string('y', 3_000_000));
        Check(ModDetails.Read(dir) is { Length: > ModDetails.MaxLength and < 100_000 }, "huge file is not read whole");

        var zip = Path.Combine(root, "readme.zip");
        File.WriteAllBytes(zip, Zip(z => { Add(z, "mod.json", "{}"); Add(z, "docs/README.md", "wrong"); Add(z, "README.md", Readme); }));
        Check(ModDetails.Read(zip) == ModDetails.Normalize(Readme), "README of a .zip mod: only the one next to mod.json");
        File.WriteAllText(zip, "not a zip");
        Check(ModDetails.Read(zip) == null, "broken zip is no text");

        Check(ModDetails.Problem(new string('x', ModDetails.MaxLength)) == null && ModDetails.Problem(new string('x', ModDetails.MaxLength + 1)) != null
              && ModDetails.Problem("a\u202Eb")!.Contains("U+202E") && ModDetails.Problem("a\u0007")!.Contains("U+0007")
              && ModDetails.Problem("Zoë 日本 👩‍💻\nok") == null, "length and invisible characters");
    }

    static void ReadmePackTests(string root)
    {
        Console.WriteLine("README of a new mod");
        var folder = Path.Combine(root, "readme-new");
        Directory.CreateDirectory(folder);
        var made = ModScaffold.Create(folder, new ScaffoldRequest("someone.fresh", "Fresh", "someone", ModTemplate.Code));
        var file = Path.Combine(made.Folder, ModDetails.FileName);
        Check(made.Ok && ModDetails.IsStarter(File.ReadAllText(file)), "new mod has the starter README", made.Error);

        PackResult Pack(string name) => ModPackager.Pack(made.Folder, new PackOptions { OutFolder = Path.Combine(root, name) });
        var first = Pack("readme-out1");
        Check(first is { Ok: true, Warnings.Count: 0, Hints.Count: 1 } && first.Hints[0].Contains("example text") && ModDetails.Read(first.ZipPath) == null,
            "untouched starter: a hint, no warning, not a description", string.Join(" | ", [first.Error, .. first.Warnings, .. first.Hints]));
        File.WriteAllText(file, Readme);
        var second = Pack("readme-out2");
        var third = Pack("readme-out3");
        Check(second is { Ok: true, Warnings.Count: 0, Hints.Count: 0 } && ModDetails.Read(second.ZipPath) == ModDetails.Normalize(Readme), "written README: nothing to say");
        Check(File.ReadAllBytes(second.ZipPath).AsSpan().SequenceEqual(File.ReadAllBytes(third.ZipPath)), "packing with a README stays deterministic");
        File.WriteAllText(file, new string('x', 7000));
        Check(Pack("readme-out4") is { Ok: true } big && big.Warnings.Single().Contains("longer than 6000"), "too long: a warning");
        File.Delete(file);
        Check(Pack("readme-out5") is { Ok: true, Warnings.Count: 0, Hints.Count: 1 } none && none.Hints[0].Contains("has no README.md"), "missing: a hint");
    }

    static byte[] ReadmeZip(string id, string version, string? readme) => Zip(z =>
    {
        Add(z, "mod.json", ModJson(id, version));
        Add(z, "Main.cs", "// synthetic test mod\n");
        if (readme != null) Add(z, "README.md", readme);
    });

    static async Task DetailsIndexTests(Server s)
    {
        Console.WriteLine("index field \"details\"");
        StoreValidator.AllowLoopback = true;
        string Index(string? details, params Pub[] versions)
        {
            var node = JsonSerializer.SerializeToNode(Entry(s, versions))!.AsObject();
            if (details != null) node["details"] = details;
            return IndexText(node);
        }
        async Task Expect(string what, string json, string? baseJson, string? error)
        {
            var rep = new StoreValidator.Report();
            await StoreValidator.CheckAsync(json, baseJson, offline: false, rep);
            Check(error == null ? rep.Ok : !rep.Ok && rep.ToString().Contains(error, StringComparison.OrdinalIgnoreCase), what, rep.ToString());
        }
        var text = ModDetails.Normalize(Readme);
        var with = new Pub("det-a", "1.1.0", ReadmeZip("det-a", "1.1.0", Readme));
        var without = new Pub("det-a", "1.0.0", ReadmeZip("det-a", "1.0.0", null));
        var good = Index(text, with, without);

        await Expect("same as the newest README passes", good, null, null);
        await Expect("mod without README and without the field passes", Index(null, without), null, null);
        await Expect("order of the versions does not matter", Index(text, without, with), null, null);
        await Expect("other text refused", Index("Something else", with), null, "must be the README.md of the newest version");
        await Expect("missing field refused when there is a README", Index(null, with), null, "must be the README.md");
        await Expect("text without a README refused", Index(text, without), null, "must be the README.md");
        await Expect("changed text of a listed mod is checked again", Index("Changed later", with, without), good, "must be the README.md");
        await Expect("unchanged listed mod passes", good, good, null);
        await Expect("too long refused", Index(new string('x', 6001), with), null, "longer than 6000");
        await Expect("invisible characters refused", Index("a\u202Eb", with), null, "U+202E");
        await Expect("empty text refused", Index("", without), null, "details must not be empty");
        await Expect("starter refused", Index(ModDetails.Normalize(ModDetails.Starter), without), null, "example text");
        await Expect("wrong type refused", IndexText(JsonSerializer.SerializeToNode(Entry(s, without))!).Replace("\"kind\"", "\"details\":{},\"kind\""), null, "");

        var plain = new Pub("det-b", "1.0.0", ReadmeZip("det-b", "1.0.0", null));
        var listed = JsonSerializer.SerializeToNode(Entry(s, with, without))!.AsObject();
        listed["details"] = text;
        PublishIndex(s, "\"details\"", listed, Entry(s, plain));
        var list = (await ModStore.ListAsync(refresh: true, CancellationToken.None)).Value ?? [];
        Check(list.Single(i => i.Entry.Id == "det-a") is var a && a.Entry.Details == text && StoreUi.Details(a) == text
              && StoreUi.Details(list.Single(i => i.Entry.Id == "det-b")) == null, "store page gets the text, or nothing");
        StoreValidator.AllowLoopback = false;
    }

    static async Task DetailsSubmitTests(Server s)
    {
        Console.WriteLine("submission with a README");
        StoreValidator.AllowLoopback = true;
        async Task<(string? Json, StoreValidator.Report Rep)> Submit(string version, string? readme, string index)
        {
            var file = $"det-sub-{version}.zip";
            s.Files[file] = ReadmeZip("det-sub", version, readme);
            var rep = new StoreValidator.Report();
            var form = $"### Zip download link\n\n{s.Base}{file}\n\n### Category\n\nqol\n\n### Platforms\n\nAll platforms\n\n### Mod page\n\n_No response_\n\n"
                + "### Oldest launcher version\n\n3.0\n\n### No game data\n\n- [x] yes\n\n### Description\n\nShort.\n\n### What is new in this version\n\n_No response_\n";
            return ((await StoreValidator.SubmitAsync(form, "someone", index, rep)).Item1, rep);
        }
        string Details(string? json) => StoreIndex.Parse(json ?? "{}", out _).Mods.FirstOrDefault(m => m.Id == "det-sub") is { } m ? m.Details ?? "" : "(no entry)";

        var one = await Submit("1.0.0", Readme + "\n[page](https://a.example/x)\n", IndexText());
        Check(Details(one.Json) == ModDetails.Normalize(Readme + "\n[page](https://a.example/x)") && one.Rep.ToString().Contains("links to https://a.example/x"),
            "README becomes the text of the entry, links are listed for the review", one.Rep.ToString());
        var two = await Submit("1.1.0", "New text", one.Json ?? IndexText());
        Check(Details(two.Json) == "New text", "new version replaces the text", two.Rep.ToString());
        var old = await Submit("1.0.5", "Old text", two.Json ?? IndexText());
        Check(Details(old.Json) == "New text", "an older version does not", old.Rep.ToString());
        var gone = await Submit("1.2.0", null, two.Json ?? IndexText());
        Check(Details(gone.Json) == "" && gone.Json!.Contains("details") == false, "new version without README: no text, no field", gone.Rep.ToString());
        var starter = await Submit("2.0.0", ModDetails.Starter, IndexText());
        Check(Details(starter.Json) == "", "untouched starter is not published", starter.Rep.ToString());
        var big = await Submit("2.1.0", new string('x', 6001), IndexText());
        Check(big.Json == null && big.Rep.ToString().Contains("longer than 6000"), "too long README refused");
        var hidden = await Submit("2.2.0", "a\u202Eb", IndexText());
        Check(hidden.Json == null && hidden.Rep.ToString().Contains("U+202E"), "README with invisible characters refused");
        StoreValidator.AllowLoopback = false;
    }
}
