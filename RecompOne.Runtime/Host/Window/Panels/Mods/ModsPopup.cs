using System.Numerics;
using ImGuiNET;
using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Cdrom;
using RecompOne.Runtime.Host.Window;
using RecompOne.Runtime.Modding.Store;
using RecompOne.Runtime.Modding.StoreFront;

namespace RecompOne.Runtime.Modding;

/// <summary>
/// In-game Mods window (Dev Menu → Mods). Crash-style card (classic chrome when CrashMenuStyle is off).
/// 3.0 (#131): Installed tab (enable/disable, source, update badge) and Store tab (same flow as the
/// launchers). Plain ImGui widgets, so keyboard nav works; C# mods/hooks apply on the next game start.
/// </summary>
internal sealed class ModsPopup : IPanel
{
    public string Name => "Mods";
    public bool IsOpen { get; set; }

    enum Mode { List, Details, Notice, ConfirmRemove }

    int _tab;
    // Installed
    IReadOnlyList<ModInfo>? _discovered;
    DateTime _discoveredAt;
    // Store
    Task<StoreResult<IReadOnlyList<StoreItem>>>? _load;
    IReadOnlyList<StoreItem>? _items;
    string? _listError;
    string _search = "";
    int _category;
    IReadOnlyList<string> _categories = StoreUi.CategoryKeys;
    Mode _mode = Mode.List;
    StoreItem? _selected;
    StoreJob? _job;
    bool _jobSeen = true;
    string? _message;
    bool _messageIsError;
    string? _offerEnableId;
    // "How to use": text of an installed mod (over the list), and of the store details page.
    Dictionary<string, string> _readmes = [];
    (string Name, string Text)? _howTo;
    bool _howToFocus;
    readonly ModTextPanel _howToView = new();
    (StoreItem Item, long Tick, string? Text) _details;

    static readonly Vector4 Ok = new(0.49f, 1f, 0.6f, 1f);
    static readonly Vector4 Danger = new(1f, 0.23f, 0.23f, 1f);

    public void Draw()
    {
        var vp = ImGui.GetMainViewport();
        float ui = Math.Clamp(ImGui.GetIO().FontGlobalScale, 1f, 2.5f);
        ImGui.SetNextWindowSize(new Vector2(640, 460) * ui, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(vp.GetCenter(), ImGuiCond.FirstUseEver, new Vector2(0.5f, 0.5f));

        using var chrome = CrashUi.Card(ui, new Vector2(10 * ui, 8 * ui), 0.96f);
        bool open = IsOpen;
        if (!ImGui.Begin(Name, ref open,
                ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings))
        {
            IsOpen = open;
            ImGui.End();
            return;
        }

        PollJob();
        bool storeOn = ModStore.StoreEnabled;
        if (storeOn)
        {
            int was = _tab;
            _tab = CrashUi.Tabs("mods-tabs", ["Installed", "Store"], _tab, ui);
            if (_tab == 1 && (was != 1 || (_items == null && _load == null))) StartLoad(false);
            ImGui.Spacing();
        }
        else
        {
            _tab = 0;
        }

        if (_tab == 0) DrawInstalled(ui, storeOn);
        else DrawStore(ui);

        IsOpen = open;
        ImGui.End();
    }

    // ImGui's own TextColored/TextDisabled read their text as a printf format. Mod names and
    // store texts come from third parties, so a '%' in them must stay plain text.
    static void TextColored(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    static void TextDisabled(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    // ---- Installed ----

    void DrawInstalled(float ui, bool storeOn)
    {
        if (_howTo is { } open)
        {
            if (ImGui.Button("< Installed")) _howTo = null;
            ImGui.SameLine();
            TextColored(CrashUi.Wumpa, open.Name.ToUpperInvariant());
            if (_howToFocus) ImGui.SetNextWindowFocus();   // arrows and pad scroll at once
            _howToFocus = false;
            if (ImGui.BeginChild("##how-to", Vector2.Zero)) _howToView.Draw(open.Text, ui);
            ImGui.EndChild();
            return;
        }

        var loaded = ModLoader.LoadedMods;
        ImGui.TextUnformatted($"{loaded.Count} mod(s) loaded");
        ImGui.SameLine();
        TextDisabled($"· {TextureReplacements.Count} tex · {DiscOverlay.RemapCount} disc");

        if (ImGui.Button("Reload assets"))
        {
            ModLoader.ReloadAssets();
            _discovered = null;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Re-read mod.json + PNG/disc packs without restarting.\nC# hooks are not recompiled.");

        if (ModLoader.LastAssetReloadUtc is { } when)
        {
            ImGui.SameLine();
            var local = when.ToLocalTime().ToString("HH:mm:ss");
            TextDisabled($"last reload {local} ({ModLoader.LastAssetReloadTextureCount} tex, {ModLoader.LastAssetReloadDiscCount} disc)");
        }

        if (AssetHotReload.IsWatching)
        {
            ImGui.SameLine();
            TextDisabled("· watching");
        }

        CrashUi.Divider(ui);
        ImGui.PushTextWrapPos(0f);
        TextDisabled("Turning a mod on or off is saved at once. " + StoreUi.RestartNote);
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        // Folder scan at most once a second while the window is open.
        if (_discovered == null || (DateTime.UtcNow - _discoveredAt).TotalSeconds > 1)
        {
            try { _discovered = ModLoader.DiscoverInfos(); }
            catch { _discovered = []; }
            _readmes = _discovered.Select(m => (m.SourcePath, Text: ModDetails.Read(m.SourcePath)))
                .Where(m => m.Text != null).ToDictionary(m => m.SourcePath, m => m.Text!);
            _discoveredAt = DateTime.UtcNow;
        }
        var mods = _discovered;
        if (mods.Count == 0)
        {
            TextDisabled(storeOn ? "No mods found. Get one from the Store tab." : "No mods found in the mods folder.");
            return;
        }

        if (!ImGui.BeginTable("##mods-table", 4,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable,
                new Vector2(0, ImGui.GetContentRegionAvail().Y)))
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, 34 * ui);
        ImGui.TableSetupColumn("Mod");
        ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthFixed, 74 * ui);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 120 * ui);
        ImGui.TableHeadersRow();

        var loadedIds = new HashSet<string>(loaded.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            ImGui.PushID(mod.Id);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var blocked = StoreUi.BlockedReason(mod.Id);
            bool on = StoreUi.IsEnabled(mod.Id);
            ImGui.BeginDisabled(blocked != null);
            if (ImGui.Checkbox("##on", ref on))
                StoreUi.SetEnabled(mod.Id, on);
            ImGui.EndDisabled();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrWhiteSpace(mod.Version) ? mod.Name : $"{mod.Name}  v{mod.Version}");
            if (!string.IsNullOrWhiteSpace(mod.Author))
            {
                ImGui.SameLine();
                TextDisabled("— " + mod.Author);
            }
            if (_readmes.TryGetValue(mod.SourcePath, out var readme))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(ModText.Title)) (_howTo, _howToFocus) = ((mod.Name, readme), true);
            }
            ImGui.TableNextColumn();
            TextDisabled(StoreUi.SourceLabel(StoreUi.SourceOf(mod.Id, mod.Author)));
            ImGui.TableNextColumn();
            if (storeOn && StoreUi.HasUpdate(mod.Id))
            {
                if (ImGui.SmallButton("Update"))
                {
                    _tab = 1;
                    if (StoreUi.Find(mod.Id) is { } item) OpenDetails(item);
                }
            }
            else if (blocked != null)
            {
                TextColored(CrashUi.WumpaHot, "withdrawn");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(StoreUi.BlockedNote(blocked).Replace("%", "%%"));
            }
            else if (on != loadedIds.Contains(mod.Id))
            {
                TextDisabled("after restart");
            }
            else if (on)
            {
                TextDisabled("loaded");
            }
            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    // ---- Store ----

    void StartLoad(bool refresh)
    {
        if (_load is { IsCompleted: false }) return;
        _load = ModStore.ListAsync(refresh, CancellationToken.None);
    }

    void PollLoad()
    {
        if (_load is not { IsCompleted: true } t) return;
        _load = null;
        StoreResult<IReadOnlyList<StoreItem>> r;
        try { r = t.Result; }
        catch (Exception ex) { r = new(null, ex.Message); }
        if (r.Error != null || r.Value == null)
        {
            _listError = r.Error ?? "The store did not answer.";
            return;
        }
        _listError = null;
        _items = r.Value;
        StoreUi.Remember(_items);
        var keep = _categories.ElementAtOrDefault(_category) ?? "all";
        _categories = StoreUi.Categories(_items);
        _category = Math.Max(0, _categories.ToList().IndexOf(keep));
        if (_selected != null)
            _selected = _items.FirstOrDefault(i => i.Entry.Id == _selected.Entry.Id) ?? _selected;
    }

    void PollJob()
    {
        if (_job is not { Done: true } job || _jobSeen) return;
        _jobSeen = true;
        if (job.Succeeded)
        {
            // Updates keep their enabled state; a fresh install asks first (never auto-enable).
            if (!job.IsUpdate && !StoreUi.IsEnabled(job.Id)) _offerEnableId = job.Id;
            _message = job.IsUpdate ? "Updated. " + StoreUi.RestartNote : null;
            _messageIsError = false;
        }
        else
        {
            _message = job.Error ?? "Install failed.";
            _messageIsError = true;
        }
        _discovered = null;
        StartLoad(false);
    }

    void DrawStore(float ui)
    {
        PollLoad();
        switch (_mode)
        {
            case Mode.List:
                DrawStoreList(ui);
                break;
            default:
                DrawDetails(ui);
                break;
        }
    }

    void DrawStoreList(float ui)
    {
        ImGui.SetNextItemWidth(Math.Max(120 * ui, ImGui.GetContentRegionAvail().X - 300 * ui));
        ImGui.InputTextWithHint("##search", "Search mods", ref _search, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(170 * ui);
        if (ImGui.BeginCombo("##cat", StoreUi.CategoryTitle(_categories.ElementAtOrDefault(_category) ?? "all")))
        {
            for (int i = 0; i < _categories.Count; i++)
                if (ImGui.Selectable(StoreUi.CategoryTitle(_categories[i]), i == _category))
                    _category = i;
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        bool loading = _load is { IsCompleted: false };
        ImGui.BeginDisabled(loading);
        if (ImGui.Button("Refresh")) StartLoad(true);
        ImGui.EndDisabled();
        ImGui.Spacing();

        if (_items == null)
        {
            if (_listError != null)
            {
                ImGui.PushTextWrapPos(0f);
                TextColored(Danger, "You are offline or the store is unreachable.");
                TextDisabled(_listError);
                ImGui.PopTextWrapPos();
                if (ImGui.Button("Try again")) StartLoad(true);
            }
            else
            {
                TextDisabled("Loading the store…");
            }
            return;
        }
        if (_listError != null) TextColored(Danger, "Showing the last list: " + _listError);

        var shown = StoreUi.Filter(_items, _search, _categories.ElementAtOrDefault(_category));
        if (!ImGui.BeginChild("##store-list", Vector2.Zero)) { ImGui.EndChild(); return; }
        if (shown.Count == 0)
            TextDisabled(_items.Count == 0 ? "The store has no mods yet." : "No mods match the search.");
        foreach (var item in shown)
        {
            var e = item.Entry;
            ImGui.PushID(e.Id);
            var tags = new List<string>();
            if (StoreUi.RunsCode(e)) tags.Add("RUNS CODE");
            if (_job is { Done: false } j && j.Id == e.Id) tags.Add("DOWNLOADING");
            else if (StoreUi.StateLabel(item) is { Length: > 0 } st) tags.Add(st.ToUpperInvariant());
            if (ImGui.Selectable($"{e.Name}##row", false, ImGuiSelectableFlags.None, new Vector2(0, 0)))
                OpenDetails(item);
            if (tags.Count > 0)
            {
                ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - ImGui.CalcTextSize(string.Join("  ", tags)).X));
                TextColored(CrashUi.WumpaHot, string.Join("  ", tags));
            }
            ImGui.Indent(10 * ui);
            TextDisabled($"{e.Author} · v{e.Version} · {StoreUi.FormatSize(e.SizeBytes)} · {StoreUi.CategoryTitle(e.Category)}");
            ImGui.Unindent(10 * ui);
            ImGui.Spacing();
            ImGui.PopID();
        }
        ImGui.EndChild();
    }

    void OpenDetails(StoreItem item)
    {
        _selected = item;
        _mode = Mode.Details;
        _message = null;
        _offerEnableId = null;
    }

    void DrawDetails(float ui)
    {
        if (_selected == null)
        {
            _mode = Mode.List;
            return;
        }
        var item = _selected;
        var e = item.Entry;
        if (!ImGui.BeginChild("##store-details", Vector2.Zero)) { ImGui.EndChild(); return; }
        ImGui.PushTextWrapPos(0f);

        if (_mode == Mode.Notice)
        {
            TextColored(CrashUi.Wumpa, StoreUi.NoticeTitle.ToUpperInvariant());
            ImGui.Spacing();
            ImGui.TextUnformatted(StoreUi.NoticeText);
            ImGui.Spacing();
            if (ImGui.Button("I understand, install"))
            {
                StoreUi.AcceptNotice();
                _mode = Mode.Details;
                BeginJob(item);
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) _mode = Mode.Details;
            ImGui.PopTextWrapPos();
            ImGui.EndChild();
            return;
        }

        if (ImGui.Button("< Store")) _mode = Mode.List;
        ImGui.Spacing();
        TextColored(CrashUi.Wumpa, e.Name.ToUpperInvariant());
        TextDisabled($"by {e.Author} · v{e.Version} · {StoreUi.FormatSize(e.SizeBytes)} · {StoreUi.CategoryTitle(e.Category)} · {StoreUi.KindLabel(e)}");
        if (StoreUi.StateLabel(item) is { Length: > 0 } st) TextColored(CrashUi.WumpaHot, st);
        ImGui.Spacing();
        if (StoreUi.BlockedNote(item) is { } blockedNote) TextColored(CrashUi.WumpaHot, blockedNote);
        ImGui.TextUnformatted(e.Description);
        ImGui.Spacing();
        TextDisabled(StoreUi.NeedsLabel(e));
        if (e.Dependencies.Length > 0) TextDisabled($"Also installs: {string.Join(", ", e.Dependencies)}");
        if (item.InstalledVersion is { Length: > 0 } iv && iv != e.Version) TextDisabled($"Installed: v{iv}");
        if (StoreUi.RunsCode(e)) TextColored(CrashUi.WumpaHot, StoreUi.RunsCodeNote);
        CrashUi.Divider(ui);

        var running = _job is { Done: false } j && j.Id == e.Id;
        var busyOther = _job is { Done: false } && !running;
        if (_mode == Mode.ConfirmRemove)
        {
            ImGui.TextUnformatted($"Remove {e.Name}? This deletes its folder in mods/.");
            if (ImGui.Button("Remove")) Uninstall(item);
            ImGui.SameLine();
            if (ImGui.Button("Keep")) _mode = Mode.Details;
        }
        else if (running)
        {
            var job = _job!;
            ImGui.ProgressBar((float)job.Progress, new Vector2(Math.Min(360 * ui, ImGui.GetContentRegionAvail().X), 0),
                $"{job.Verb} {job.Progress * 100:0}%");
            if (ImGui.Button("Cancel")) job.Cancel();
        }
        else
        {
            ImGui.BeginDisabled(busyOther);
            switch (item.State)
            {
                case InstallState.NotInstalled:
                    if (ImGui.Button("Install")) RequestInstall(item);
                    ImGui.SameLine();
                    break;
                case InstallState.UpdateAvailable:
                    if (ImGui.Button($"Update to {e.Version}")) RequestInstall(item);
                    ImGui.SameLine();
                    break;
                case InstallState.Incompatible:
                    TextDisabled($"This mod needs launcher {e.MinLauncher} or newer, or another platform.");
                    break;
            }
            ImGui.EndDisabled();
            if (item.State is InstallState.Installed or InstallState.UpdateAvailable)
            {
                var on = StoreUi.IsEnabled(e.Id);
                if (_offerEnableId != e.Id && item.BlockedReason == null)
                {
                    if (ImGui.Button(on ? "Disable" : "Enable"))
                    {
                        StoreUi.SetEnabled(e.Id, !on);
                        _message = (on ? "Disabled. " : "Enabled. ") + StoreUi.RestartNote;
                        _messageIsError = false;
                    }
                    ImGui.SameLine();
                }
                ImGui.BeginDisabled(busyOther);
                if (ImGui.Button("Uninstall")) _mode = Mode.ConfirmRemove;
                ImGui.EndDisabled();
            }
            else
            {
                ImGui.NewLine();
            }
            if (busyOther) TextDisabled($"{_job!.Verb} {_job.Name}… one download at a time.");
        }

        if (_offerEnableId == e.Id && !running)
        {
            ImGui.Spacing();
            TextColored(Ok, "Installed. Turn it on now?");
            if (ImGui.Button("Enable now"))
            {
                StoreUi.SetEnabled(e.Id, true);
                _offerEnableId = null;
                _message = "Enabled. " + StoreUi.RestartNote;
                _messageIsError = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Not now"))
            {
                _offerEnableId = null;
                _message = "Installed, not enabled. Turn it on later from Installed.";
                _messageIsError = false;
            }
            TextDisabled(StoreUi.RestartNote);
        }

        if (_message != null)
        {
            ImGui.Spacing();
            TextColored(_messageIsError ? Danger : Ok, _message);
        }
        ImGui.PopTextWrapPos();
        // Looked up again once a second at most: it may read the file of the installed mod.
        if (!ReferenceEquals(_details.Item, item) || Environment.TickCount64 - _details.Tick > 1000)
            _details = (item, Environment.TickCount64, StoreUi.Details(item));
        if (_mode == Mode.Details && _details.Text is { } howTo)
        {
            ImGui.Spacing();
            ImGui.Spacing();
            _howToView.Draw(howTo, ui);
        }
        ImGui.EndChild();
    }

    void RequestInstall(StoreItem item)
    {
        if (_job is { Done: false }) return;
        if (!StoreUi.NoticeAccepted)
        {
            _mode = Mode.Notice;
            return;
        }
        BeginJob(item);
    }

    void BeginJob(StoreItem item)
    {
        _message = null;
        _offerEnableId = null;
        _jobSeen = false;
        _job = StoreUi.Start(item);
    }

    void Uninstall(StoreItem item)
    {
        var r = ModStore.Uninstall(item.Entry.Id);
        _mode = Mode.Details;
        _offerEnableId = null;
        if (r.Error == null && r.Value)
        {
            if (StoreUi.IsEnabled(item.Entry.Id)) StoreUi.SetEnabled(item.Entry.Id, false);
            _message = "Removed.";
            _messageIsError = false;
            _discovered = null;
            StartLoad(false);
        }
        else
        {
            _message = r.Error ?? "Could not remove the mod.";
            _messageIsError = true;
        }
    }
}
