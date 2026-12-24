// Panels (Italian UI): level choice, tools, view and camera, selection actions,
// and the 2D overlay drawn over the 3D view (4:3 frame, selection, gizmo, points).
using System.Numerics;
using ImGuiNET;
using NativeFileDialogSharp;

namespace WideEditor;

sealed partial class Editor
{
    // Layout like Photoshop: menu bar and tool options on top, a narrow tool strip on the
    // left, panels on the right, status bar at the bottom. Sizes follow the screen (_ui)
    // and the text size (_text).
    float S => _ui * _text;
    float ToolWidth => 52 * S;
    float RightWidth => 380 * S;
    float StatusHeight => 30 * S;
    float OptionsHeight => 44 * S;
    float TopHeight => _menuHeight + OptionsHeight;
    float _menuHeight = 30;
    bool _showHelp;
    const ImGuiWindowFlags Fixed = ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus;

    string _pathZone = "";
    int _pathIndex, _pathPoint;
    Vector3 _rotDrag, _scaleDrag = new(100);
    Vector2 _uvShift;
    float _bright = 100, _uniformScale = 100;
    bool _confirmLeave;
    uint _brushThumb, _selThumb;
    string? _brushThumbKey, _selThumbKey;

    static uint Col(float r, float g, float b, float a = 1) => ImGui.GetColorU32(new Vector4(r, g, b, a));

    // ---- Screens ----

    void PickScreen()
    {
        var io = ImGui.GetIO();
        ImGui.SetNextWindowPos(Vector2.Zero);
        ImGui.SetNextWindowSize(io.DisplaySize);
        ImGui.Begin("##pick", Fixed | ImGuiWindowFlags.NoTitleBar);
        ImGui.SetWindowFontScale(1.6f);
        ImGui.Text(App.Title);
        ImGui.SetWindowFontScale(1);
        TextSizeButtons();
        ImGui.SameLine(0, 40 * S);
        LanguageButtons();
        ImGui.TextDisabled(Env.Repo != null
            ? T("Choose a level. Changes go to RecompOne.Runtime/WideEdits and to the built game.",
                "Scegli un livello. Le modifiche finiscono in RecompOne.Runtime/WideEdits e nel gioco compilato.")
            : T("Choose a level. Your changes are saved in the WideEdits folder next to the game.",
                "Scegli un livello. Le modifiche finiscono nella cartella WideEdits accanto al gioco."));
        ImGui.Separator();
        ImGui.Text(T($"Disc: {_discPath ?? "(none)"}", $"Disco: {_discPath ?? "(nessuno)"}"));
        ImGui.SameLine();
        if (ImGui.Button(W("Choose disc...", "Scegli disco...")))
        {
            var result = Dialog.FileOpen("cue,chd,bin");
            if (result.IsOk)
            {
                _discPath = result.Path;
                _prefs.Disc = _discPath;
                OpenDisc();
            }
        }
        if (_discError != null) ImGui.TextColored(new Vector4(1, 0.4f, 0.4f, 1), _discError);
        ImGui.Spacing();

        if (_slots.Count > 0)
        {
            ImGui.SeparatorText(T("Open from a game quick save (exact camera)",
                "Apri da un salvataggio rapido del gioco (camera esatta)"));
            foreach (var slot in _slots)
            {
                var level = _levels.FirstOrDefault(l => l.Id == slot.Level);
                string label = $"{slot.Name}  -  {level.Name ?? T($"level {slot.Level}", $"livello {slot.Level}")}###{slot.File}";
                ImGui.BeginDisabled(_disc == null || level.Name == null);
                if (ImGui.Button(label)) StartLoad(slot.Level, level.Name!, slot);
                ImGui.EndDisabled();
                ImGui.SameLine();
            }
            ImGui.NewLine();
        }

        ImGui.SeparatorText(T("Levels", "Livelli"));
        ImGui.BeginDisabled(_disc == null);
        float width = ImGui.GetContentRegionAvail().X;
        int columns = Math.Max(1, (int)(width / (290 * S)));
        ImGui.BeginChild("levels", new Vector2(0, 0));
        int col = 0;
        foreach (var (id, name, kind) in _levels)
        {
            bool edited = File.Exists(Env.EditsFile(id));
            string label = $"{id,2}  {name}{(kind == "bonus" ? "  (bonus)" : "")}{(edited ? "  *" : "")}";
            if (edited) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.2f, 0.45f, 0.25f, 1));
            if (ImGui.Button(label, new Vector2(280 * S, 44 * S))) StartLoad(id, name);
            if (edited) ImGui.PopStyleColor();
            if (++col < columns) ImGui.SameLine();
            else col = 0;
        }
        ImGui.EndChild();
        ImGui.EndDisabled();
        ImGui.End();
    }

    void LoadingScreen()
    {
        var io = ImGui.GetIO();
        ImGui.SetNextWindowPos(io.DisplaySize / 2, ImGuiCond.Always, new Vector2(0.5f));
        ImGui.Begin("##loading", Fixed | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize);
        string dots = new('.', 1 + (int)(_time * 3) % 3);
        ImGui.Text(T($"Loading {_loadingName}{dots}", $"Carico {_loadingName}{dots}"));
        ImGui.TextDisabled(T("Reading the disc and computing the game's automatic repairs.",
            "Leggo il disco e calcolo le riparazioni automatiche del gioco."));
        ImGui.End();
    }

    // ---- Edit screen panels ----

    void Panels()
    {
        var io = ImGui.GetIO();
        MenuBar();
        OptionsBar(io);
        ToolStrip(io);
        RightPanel(io);
        StatusBar(io);
        LeavePopup();
        CorePopup();
        HelpWindow();
        ContextMenu();
    }

    void AskLeave()
    {
        if (_dirty) _confirmLeave = true;
        else LeaveLevel();
    }

    void StartEyedropper()
    {
        _toolBefore = _tool == Tool.Eyedropper ? _toolBefore : _tool;
        _tool = Tool.Eyedropper;
    }

    static string ToolName(Tool tool) => tool switch
    {
        Tool.Select => T("Select / move", "Seleziona / sposta"),
        Tool.Vertex => T("Move vertices", "Muovi vertici"),
        Tool.Quad => T("New quad", "Nuovo quad"),
        Tool.Triangle => T("New triangle", "Nuovo triangolo"),
        Tool.Eyedropper => T("Eyedropper", "Contagocce"),
        Tool.Sculpt => T("Sculpt terrain", "Scolpisci terreno"),
        Tool.Bridge => T("Bridge", "Ponte"),
        _ => "",
    };

    static string ToolIcon(Tool tool) => tool switch
    {
        Tool.Vertex => Icon.Vertex,
        Tool.Quad => Icon.Quad,
        Tool.Triangle => Icon.Triangle,
        Tool.Eyedropper => Icon.Eyedropper,
        Tool.Sculpt => Icon.Sculpt,
        Tool.Bridge => Icon.Bridge,
        _ => Icon.Select,
    };

    // ---- Menu bar ----

    void MenuBar()
    {
        if (!ImGui.BeginMainMenuBar()) return;
        _menuHeight = ImGui.GetWindowHeight();
        if (ImGui.BeginMenu("File"))
        {
            if (ImGui.MenuItem(W("Change level...", "Cambia livello..."))) AskLeave();
            if (ImGui.MenuItem(W("Save", "Salva"), "Ctrl+S")) Save();
            if (Env.Repo == null && ImGui.MenuItem(W("Back to the changes built into the game",
                "Torna alle modifiche incluse nel gioco"))) BackToBuiltIn();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(W("Edit", "Modifica")))
        {
            if (ImGui.MenuItem(W("Undo", "Annulla"), "Ctrl+Z", false, _undo.Count > 0)) Undo();
            if (ImGui.MenuItem(W("Redo", "Ripeti"), "Ctrl+Y", false, _redo.Count > 0)) Redo();
            ImGui.Separator();
            bool any = _sel.Count > 0;
            if (ImGui.MenuItem(W("Copy as mine / duplicate", "Copia come miei / duplica"), "Ctrl+D", false, any)) CopyAsMine(false);
            if (ImGui.MenuItem(W("Delete", "Elimina"), T("Del", "Canc"), false, any)) DeleteSelection();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(W("Selection", "Selezione")))
        {
            bool any = _sel.Count > 0;
            if (ImGui.MenuItem(W("Deselect", "Deseleziona"), null, false, any)) _sel.Clear();
            if (ImGui.MenuItem(W("Frame selection", "Inquadra"), "F", false, any)) FrameSelection();
            if (ImGui.MenuItem(W("Select linked", "Seleziona collegati"), "L", false, any)) SelectLinked();
            if (ImGui.MenuItem(W("Never seen by the camera...", "Mai visti dalla camera..."))) StartSweep();
            ImGui.SeparatorText(T("Selectable", "Selezionabili"));
            ImGui.MenuItem(W("Originals", "Originali"), null, ref _pickRetail);
            ImGui.MenuItem(W("Automatic", "Automatici"), null, ref _pickAuto);
            ImGui.MenuItem(W("Mine", "Miei"), null, ref _pickUser);
            ImGui.MenuItem(W("Box select through", "Rettangolo attraverso"), null, ref _boxThrough);
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(W("View", "Vista")))
        {
            if (ImGui.MenuItem(W("As in the game", "Come nel gioco"), null, _gameView)) _gameView = true;
            if (ImGui.MenuItem(W("Everything everywhere", "Tutto ovunque"), null, !_gameView)) _gameView = false;
            ImGui.Separator();
            ImGui.MenuItem(W("Holes in magenta", "Buchi in magenta"), null, ref _void);
            ImGui.MenuItem(W("Wireframe", "Fil di ferro"), null, ref _wire);
            if (_gameView) ImGui.MenuItem(W("Mine in the center too (checkered)", "Mie anche al centro (a griglia)"), null, ref _ghostCore);
            else ImGui.MenuItem(W("Mark in red those hidden in the bands", "Segna in rosso i nascosti nelle bande"), null, ref _markHidden);
            ImGui.MenuItem(W("Automatic repairs", "Riparazioni automatiche"), null, ref _showAuto);
            if (ImGui.MenuItem(W("Deleted (red)", "Eliminati (rossi)"), null, ref _showOff)) _autoDirty = _retailDirty = true;
            ImGui.MenuItem(W("Mine", "Mie"), null, ref _showUser);
            ImGui.MenuItem(W("Tint automatic (light blue)", "Colora automatiche (azzurro)"), null, ref _tintAuto);
            ImGui.MenuItem(W("Tint mine (green)", "Colora mie (verde)"), null, ref _tintUser);
            ImGui.MenuItem(W("Whole level (not only zone + neighbors)", "Tutto il livello (non solo zona + vicine)"), null, ref _allMeshes);
            ImGui.MenuItem(W("No shading (full light)", "Senza ombre (luce piena)"), null, ref _flatLight);
            ImGui.Separator();
            if (ImGui.MenuItem(W("Larger text", "Testo più grande"), null, false, _text < 2f)) _text = Math.Min(2f, _text + 0.1f);
            if (ImGui.MenuItem(W("Smaller text", "Testo più piccolo"), null, false, _text > 0.7f)) _text = Math.Max(0.7f, _text - 0.1f);
            ImGui.EndMenu();
        }
        LanguageMenu();
        if (ImGui.BeginMenu(W("Help", "Aiuto")))
        {
            if (ImGui.MenuItem(W("Controls and shortcuts", "Comandi e scorciatoie"))) _showHelp = true;
            ImGui.EndMenu();
        }
        string title = $"{L!.Id} - {L.Name}{(_dirty ? "  *" : "")}";
        float w = ImGui.CalcTextSize(title).X;
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX() + 20, ImGui.GetWindowWidth() - w - 16 * S));
        ImGui.TextDisabled(title);
        ImGui.EndMainMenuBar();
    }

    // ---- Tool options bar (under the menu) ----

    void OptionsBar(ImGuiIOPtr io)
    {
        ImGui.SetNextWindowPos(new Vector2(0, _menuHeight));
        ImGui.SetNextWindowSize(new Vector2(io.DisplaySize.X, OptionsHeight));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8 * S, Math.Max(2, (OptionsHeight - ImGui.GetFrameHeight()) / 2)));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(3 * S, 4 * S));
        ImGui.Begin("##options", Fixed | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);

        if (IconButton(Icon.Levels, W("Change level", "Cambia livello"))) AskLeave();
        ImGui.SameLine();
        if (IconButton(Icon.Save, _dirty ? W("Save (Ctrl+S): there are changes", "Salva (Ctrl+S): ci sono modifiche") : W("Save (Ctrl+S)", "Salva (Ctrl+S)"), null, _dirty)) Save();
        BarDivider();
        ImGui.BeginDisabled(_undo.Count == 0);
        if (IconButton(Icon.Undo, W("Undo (Ctrl+Z)", "Annulla (Ctrl+Z)"))) Undo();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(_redo.Count == 0);
        if (IconButton(Icon.Redo, W("Redo (Ctrl+Y)", "Ripeti (Ctrl+Y)"))) Redo();
        ImGui.EndDisabled();
        BarDivider();

        IconToggle(Icon.Snap, W("Snap to vertices", "Aggancia ai vertici"), ref _snapVerts, T("Points and dragged things stick to nearby vertices.",
            "I punti e le cose trascinate si attaccano ai vertici vicini."));
        ImGui.SameLine();
        IconToggle(Icon.Weld, W("Move welded vertices together", "Muovi insieme i vertici uniti"), ref _weld, T("Dragging a vertex also moves the ones attached to it.",
            "Trascinando un vertice si muovono anche quelli attaccati."));
        ImGui.SameLine();
        IconLabel(Icon.Grid, T("Grid: move step (0 = free)", "Griglia: passo dello spostamento (0 = libero)"));
        ImGui.SetNextItemWidth(64 * S);
        ImGui.DragFloat("##grid", ref _grid, 1, 0, 2000, "%.0f");
        BarDivider();

        IconToggle(Icon.Original, W("Selectable: originals", "Selezionabili: originali"), ref _pickRetail, T("The game's scene.",
            "La scena del gioco."));
        ImGui.SameLine();
        IconToggle(Icon.Auto, W("Selectable: automatic", "Selezionabili: automatici"), ref _pickAuto, T("The automatic 16:9 repairs.",
            "Le riparazioni automatiche 16:9."));
        ImGui.SameLine();
        IconToggle(Icon.Mine, W("Selectable: mine", "Selezionabili: miei"), ref _pickUser, T("The triangles you made.",
            "I triangoli fatti da te."));
        ImGui.SameLine();
        IconToggle(Icon.Through, W("Box select through", "Rettangolo attraverso"), ref _boxThrough,
            T("The box also takes triangles hidden behind others (the triangle's center counts).\nUseful "
                + "to clean up layers of automatic ones on top of each other.",
                "Il rettangolo prende anche i triangoli nascosti dietro altri (conta il centro del triangolo).\nUtile per ripulire strati di automatici uno sopra l'altro."));
        BarDivider();

        ImGui.AlignTextToFramePadding();
        ImGui.Text(ToolName(_tool));
        ImGui.SameLine(0, 10 * S);
        switch (_tool)
        {
            case Tool.Select:
                GizmoOptions();
                break;
            case Tool.Vertex:
                ImGui.TextDisabled(T("Drag a yellow dot: the vertex snaps to nearby vertices.",
                    "Trascina un pallino giallo: il vertice si aggancia ai vertici vicini."));
                break;
            case Tool.Quad or Tool.Triangle:
                ImGui.Text(T($"Points {_points.Count}/{(_tool == Tool.Quad ? 4 : 3)}",
                    $"Punti {_points.Count}/{(_tool == Tool.Quad ? 4 : 3)}"));
                ImGui.SameLine();
                ImGui.BeginDisabled(_points.Count == 0);
                if (IconButton(Icon.Close, W("Cancel points (Esc)", "Annulla punti (Esc)"))) _points.Clear();
                ImGui.EndDisabled();
                ImGui.SameLine();
                NewDepthOptions();
                break;
            case Tool.Eyedropper:
                ImGui.TextColored(new Vector4(1, 0.9f, 0.3f, 1), T("Click a triangle to pick its texture",
                    "Clic su un triangolo per prendere la texture"));
                break;
            case Tool.Sculpt:
                ImGui.TextDisabled(T("Ctrl: invert. Shift: smooth. Ctrl+wheel: radius. Options in the panel on the right.",
                    "Ctrl: al contrario. Shift: liscia. Ctrl+rotella: raggio. Opzioni nel pannello a destra."));
                break;
            case Tool.Bridge:
                ImGui.TextDisabled(_bridgeSide == 0 ? T($"Side A: {_bridgePts[0].Count} vertices",
                    $"Lato A: {_bridgePts[0].Count} vertici") : T($"Side B: {_bridgePts[1].Count} vertices",
                    $"Lato B: {_bridgePts[1].Count} vertici"));
                ImGui.SameLine();
                NewDepthOptions();
                break;
        }

        ImGui.SameLine(io.DisplaySize.X - ImGui.GetFrameHeight() - 8 * S);
        if (IconButton(Icon.Help, W("Controls and shortcuts", "Comandi e scorciatoie"), null, _showHelp)) _showHelp = !_showHelp;
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    void NewDepthOptions()
    {
        if (IconButton(Icon.Depth, W("New triangles: true depth", "Nuovi triangoli: vera profondità"), T("In front or behind like a real object of the scene.",
            "Davanti o dietro come un oggetto vero della scena."), !_newBehind))
            _newBehind = false;
        ImGui.SameLine();
        if (IconButton(Icon.Behind, W("New triangles: behind the scene", "Nuovi triangoli: dietro la scena"), T("Drawn behind everything: they only fill holes.",
            "Disegnati dietro a tutto: tappano solo i buchi."), _newBehind))
            _newBehind = true;
        ImGui.SameLine();
    }

    // ---- Tool strip (left) ----

    void ToolStrip(ImGuiIOPtr io)
    {
        ImGui.SetNextWindowPos(new Vector2(0, TopHeight));
        ImGui.SetNextWindowSize(new Vector2(ToolWidth, io.DisplaySize.Y - TopHeight - StatusHeight));
        float pad = 6 * S;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(pad, 8 * S));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4 * S, 4 * S));
        ImGui.Begin("##tools", Fixed | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        float side = ToolWidth - 2 * pad;
        ToolButton(Tool.Select, side, T("Click: one triangle. Double-click: the whole piece. Drag on empty space: box selection.\nCtrl+click: "
            + "adds or removes a piece. Shift+click: adds. Alt+click: the whole piece.\nBox with Shift or "
            + "Ctrl: adds, with Alt: removes.\nDrag the arrows (X red, Y green, Z blue), the small squares "
            + "(planes) or the center square.\nW moves, E rotates, R scales. Alt+drag: moves a copy.",
            "Clic: un triangolo. Doppio clic: tutto il pezzo. Trascina nel vuoto: selezione a rettangolo.\nCtrl+clic: aggiunge o toglie un pezzo. Shift+clic: aggiunge. Alt+clic: tutto il pezzo.\nRettangolo con Shift o Ctrl: aggiunge, con Alt: toglie.\nTrascina le frecce (X rossa, Y verde, Z blu), i quadratini (piani) o il quadrato centrale.\nW sposta, E ruota, R scala. Alt+trascina: sposta una copia."));
        ToolButton(Tool.Vertex, side, T("Drag a yellow dot: the vertex snaps to nearby vertices.",
            "Trascina un pallino giallo: il vertice si aggancia ai vertici vicini."));
        ToolButton(Tool.Quad, side, T("4 clicks on vertices (they snap) going around: makes a quad with the brush texture.\nThe "
            + "orange dot shows where the point goes. On empty space the point stays on the plane of the "
            + "points already placed; Shift+click: always on the plane.",
            "4 clic sui vertici (si agganciano) in giro: crea un quadrilatero con la texture del pennello.\nIl pallino arancione mostra dove va il punto. Nel vuoto il punto resta sul piano dei punti già messi; Shift+clic: sempre sul piano."));
        ToolButton(Tool.Triangle, side, T("3 clicks: makes a triangle with the brush texture, mapped like the source triangle.",
            "3 clic: crea un triangolo con la texture del pennello, mappata come il triangolo d'origine."));
        if (IconButton(Icon.Eyedropper, W("Texture eyedropper", "Contagocce texture"), T("Then click a triangle: its texture becomes the brush.",
            "Poi clic su un triangolo: la sua texture diventa il pennello."), _tool == Tool.Eyedropper, side))
            StartEyedropper();
        ToolButton(Tool.Sculpt, side, T("Hold and move over your triangles: raises, lowers, smooths or flattens them (height only).\nTouched "
            + "automatic ones become yours (you can turn this off in the Tool panel).\nCtrl: invert. Shift: "
            + "smooth. Ctrl+wheel: brush radius.",
            "Tieni premuto e passa sui tuoi triangoli: li alza, abbassa, liscia o appiattisce (solo in altezza).\nGli automatici toccati diventano tuoi (si può spegnere nel pannello Strumento).\nCtrl: al contrario. Shift: liscia. Ctrl+rotella: raggio del pennello."));
        ToolButton(Tool.Bridge, side, T("Connects two edges with a new piece of terrain.\nClick the vertices of the first edge in "
            + "a row, Enter, click the vertices of the other edge, Enter.\nBackspace removes the last point, "
            + "Esc starts over.",
            "Collega due bordi con un pezzo di terreno nuovo.\nClic sui vertici del primo bordo in fila, Invio, clic sui vertici dell'altro bordo, Invio.\nBackspace toglie l'ultimo punto, Esc ricomincia."));
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        BrushSwatch(side);
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    void ToolButton(Tool tool, float side, string help)
    {
        if (IconButton(ToolIcon(tool), $"{ToolName(tool)}###{tool}", help, _tool == tool, side))
        {
            _tool = tool;
            _points.Clear();
        }
    }

    /// <summary>The texture brush as a swatch, like Photoshop's colour square: click = eyedropper.</summary>
    void BrushSwatch(float side)
    {
        var dl = ImGui.GetWindowDrawList();
        if (_brush != null)
        {
            BrushThumb();
            ImGui.Image((IntPtr)_brushThumb, new Vector2(side));
        }
        else
        {
            ImGui.Dummy(new Vector2(side));
            var a = ImGui.GetItemRectMin();
            var b = ImGui.GetItemRectMax();
            dl.AddRectFilled(a, b, Col(0.9f, 0.9f, 0.9f));
            dl.AddLine(new Vector2(a.X + 2, b.Y - 2), new Vector2(b.X - 2, a.Y + 2), Col(0.85f, 0.15f, 0.15f), 2 * _ui);
        }
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        dl.AddRect(min - Vector2.One, max + Vector2.One, Col(0.1f, 0.1f, 0.1f));
        dl.AddRect(min, max, Col(0.75f, 0.75f, 0.75f, 0.6f));
        if (ImGui.IsItemClicked()) StartEyedropper();
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.Text(T("Brush (texture)", "Pennello (texture)"));
        if (_brush != null)
        {
            ImGui.Image((IntPtr)_brushThumb, new Vector2(128 * S));
            ImGui.TextDisabled(T($"mesh {_brush.Mesh}  polygon {_brush.Poly}",
                $"mesh {_brush.Mesh}  poligono {_brush.Poly}"));
        }
        else ImGui.TextDisabled(T("None.", "Nessuno."));
        ImGui.TextDisabled(T("Click: eyedropper.", "Clic: contagocce."));
        ImGui.EndTooltip();
    }

    void HelpWindow()
    {
        if (!_showHelp) return;
        var io = ImGui.GetIO();
        ImGui.SetNextWindowPos(io.DisplaySize / 2, ImGuiCond.Appearing, new Vector2(0.5f));
        ImGui.SetNextWindowSize(new Vector2(560 * S, 0), ImGuiCond.Appearing);
        if (ImGui.Begin(W("Controls and shortcuts", "Comandi e scorciatoie"), ref _showHelp, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings))
        {
            string[] lines =
            [
                T("Right-click: menu. Right-drag: look around (with W A S D Q E to fly, Shift fast).",
                    "Tasto destro: menu. Tasto destro trascinato: guarda intorno (con W A S D Q E vola, Shift veloce)."),
                T("Wheel: forward/back toward the mouse. Middle-drag: pan the view.",
                    "Rotella: avanti/indietro verso il mouse. Tasto centrale trascinato: sposta la vista."),
                T("W / E / R: move / rotate / scale. T: move + rotate.",
                    "W / E / R: sposta / ruota / scala. T: sposta + ruota."),
                T("Ctrl+Z undo, Ctrl+Y redo, Ctrl+S save, Ctrl+D copy.",
                    "Ctrl+Z annulla, Ctrl+Y ripeti, Ctrl+S salva, Ctrl+D copia."),
                T("Del deletes, F frames the selection, L selects linked, Esc cancels.",
                    "Canc elimina, F inquadra, L seleziona collegati, Esc annulla."),
                T("Hover over an icon to see what it does.", "Passa il mouse su un'icona per sapere cosa fa."),
            ];
            foreach (var line in lines)
            {
                ImGui.Bullet();
                ImGui.TextWrapped(line);
            }
        }
        ImGui.End();
    }

    void TextSizeButtons()
    {
        if (ImGui.Button("A-")) _text = Math.Max(0.7f, _text - 0.1f);
        ImGui.SameLine();
        if (ImGui.Button("A+")) _text = Math.Min(2f, _text + 0.1f);
        ImGui.SameLine();
        ImGui.TextDisabled(T("text size", "dimensione testo"));
    }

    static readonly (string Code, string Name)[] Languages = [(Lang.English, "English"), (Lang.Italian, "Italiano")];

    /// <summary>Each language is written in itself, so it can be found from the other one.</summary>
    void LanguageButtons()
    {
        foreach (var (code, name) in Languages)
        {
            if (ImGui.RadioButton(name, Code == code)) SetLanguage(code);
            ImGui.SameLine();
        }
        ImGui.NewLine();
    }

    void LanguageMenu()
    {
        if (!ImGui.BeginMenu(W("Language", "Lingua"))) return;
        foreach (var (code, name) in Languages)
            if (ImGui.MenuItem(name, null, Code == code)) SetLanguage(code);
        ImGui.EndMenu();
    }

    void SetLanguage(string code)
    {
        Use(code);
        _prefs.Language = code;
        _window.Title = App.Title;
    }

    void RightPanel(ImGuiIOPtr io)
    {
        ImGui.SetNextWindowPos(new Vector2(io.DisplaySize.X - RightWidth, TopHeight));
        ImGui.SetNextWindowSize(new Vector2(RightWidth, io.DisplaySize.Y - TopHeight - StatusHeight));
        ImGui.Begin("##panels", Fixed | ImGuiWindowFlags.NoTitleBar);
        if ((_tool is Tool.Sculpt or Tool.Bridge) && PanelHeader(ToolIcon(_tool), $"{T("Tool", "Strumento")}: {ToolName(_tool)}###tool{_tool}"))
        {
            if (_tool == Tool.Sculpt) SculptPanel();
            else BridgeToolPanel();
        }
        if (PanelHeader(Icon.Eye, W("View", "Vista"))) ViewSection();
        if (PanelHeader(Icon.Camera, "Camera")) CameraSection();
        if (PanelHeader(Icon.Select, W("Selection", "Selezione"))) SelectionSection();
        if (PanelHeader(Icon.Trash, W("Hidden and switched off", "Nascosti e disattivati"), false)) HiddenSection();
        ImGui.End();
    }

    void ViewSection()
    {
        if (IconButton(Icon.GameView, W("As in the game", "Come nel gioco"),
                T("4:3 center: only the original scene. Side bands: scene + repairs + your changes, drawn like "
                    + "the game does.",
                    "Centro 4:3: solo la scena originale. Bande laterali: scena + riparazioni + tue modifiche, come le disegna il gioco."), _gameView))
            _gameView = true;
        ImGui.SameLine();
        if (IconButton(Icon.AllView, W("Everything everywhere", "Tutto ovunque"), T("Shows everything in the center too. Hidden polygons appear red.",
            "Mostra tutto anche al centro. I poligoni nascosti appaiono rossi."), !_gameView))
            _gameView = false;
        BarDivider();
        IconToggle(Icon.Holes, W("Holes in magenta", "Buchi in magenta"), ref _void, T("Magenta where nothing is drawn.",
            "Magenta dove non viene disegnato niente."));
        ImGui.SameLine();
        IconToggle(Icon.Wire, W("Wireframe", "Fil di ferro"), ref _wire);
        ImGui.SameLine();
        if (_gameView)
            IconToggle(Icon.Core, W("Mine in the center too (checkered)", "Mie anche al centro (a griglia)"), ref _ghostCore,
                T("In the 4:3 center the game does NOT draw repairs or changes: only the original scene.\nHere "
                    + "yours are shown checkered so you do not lose them; in the game they only count in the side "
                    + "bands.",
                    "Al centro 4:3 il gioco NON disegna riparazioni né modifiche: solo la scena originale.\nQui le tue si vedono a griglia per non perderle; nel gioco contano solo nelle bande laterali."));
        else
            IconToggle(Icon.Eye, W("Mark in red those hidden in the bands", "Segna in rosso i nascosti nelle bande"), ref _markHidden,
                T("Red = the game does NOT draw it in the 16:9 bands.\nIt still draws it in the 4:3 center (it "
                    + "cannot be removed there).",
                    "Rosso = il gioco NON lo disegna nelle bande 16:9.\nAl centro 4:3 lo disegna comunque (lì non si può togliere)."));

        IconToggle(Icon.Auto, W("Automatic repairs", "Riparazioni automatiche"), ref _showAuto, T("Shows the game's automatic 16:9 repairs.",
            "Mostra le riparazioni automatiche 16:9 del gioco."));
        ImGui.SameLine();
        if (IconToggle(Icon.Trash, W("Deleted (red)", "Eliminati (rossi)"), ref _showOff,
                T("Shows in red what you deleted (automatic and originals),\nto restore it (right-click > Restore).",
                    "Mostra in rosso quello che hai eliminato (automatici e originali),\nper ripristinarlo (tasto destro > Ripristina).")))
            _autoDirty = _retailDirty = true;
        ImGui.SameLine();
        IconToggle(Icon.Mine, W("Mine", "Mie"), ref _showUser, T("Shows the triangles you made.",
            "Mostra i triangoli fatti da te."));
        BarDivider();
        IconToggle(Icon.Palette, W("Tint automatic (light blue)", "Colora automatiche (azzurro)"), ref _tintAuto, null, Col(0.45f, 0.75f, 1));
        ImGui.SameLine();
        IconToggle(Icon.Palette, W("Tint mine (green)", "Colora mie (verde)"), ref _tintUser, null, Col(0.45f, 1, 0.5f));
        BarDivider();
        IconToggle(Icon.Globe, W("Whole level", "Tutto il livello"), ref _allMeshes, T("Not only the camera's zone and its neighbors.",
            "Non solo la zona della camera e quelle vicine."));
        ImGui.SameLine();
        IconToggle(Icon.Sun, W("No shading (full light)", "Senza ombre (luce piena)"), ref _flatLight,
            T("Only in the editor: ignores vertex shading and shows the textures as they are. The game does "
                + "not change.",
                "Solo nell'editor: ignora le ombre dei vertici e mostra le texture come sono. Il gioco non cambia."));

        IconLabel(Icon.Bright, T("View brightness (only in the editor, 1 = normal). Double-click to type the value.",
            "Luminosità vista (solo nell'editor, 1 = normale). Doppio clic per scrivere il valore."));
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##viewbright", ref _viewBright, 0.5f, 4, T("brightness %.1f", "luminosità %.1f"));
        IconLabel(Icon.Speed, T("Camera speed", "Velocità camera"));
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##speed", ref _speed, 0.1f, 5, T("speed %.1f", "velocità %.1f"));
    }

    void CameraSection()
    {
        if (L == null) return;
        if (IconTextButton(Icon.Camera, _follow ? W("Following the game camera (click to stop)",
            "Segue la camera del gioco (clic per fermare)") : W("Follow the game camera",
            "Segui la camera del gioco"),
                T("Open the game in the same level and pause it where you see the problem:\nthe editor shows "
                    + "the same view. Moving the camera here detaches it.",
                    "Apri il gioco nello stesso livello e mettilo in pausa dove vedi il problema:\nl'editor mostra la stessa inquadratura. Muovere la camera qui la stacca."),
                -1, _follow))
        {
            _follow = !_follow;
            _followNote = "";
        }
        if (_follow && _followNote.Length > 0) ImGui.TextWrapped(_followNote);
        bool auto = !_lockZone;
        if (IconToggle(Icon.Pin, W("Automatic zone (where the camera is)", "Zona automatica (dove sta la camera)"), ref auto)) _lockZone = !auto;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##zone", T($"Zone {_zone?.Name ?? "(none)"}", $"Zona {_zone?.Name ?? "(nessuna)"}")))
        {
            foreach (var z in L.Zones.Values)
                if (ImGui.Selectable(W($"{z.Name}  ({z.Paths.Sum(p => p.Points.Count)} points)",
                    $"{z.Name}  ({z.Paths.Sum(p => p.Points.Count)} punti)"), z == _zone))
                {
                    _zone = z;
                    _lockZone = true;
                    _pathZone = z.Name;
                    _pathIndex = 0;
                    _pathPoint = 0;
                    GoPath();
                }
            ImGui.EndCombo();
        }
        if (L.Zones.TryGetValue(_pathZone, out var pz) && pz.Paths.Count > 0)
        {
            _pathIndex = Math.Clamp(_pathIndex, 0, pz.Paths.Count - 1);
            IconLabel(Icon.Path, T("Camera path", "Percorso della camera"));
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderInt("##path", ref _pathIndex, 0, pz.Paths.Count - 1, T("path %d", "percorso %d"))) { _pathPoint = 0; GoPath(); }
            int n = pz.Paths[_pathIndex].Points.Count;
            if (n > 0)
            {
                if (IconButton(Icon.Prev, W("Previous point", "Punto precedente"))) { _pathPoint = Math.Max(0, _pathPoint - 1); GoPath(); }
                ImGui.SameLine();
                float h = ImGui.GetFrameHeight(), sp = ImGui.GetStyle().ItemSpacing.X;
                ImGui.SetNextItemWidth(Math.Max(60, ImGui.GetContentRegionAvail().X - 2 * (h + sp)));
                if (ImGui.SliderInt("##point", ref _pathPoint, 0, n - 1, T("camera point %d", "punto camera %d"))) GoPath();
                ImGui.SameLine();
                if (IconButton(Icon.Next, W("Next point", "Punto successivo"))) { _pathPoint = Math.Min(n - 1, _pathPoint + 1); GoPath(); }
                ImGui.SameLine();
                if (IconButton(Icon.Path, W("Back to the path", "Torna sul percorso"))) GoPath();
            }
        }
        var own = _slots.Where(s => s.Level == L.Id).ToList();
        if (IconButton(Icon.Refresh, W("Reload quick saves", "Ricarica salvataggi rapidi"))) _slots = SaveSlot.All();
        foreach (var s in own)
        {
            ImGui.SameLine();
            if (ImGui.Button($"{s.Name}##{s.File}")) ApplySlot(s);
            Tip(T($"Camera of quick save {s.Name}", $"Camera del salvataggio rapido {s.Name}"), null);
        }
        CameraNumbers();
    }

    /// <summary>Exact camera by numbers (pitch/yaw in 4096ths like path points) and lens zoom
    /// (#189: the main-menu painting is a zoomed shot of N. Sanity Beach).</summary>
    void CameraNumbers()
    {
        const float Unit = 4096f / MathF.Tau;
        var pos = _cam.Pos;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputFloat3("##campos", ref pos, "%.0f")) _cam.Pos = pos;
        Tip(T("Camera position (X Y Z). Click to type the numbers.",
            "Posizione della camera (X Y Z). Clic per scrivere i numeri."), null);
        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2;
        float pitch = _cam.Pitch * Unit, yaw = _cam.Yaw * Unit;
        ImGui.SetNextItemWidth(half);
        if (ImGui.InputFloat("##campitch", ref pitch, 0, 0, "pitch %.0f")) { _cam.Pitch = pitch / Unit; _cam.ClampPitch(); }
        Tip(T("Pitch in 4096ths of a turn, like the game's camera points (positive = looks up).",
            "Inclinazione in 4096esimi di giro, come i punti camera del gioco (positivo = guarda in su)."), null);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(half);
        if (ImGui.InputFloat("##camyaw", ref yaw, 0, 0, "yaw %.0f")) _cam.Yaw = yaw / Unit;
        Tip(T("Yaw in 4096ths of a turn, like the game's camera points.",
            "Rotazione in 4096esimi di giro, come i punti camera del gioco."), null);
        float reset = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(_cam.Zoom != 1 ? ImGui.GetContentRegionAvail().X - reset : -1);
        ImGui.SliderFloat("##camzoom", ref _cam.Zoom, 1, 3, "zoom %.2f");
        Tip(T("Lens zoom. 1 = as in the game. Double-click to type the value.\nThe main menu backdrop matches "
            + "about 1.82.",
            "Zoom dell'obiettivo. 1 = come nel gioco. Doppio clic per scrivere il valore.\n"
            + "Il dipinto del menu principale corrisponde a circa 1.82."), null);
        if (_cam.Zoom != 1)
        {
            ImGui.SameLine();
            if (IconButton(Icon.Refresh, W("Normal zoom (1)", "Zoom normale (1)"))) _cam.Zoom = 1;
        }
    }

    void GoPath()
    {
        if (L == null || !L.Zones.TryGetValue(_pathZone, out var z) || _pathIndex >= z.Paths.Count) return;
        var path = z.Paths[_pathIndex];
        if (path.Points.Count == 0) return;
        var pt = path.Points[Math.Clamp(_pathPoint, 0, path.Points.Count - 1)];
        _cam.SetPathPoint(pt.Pos, pt.Pitch, pt.Yaw);
        _zone = z;
        _lockZone = true;
    }

    void ApplySlot(SaveSlot slot)
    {
        _cam.SetMatrix(slot.Cam, slot.Matrix);
        if (L != null && L.Zones.TryGetValue(slot.Zone, out var z))
        {
            _zone = z;
            _lockZone = true;
            _pathZone = z.Name;
        }
        Say(T($"Camera of quick save {slot.Name}.", $"Camera del salvataggio {slot.Name}."));
    }

    void SelectionSection()
    {
        if (L == null) return;
        int retail = _sel.Count(k => KindOf(k) == Kind.Retail), auto = _sel.Count(k => KindOf(k) == Kind.Auto);
        var user = SelUser.ToList();
        if (_sel.Count == 0)
        {
            ImGui.TextWrapped(T("Nothing selected. Click a triangle, or drag a box.",
                "Niente selezionato. Clic su un triangolo, oppure trascina un rettangolo."));
            return;
        }
        if (IconButton(Icon.Deselect, W("Deselect", "Deseleziona"))) _sel.Clear();
        ImGui.SameLine();
        if (IconButton(Icon.Frame, W("Frame selection (F)", "Inquadra (F)"))) FrameSelection();
        ImGui.SameLine();
        if (IconButton(Icon.Linked, W("Select linked (L)", "Seleziona collegati (L)"),
                T("Adds everything attached to the selection: yours with yours,\nautomatic with automatic of "
                    + "the same mesh, originals within their mesh.",
                    "Aggiunge tutto ciò che è attaccato alla selezione: tuoi con tuoi,\nautomatici con automatici della stessa mesh, originali nella loro mesh."))) SelectLinked();
        ImGui.SameLine();
        if (IconButton(Icon.Copy, W("Copy as mine / duplicate (Ctrl+D)", "Copia come miei / duplica (Ctrl+D)"), T("Makes an identical copy of yours to move or rotate. The original stays.",
            "Crea una copia tua, uguale, da spostare/girare. L'originale resta."))) CopyAsMine(false);
        ImGui.SameLine();
        if (IconButton(Icon.Trash, W("Delete (Del)", "Elimina (Canc)"), T("Originals disappear everywhere (in the 4:3 center too), automatic ones are switched off, "
            + "yours are deleted.",
            "Gli originali spariscono ovunque (anche al centro 4:3), gli automatici si spengono, i tuoi si cancellano."))) DeleteSelection();
        BarDivider();
        IconLabel(Icon.Original, T("Selected originals", "Originali selezionati"));
        ImGui.Text($"{retail}");
        ImGui.SameLine(0, 12 * S);
        IconLabel(Icon.Auto, T("Selected automatic", "Automatici selezionati"));
        ImGui.Text($"{auto}");
        ImGui.SameLine(0, 12 * S);
        IconLabel(Icon.Mine, T("Selected mine", "Miei selezionati"));
        ImGui.Text($"{user.Count}");
        if (_sel.Count == 1) ImGui.TextDisabled(Describe(_sel.First()));

        if (retail + auto > 0)
        {
            ImGui.SeparatorText(T("Originals / automatic", "Originali / automatici"));
            if (IconTextButton(Icon.Copy, W("Copy as mine (editable)", "Copia come miei (modificabili)"), T("Makes an identical copy of yours to move or rotate. The original stays.",
                "Crea una copia tua, uguale, da spostare/girare. L'originale resta."), -1))
                CopyAsMine(false);
            if (retail > 0)
            {
                if (IconTextButton(Icon.Trash, W("Delete originals (in the center too) (Del)",
                    "Elimina originali (anche al centro) (Canc)"),
                        T("They disappear everywhere in the game, in the 4:3 center too. Graphics only: walls stay solid.",
                            "Spariscono ovunque nel gioco, anche nel centro 4:3. Solo grafica: i muri restano solidi."))) SetRemoved(true);
                ImGui.BeginDisabled(_brush == null);
                if (IconTextButton(Icon.Pencil, W("Apply brush texture to the original",
                    "Metti texture del pennello sull'originale"))) SetRetexture(true);
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(T("Changes the texture of the game's polygon: visible everywhere, in the 4:3 center too.\nThe "
                        + "brush must come from the same mesh. The vertex colors stay those of the original.\nWith the "
                        + "2 triangles of a quad selected it applies the two halves of the texture, turned as on the "
                        + "brush.",
                        "Cambia la texture del poligono del gioco: si vede ovunque, anche al centro 4:3.\nIl pennello deve venire dalla stessa mesh. I colori dei vertici restano quelli dell'originale.\nCon i 2 triangoli di un quad selezionati mette le due metà della texture, girate come sul pennello."));
                if (ImGui.Button(W("Turn corners##retex", "Gira angoli##retex"))) CornerUvs(false);
                ImGui.SameLine();
                if (ImGui.Button(W("Original texture##retex", "Texture originale##retex"))) SetRetexture(false);
                if (IconTextButton(Icon.Eye, W("Hide in the 16:9 bands", "Nascondi nelle bande 16:9"),
                        T("The game no longer draws these polygons in the side bands (they stay in the center).",
                            "Il gioco non disegna più questi poligoni nelle bande laterali (al centro restano)."))) SetHidden(true);
                ImGui.SameLine();
                if (ImGui.Button(W("Show##retail", "Mostra##retail"))) SetHidden(false);
            }
            if (auto > 0)
            {
                if (IconTextButton(Icon.Trash, W("Delete automatic (Del)", "Elimina automatici (Canc)"))) SetRepairsOff(true);
                ImGui.SameLine();
                if (IconTextButton(Icon.Undo, W("Restore##auto", "Ripristina##auto"))) SetRepairsOff(false);
                if (IconTextButton(Icon.Pencil, W("Make editable (replace)", "Rendi modificabili (sostituisci)"),
                        T("Switches these automatic ones off and makes an identical copy of yours to fix.",
                            "Disattiva questi automatici e ne crea una copia tua uguale da sistemare."), -1)) CopyAsMine(true);
            }
        }
        TwinSelectionSection();
        LightSelectionSection();
        BridgeSelectionSection();
        TerrainSelectionSection();
        if (user.Count > 0) UserSection(user);
    }

    string Describe(long key)
    {
        int i = IndexOf(key);
        return KindOf(key) switch
        {
            Kind.Retail when Valid(key) => T($"Original: mesh {RetailOf(i).Mesh.Name} polygon {RetailOf(i).Poly}{(_doc.Retex.ContainsKey((RetailOf(i).Mesh.Name, RetailOf(i).Poly)) ? " [texture changed]" : "")}{(_doc.Removed.Contains((RetailOf(i).Mesh.Name, RetailOf(i).Poly)) ? " [deleted]" : _doc.Hidden.Contains((RetailOf(i).Mesh.Name, RetailOf(i).Poly)) ? " [hidden in the bands by you]" : RuntimeHidden(RetailOf(i).Mesh, RetailOf(i).Poly) ? " [hidden in the bands by the game code]" : "")}",
                $"Originale: mesh {RetailOf(i).Mesh.Name} poligono {RetailOf(i).Poly}"
                + (_doc.Retex.ContainsKey((RetailOf(i).Mesh.Name, RetailOf(i).Poly)) ? "  [texture cambiata]" : "")
                + (_doc.Removed.Contains((RetailOf(i).Mesh.Name, RetailOf(i).Poly)) ? "  [eliminato]"
                    : _doc.Hidden.Contains((RetailOf(i).Mesh.Name, RetailOf(i).Poly)) ? "  [nascosto nelle bande da te]"
                    : RuntimeHidden(RetailOf(i).Mesh, RetailOf(i).Poly) ? "  [nascosto nelle bande dal codice del gioco]" : "")),
            Kind.Auto when Valid(key) => T($"Automatic: mesh {_auto!.Tris[i].Mesh.Name} polygon {_auto.Tris[i].Poly} (no. {i}){(_doc.IsRepairHidden(_auto.Tris[i]) ? " [switched off]" : "")}",
                $"Automatico: mesh {_auto!.Tris[i].Mesh.Name} poligono {_auto.Tris[i].Poly} (n. {i})"
                + (_doc.IsRepairHidden(_auto.Tris[i]) ? "  [disattivato]" : "")),
            Kind.User when Valid(key) => T($"Mine: mesh {_doc.Tris[i].Mesh} polygon {_doc.Tris[i].Poly} group {_doc.Tris[i].Group}",
                $"Mio: mesh {_doc.Tris[i].Mesh} poligono {_doc.Tris[i].Poly} gruppo {_doc.Tris[i].Group}"),
            _ => "",
        };
    }

    void UserSection(List<int> user)
    {
        ImGui.SeparatorText(T("Position", "Posizione"));
        var pivot = SelPivot();
        var moved = pivot;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.DragFloat3("##pos", ref moved, 2, 0, 0, "%.0f"))
        {
            BeginChange();
            var d = moved - pivot;
            TransformSel(p => p + d);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Center of the selection (X Y Z). Drag, or double-click to type.",
            "Centro della selezione (X Y Z). Trascina o doppio clic per scrivere."));
        float step = _grid > 0 ? _grid : 32;
        string[] names = ["X", "Y", "Z"];
        for (int a = 0; a < 3; a++)
        {
            if (ImGui.Button($"-{names[a]}##m{a}")) { PushUndo(); var d = -Axes[a] * step; TransformSel(p => p + d); }
            ImGui.SameLine();
            if (ImGui.Button($"+{names[a]}##m{a}")) { PushUndo(); var d = Axes[a] * step; TransformSel(p => p + d); }
            if (a < 2) ImGui.SameLine();
        }
        ImGui.SameLine();
        ImGui.TextDisabled(T($"(step {step:0})", $"(passo {step:0})"));

        ImGui.SeparatorText(T("Rotation", "Rotazione"));
        for (int a = 0; a < 3; a++)
        {
            float v = a == 0 ? _rotDrag.X : a == 1 ? _rotDrag.Y : _rotDrag.Z;
            ImGui.SetNextItemWidth(130 * S);
            if (ImGui.DragFloat($"{names[a]}°##r{a}", ref v, 0.5f, -360, 360, "%.1f"))
            {
                BeginChange();
                float old = a == 0 ? _rotDrag.X : a == 1 ? _rotDrag.Y : _rotDrag.Z;
                RotateSel(Axes[a], v - old);
                if (a == 0) _rotDrag.X = v; else if (a == 1) _rotDrag.Y = v; else _rotDrag.Z = v;
            }
            if (ImGui.IsItemDeactivated()) _rotDrag = Vector3.Zero;
            ImGui.SameLine();
            if (ImGui.Button($"-90##r{a}")) { PushUndo(); RotateSel(Axes[a], -90); }
            ImGui.SameLine();
            if (ImGui.Button($"+90##r{a}")) { PushUndo(); RotateSel(Axes[a], 90); }
            ImGui.SameLine();
            if (ImGui.Button($"180##r{a}")) { PushUndo(); RotateSel(Axes[a], 180); }
        }

        if (user.Any(i => OnBackdrop(_doc.Tris[i])))
        {
            ImGui.SeparatorText(T("Sky", "Cielo"));
            ImGui.TextWrapped(T("The sky turns with the camera: to extend it, copy a piece and turn it here.",
                "Il cielo gira attorno alla camera: per allungarlo copia un pezzo e giralo qui."));
            if (ImGui.Button(W("<- Turn##sky", "<- Gira##sky"))) { PushUndo(); RotateAroundSky(-_skyStep); }
            ImGui.SameLine();
            if (ImGui.Button(W("Turn ->##sky", "Gira ->##sky"))) { PushUndo(); RotateAroundSky(_skyStep); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(70 * S);
            ImGui.DragFloat(W("degrees##sky", "gradi##sky"), ref _skyStep, 0.5f, 0.5f, 180, "%.1f");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("How much each click turns, around the vertical axis through the camera.",
                "Di quanto gira ogni clic, attorno all'asse verticale che passa per la camera."));
        }

        ImGui.SeparatorText(T("Scale and mirror", "Scala e specchio"));
        ImGui.SetNextItemWidth(130 * S);
        float us = _uniformScale;
        if (ImGui.DragFloat(W("Scale %", "Scala %"), ref us, 0.5f, 1, 1000, "%.0f"))
        {
            BeginChange();
            float f = us / _uniformScale;
            var c = SelPivot();
            TransformSel(p => c + (p - c) * f);
            _uniformScale = us;
        }
        if (ImGui.IsItemDeactivated()) _uniformScale = 100;
        var sv = _scaleDrag;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.DragFloat3("##scale", ref sv, 0.5f, 1, 1000, "%.0f%%"))
        {
            BeginChange();
            var f = sv / _scaleDrag;
            var c = SelPivot();
            TransformSel(p => c + (p - c) * f);
            _scaleDrag = sv;
        }
        if (ImGui.IsItemDeactivated()) _scaleDrag = new(100);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Scale per axis X Y Z (%).", "Scala per asse X Y Z (%)."));
        for (int a = 0; a < 3; a++)
        {
            if (ImGui.Button(W($"Mirror {names[a]}", $"Specchia {names[a]}")))
            {
                PushUndo();
                var c = SelPivot();
                int axis = a;
                TransformSel(p =>
                {
                    var q = p;
                    if (axis == 0) q.X = 2 * c.X - p.X; else if (axis == 1) q.Y = 2 * c.Y - p.Y; else q.Z = 2 * c.Z - p.Z;
                    return q;
                }, mirror: true);
            }
            if (a < 2) ImGui.SameLine();
        }

        ImGui.SeparatorText("Texture");
        SelThumb(user);
        ImGui.Image((IntPtr)_selThumb, new Vector2(72 * S, 72 * S));
        ImGui.SameLine();
        ImGui.BeginGroup();
        if (IconButton(Icon.Undo, W("Rotate the texture left", "Ruota la texture a sinistra"))) { PushUndo(); UvSel(st => new(st.Y, 1 - st.X)); }
        ImGui.SameLine();
        if (IconButton(Icon.Redo, W("Rotate the texture right", "Ruota la texture a destra"))) { PushUndo(); UvSel(st => new(1 - st.Y, st.X)); }
        ImGui.SameLine();
        if (IconButton(Icon.MirrorH, W("Flip the texture horizontally", "Specchia la texture in orizzontale"))) { PushUndo(); UvSel(st => new(1 - st.X, st.Y)); }
        ImGui.SameLine();
        if (IconButton(Icon.MirrorV, W("Flip the texture vertically", "Specchia la texture in verticale"))) { PushUndo(); UvSel(st => new(st.X, 1 - st.Y)); }
        if (ImGui.Button(W("Turn corners", "Gira angoli"))) { PushUndo(); CornerUvs(false); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(T("For each triangle: the texture corners move to the next vertex.\nPress several times (and "
                + "try Swap) until the lines run the right way.",
                "Per ogni triangolo: gli angoli della texture passano al vertice accanto.\nPremi più volte (e prova Scambia) finché le righe vanno nel verso giusto."));
        ImGui.SameLine();
        if (ImGui.Button(W("Swap corners", "Scambia angoli"))) { PushUndo(); CornerUvs(true); }
        ImGui.EndGroup();
        var shift = _uvShift;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.DragFloat2("##uvshift", ref shift, 0.2f, -256, 256, "%.0f"))
        {
            BeginChange();
            var d = new Vector2(MathF.Round(shift.X) - MathF.Round(_uvShift.X), MathF.Round(shift.Y) - MathF.Round(_uvShift.Y));
            foreach (int i in user) for (int k = 0; k < 3; k++) _doc.Tris[i].V[k].Uv += d;
            Changed();
            _uvShift = shift;
        }
        if (ImGui.IsItemDeactivated()) _uvShift = Vector2.Zero;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Moves the texture (U, V in texels). Careful: outside its tile, random things show up.",
            "Sposta la texture (U, V in texel). Attento: fuori dal riquadro esce roba a caso."));
        ImGui.BeginDisabled(_brush == null);
        if (ImGui.Button(W("Tile (like the original)", "Metti a celle (come l'originale)"))) ApplyBrushCells(false);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(T("On a quad (2 triangles): splits it into cells as big as those of the triangle\nyou took the "
                + "brush from, with the whole texture on each cell: same size and direction as the original.",
                "Su un quad (2 triangoli): lo divide in celle grandi come quelle del triangolo\nda cui hai preso il pennello, la texture intera su ogni cella: stessa grandezza e verso dell'originale."));
        var (ax, ay) = BrushCells();
        ImGui.SetNextItemWidth(60 * S);
        ImGui.DragInt("##cx", ref _cellsX, 0.1f, 0, 64, _cellsX == 0 ? $"auto {ax}" : "%d");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(60 * S);
        ImGui.DragInt(W("cells (0 = auto)", "celle (0 = auto)"), ref _cellsY, 0.1f, 0, 64, _cellsY == 0 ? $"auto {ay}" : "%d");
        if (ImGui.Button(W("Apply brush texture", "Metti texture del pennello"))) ApplyBrush(false);
        ImGui.SameLine();
        if (ImGui.Button(W("+ colors", "+ colori"))) ApplyBrush(true);
        ImGui.EndDisabled();
        if (IconTextButton(Icon.Eyedropper, W("Pick as brush", "Prendi come pennello"))) TakeBrush(PickId(Kind.User, user[0]));

        ImGui.SeparatorText(T("Color", "Colore"));
        ImGui.SetNextItemWidth(130 * S);
        float br = _bright;
        if (ImGui.DragFloat(W("Brightness %", "Luminosità %"), ref br, 0.5f, 5, 400, "%.0f"))
        {
            BeginChange();
            float f = br / _bright;
            foreach (int i in user) for (int k = 0; k < 3; k++) _doc.Tris[i].V[k].Rgb = Vector3.Clamp(_doc.Tris[i].V[k].Rgb * f, Vector3.Zero, new(255));
            Changed();
            _bright = br;
        }
        if (ImGui.IsItemDeactivated()) _bright = 100;
        var colour = _doc.Tris[user[0]].V[0].Rgb / 255;
        if (ImGui.ColorEdit3(W("Color of all", "Colore di tutti"), ref colour, ImGuiColorEditFlags.NoInputs))
        {
            BeginChange();
            foreach (int i in user) for (int k = 0; k < 3; k++) _doc.Tris[i].V[k].Rgb = colour * 255;
            Changed();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("128 = texture color as it is (the game multiplies).",
            "128 = colore della texture così com'è (il gioco moltiplica)."));

        ImGui.SeparatorText(T("Depth", "Profondità"));
        bool behind = _doc.Tris[user[0]].Behind;
        if (ImGui.RadioButton(W("True depth", "Vera profondità"), !behind))
        {
            // The triangles themselves, not their indices: keys still reach the
            // view while the warning is open (Delete would shift the indices).
            var list = user.Select(i => _doc.Tris[i]).ToList();
            void Apply()
            {
                PushUndo();
                foreach (var t in list.Where(_doc.Tris.Contains)) t.Behind = false;
                Changed();
            }
            // Core triangles behind the scene only fill voids; with true depth they can cover the original.
            int core = list.Count(t => t.Core && t.Behind);
            if (core > 0) AskCore(core, Apply, T("They switch to \"True depth\": in the 4:3 center they can now cover the original scene.",
                "Passano a \"Vera profondità\": nel centro 4:3 da adesso possono coprire la scena originale."));
            else Apply();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("In front or behind like a real object of the scene.",
            "Davanti o dietro come un oggetto vero della scena."));
        if (ImGui.RadioButton(W("Behind the scene (only fills holes)", "Dietro la scena (tappa solo i buchi)"), behind)) { PushUndo(); foreach (int i in user) _doc.Tris[i].Behind = true; Changed(); }
        if (behind)
        {
            int rank = (int)_doc.Tris[user[0]].Rank;
            ImGui.SetNextItemWidth(130 * S);
            if (ImGui.SliderInt(W("Layer", "Strato"), ref rank, 0, 40))
            {
                BeginChange();
                foreach (int i in user) _doc.Tris[i].Rank = rank;
                Changed();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Among fills behind the scene: lower number = in front.",
                "Tra riempimenti dietro la scena: numero più basso = davanti."));
        }
        bool culled = _doc.Tris[user[0]].Culled;
        if (ImGui.Checkbox(W("Visible only from the front", "Visibile solo dal davanti"), ref culled))
        {
            PushUndo();
            foreach (int i in user) _doc.Tris[i].Culled = culled;
            Changed();
        }

        CoreSection(user);
    }

    // ---- Also in the 4:3 core ----

    (int Count, Action Apply, string Note)? _coreAsk;
    bool _coreAskOpen;

    void CoreSection(List<int> user)
    {
        ImGui.SeparatorText(T("4:3 center", "Centro 4:3"));
        var sky = user.Where(i => L!.MeshByName.TryGetValue(_doc.Tris[i].Mesh, out var m) && m.Backdrop).ToList();
        var ground = user.Except(sky).ToList();
        int core = ground.Count(i => _doc.Tris[i].Core);
        if (ground.Count == 0)
        {
            ImGui.TextDisabled(T("The sky stays only in the bands.", "Il cielo resta solo nelle bande."));
            return;
        }
        ImGui.PushStyleColor(ImGuiCol.Text, core > 0 ? new Vector4(1, 0.6f, 0.2f, 1) : new Vector4(0.7f, 0.7f, 0.7f, 1));
        ImGui.Text(core == 0 ? T("Only in the 16:9 bands (as usual).", "Solo nelle bande 16:9 (come sempre).")
            : core == ground.Count ? T($"In the 4:3 center too: all ({core}).", $"Anche al centro 4:3: tutti ({core}).") : T($"In the 4:3 center too: {core} of {ground.Count}.",
                $"Anche al centro 4:3: {core} di {ground.Count}."));
        ImGui.PopStyleColor();
        if (core < ground.Count)
        {
            if (ImGui.Button(W("Show in the 4:3 center too...", "Mostra anche al centro 4:3...")))
            {
                // The triangles themselves, not their indices (see "Vera profondità").
                var list = ground.Select(i => _doc.Tris[i]).Where(t => !t.Core).ToList();
                AskCore(list.Count, () =>
                {
                    PushUndo();
                    foreach (var t in list.Where(_doc.Tris.Contains)) t.Core = true;
                    Changed();
                }, null);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(T("The game also draws them in the original central part (only in 16:9).\nIt asks you to confirm first.",
                    "Il gioco li disegna anche nella parte centrale originale (solo in 16:9).\nPrima ti chiede conferma."));
        }
        if (core > 0)
        {
            if (core < ground.Count) ImGui.SameLine();
            if (ImGui.Button(W("Only in the bands", "Solo nelle bande")))
            {
                PushUndo();
                foreach (int i in ground) _doc.Tris[i].Core = false;
                Changed();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("Removes these triangles from the 4:3 center: they stay only in the bands.",
                "Toglie questi triangoli dal centro 4:3: restano solo nelle bande."));
            ImGui.TextDisabled(_doc.Tris[ground.First(i => _doc.Tris[i].Core)].Behind
                ? T("Behind the scene: in the center they fill only where the game\ndraws nothing.",
                    "Dietro la scena: al centro riempiono solo dove il gioco\nnon disegna niente.")
                : T("True depth: in the center the game sorts them by distance\namong its own polygons, as if "
                    + "they were its own.",
                    "Vera profondità: al centro il gioco li mette in ordine di\ndistanza tra i suoi poligoni, come se fossero suoi."));
        }
    }

    void AskCore(int count, Action apply, string? note)
    {
        _coreAsk = (count, apply, note ?? "");
        _coreAskOpen = true;
    }

    void CorePopup()
    {
        string title = W("Show in the 4:3 center?", "Mostrare nel centro 4:3?");
        if (_coreAskOpen)
        {
            ImGui.OpenPopup(title);
            _coreAskOpen = false;
        }
        bool open = true;
        if (!ImGui.BeginPopupModal(title, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (!ImGui.IsPopupOpen(title)) _coreAsk = null;
            return;
        }
        if (_coreAsk is not { } ask)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1, 0.6f, 0.2f, 1));
        ImGui.Text(T($"Warning: {ask.Count} triangle{(ask.Count == 1 ? "" : "s")} also in the central 4:3 part.",
            $"Attenzione: {ask.Count} triangol{(ask.Count == 1 ? "o" : "i")} anche nella parte centrale 4:3."));
        ImGui.PopStyleColor();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 34);
        if (ask.Note.Length > 0) ImGui.Text(ask.Note);
        ImGui.Spacing();
        Point(T("The center is the game's original picture: anyone who plays in 16:9 sees what you put there.",
            "Il centro è l'immagine originale del gioco: quello che metti lì lo vede chiunque giochi in 16:9."));
        Point(T("True depth: the game has no depth buffer in the center, it sorts them by AVERAGE distance "
            + "like its own polygons. A large or steep triangle can end up in front of closer walls, Crash "
            + "or crates: many small triangles work better.",
            "Vera profondità: il gioco non ha profondità al centro, li ordina per distanza MEDIA come i suoi poligoni. "
            + "Un triangolo grande o molto inclinato può finire davanti a pareti più vicine, a Crash o alle casse: "
            + "meglio tanti triangoli piccoli."));
        Point(T("Behind the scene: they fill only where the game draws nothing (black or empty holes). This "
            + "is the safest choice.",
            "Dietro la scena: riempiono solo dove il gioco non disegna niente (buchi neri/vuoti). È la scelta più sicura."));
        Point(T("Here in the editor the center uses real depth: in the game the order can differ a little. "
            + "Check in the game from every angle, with Crash nearby.",
            "Qui nell'editor il centro usa la profondità vera: nel gioco l'ordine può essere un po' diverso. "
            + "Controlla in gioco da tutte le angolazioni, con Crash vicino."));
        Point(T("Nothing changes in 4:3. In the editor they are orange.",
            "In 4:3 non cambia niente. Nell'editor sono arancioni."));
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        if (ImGui.Button(W("Yes, show them in the center too", "Sì, mostrali anche al centro")))
        {
            ask.Apply();
            _coreAsk = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button(W("Cancel", "Annulla")))
        {
            _coreAsk = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();

        // Bullet with the text wrapped at the pushed width (BulletText does not wrap).
        static void Point(string text)
        {
            ImGui.Bullet();
            ImGui.Text(text);
        }
    }

    void HiddenSection()
    {
        if (L == null) return;
        int core = _doc.Tris.Count(t => t.Core);
        ImGui.Text(T($"Yours in the 4:3 center too: {core}", $"Tuoi anche al centro 4:3: {core}"));
        if (core > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(W("Select##core", "Seleziona##core")))
            {
                _sel.Clear();
                for (int i = 0; i < _doc.Tris.Count; i++)
                    if (_doc.Tris[i].Core) _sel.Add(Key(Kind.User, i));
                FrameSelection();
            }
            ImGui.SameLine();
            if (ImGui.SmallButton(W("Remove all from the center", "Togli tutti dal centro")))
            {
                PushUndo();
                foreach (var t in _doc.Tris) t.Core = false;
                Changed();
            }
        }
        ImGui.Text(T($"Originals deleted everywhere: {_doc.Removed.Count}",
            $"Originali eliminati ovunque: {_doc.Removed.Count}"));
        if (_doc.Removed.Count > 0 && ImGui.SmallButton(W("Restore all deleted originals",
            "Ripristina tutti gli originali eliminati")))
        {
            PushUndo();
            _doc.Removed.Clear();
            _retailDirty = true;
            Changed();
        }
        ImGui.Text(T($"Originals hidden in the bands: {_doc.Hidden.Count}",
            $"Originali nascosti nelle bande: {_doc.Hidden.Count}"));
        foreach (var h in _doc.Hidden.OrderBy(h => h.Mesh).ThenBy(h => h.Poly).Take(200).ToList())
        {
            ImGui.Text($"{h.Mesh} #{h.Poly}");
            ImGui.SameLine();
            if (ImGui.SmallButton(W($"Select##h{h.Mesh}{h.Poly}", $"Seleziona##h{h.Mesh}{h.Poly}")) && L.MeshByName.TryGetValue(h.Mesh, out var m))
            {
                _sel.Clear();
                _sel.Add(Key(Kind.Retail, _meshBase[m.Index] + h.Poly));
                FrameSelection();
            }
            ImGui.SameLine();
            if (ImGui.SmallButton(W($"Show##h{h.Mesh}{h.Poly}", $"Mostra##h{h.Mesh}{h.Poly}")))
            {
                PushUndo();
                _doc.Hidden.Remove(h);
                _retailDirty = true;
                Changed();
            }
        }
        ImGui.Text(T($"Automatic deleted: {_doc.HiddenRepairs.Count}",
            $"Automatici eliminati: {_doc.HiddenRepairs.Count}"));
        if (_doc.HiddenRepairs.Count > 0 && ImGui.SmallButton(W("Restore all", "Ripristina tutti")))
        {
            PushUndo();
            _doc.HiddenRepairs.Clear();
            _autoDirty = true;
            Changed();
        }
    }

    void StatusBar(ImGuiIOPtr io)
    {
        ImGui.SetNextWindowPos(new Vector2(0, io.DisplaySize.Y - StatusHeight));
        ImGui.SetNextWindowSize(new Vector2(io.DisplaySize.X, StatusHeight));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8, 5));
        ImGui.Begin("##status", Fixed | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar);
        string hover = "";
        if (Decode(_hoverId, out var kind, out int index))
        {
            hover = Describe(Key(kind, index));
            if (_hoverPos.W > 0.5f) hover += $"   ({_hoverPos.X:0}, {_hoverPos.Y:0}, {_hoverPos.Z:0})";
        }
        ImGui.Text(T($"Zone {_zone?.Name ?? "-"}   |   {hover}", $"Zona {_zone?.Name ?? "-"}   |   {hover}"));
        bool longStatus = false;
        if (_status.Length > 0 && _time - _statusTime < (_status.Length > 120 ? 20 : 8))
        {
            ImGui.SameLine(Math.Max(io.DisplaySize.X * 0.55f, ImGui.GetCursorPosX() + 20));
            longStatus = ImGui.CalcTextSize(_status).X > io.DisplaySize.X - ImGui.GetCursorPosX() - 16;
            if (!longStatus) ImGui.TextColored(new Vector4(1, 0.85f, 0.4f, 1), _status);
        }
        ImGui.End();
        ImGui.PopStyleVar();
        if (longStatus)
        {
            // Too long for the bar (warnings): wrapped in a box just above it.
            float width = io.DisplaySize.X * 0.45f;
            ImGui.SetNextWindowPos(new Vector2(io.DisplaySize.X - width - 8, io.DisplaySize.Y - StatusHeight - 4),
                ImGuiCond.Always, new Vector2(0, 1));
            ImGui.SetNextWindowSize(new Vector2(width, 0));
            ImGui.Begin("##longstatus", ImGuiWindowFlags.NoDecoration
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1, 0.85f, 0.4f, 1));
            ImGui.TextWrapped(_status);
            ImGui.PopStyleColor();
            ImGui.End();
        }
    }

    void LeavePopup()
    {
        if (_confirmLeave)
        {
            ImGui.OpenPopup(W("Save changes?", "Salvare?"));
            _confirmLeave = false;
        }
        bool open = true;
        if (ImGui.BeginPopupModal(W("Save changes?", "Salvare?"), ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.Text(T("There are unsaved changes.", "Ci sono modifiche non salvate."));
            if (ImGui.Button(W("Save", "Salva"))) { Save(); LeaveLevel(); ImGui.CloseCurrentPopup(); }
            ImGui.SameLine();
            if (ImGui.Button(W("Do not save", "Non salvare"))) { LeaveLevel(); ImGui.CloseCurrentPopup(); }
            ImGui.SameLine();
            if (ImGui.Button(W("Cancel", "Annulla"))) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
    }

    void LeaveLevel()
    {
        CaptureCursor(false);
        SavePrefs();
        _dirty = false;
        _sel.Clear();
        _screen = Screen.Pick;
        _slots = SaveSlot.All();
    }

    // ---- Thumbnails ----

    byte[] Tile(string meshName, int poly, Vector2 lo, Vector2 hi, out int w, out int h)
    {
        w = Math.Clamp((int)MathF.Round(hi.X - lo.X) + 1, 1, 256);
        h = Math.Clamp((int)MathF.Round(hi.Y - lo.Y) + 1, 1, 128);
        var rgba = new byte[w * h * 4];
        if (L == null || !L.MeshByName.TryGetValue(meshName, out var m) || poly < 0 || poly >= m.PolyCount) return rgba;
        var mat = L.MaterialOf(m, poly);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                ushort t = L.Texel(mat, (int)lo.X + x, (int)lo.Y + y);
                int o = (y * w + x) * 4;
                rgba[o] = (byte)((t & 31) * 8);
                rgba[o + 1] = (byte)(((t >> 5) & 31) * 8);
                rgba[o + 2] = (byte)(((t >> 10) & 31) * 8);
                rgba[o + 3] = (byte)(t == 0 ? 0 : 255);
            }
        return rgba;
    }

    void BrushThumb()
    {
        var b = _brush!;
        string key = $"{b.Mesh}/{b.Poly}/{b.Min}/{b.Max}";
        if (key == _brushThumbKey) return;
        _brushThumbKey = key;
        var rgba = Tile(b.Mesh, b.Poly, b.Min, b.Max, out int w, out int h);
        _brushThumb = _gfx.Thumbnail(_brushThumb, rgba, w, h);
    }

    void SelThumb(List<int> user)
    {
        var t = _doc.Tris[user[0]];
        Vector2 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (int i in user)
            if (_doc.Tris[i].Mesh == t.Mesh && _doc.Tris[i].Poly == t.Poly)
                foreach (var v in _doc.Tris[i].V) { lo = Vector2.Min(lo, v.Uv); hi = Vector2.Max(hi, v.Uv); }
        string key = $"{t.Mesh}/{t.Poly}/{lo}/{hi}";
        if (key == _selThumbKey) return;
        _selThumbKey = key;
        var rgba = Tile(t.Mesh, t.Poly, lo, hi, out int w, out int h);
        _selThumb = _gfx.Thumbnail(_selThumb, rgba, w, h);
    }

    // ---- Overlay over the 3D view ----

    void Overlay()
    {
        var dl = ImGui.GetBackgroundDrawList();
        var min = new Vector2(_view.X, _view.Y);
        var max = min + new Vector2(_view.W, _view.H);
        dl.PushClipRect(min, max, false);
        float coreX0 = _view.X + _view.W * (1 - Camera.CoreFraction) / 2, coreX1 = _view.X + _view.W * (1 + Camera.CoreFraction) / 2;
        dl.AddLine(new(coreX0, min.Y), new(coreX0, max.Y), Col(1, 1, 1, 0.35f), 1);
        dl.AddLine(new(coreX1, min.Y), new(coreX1, max.Y), Col(1, 1, 1, 0.35f), 1);

        Span<Vector3> c = stackalloc Vector3[3];
        Span<Vector2> s = stackalloc Vector2[3];
        int drawn = 0;
        Span<Vector3> clipped = stackalloc Vector3[4];
        var screen = new Vector2[4];
        foreach (var key in _sel)
        {
            if (++drawn > 6000) break;
            if (!Corners(key, c)) continue;
            // Cut at the near plane: long skirts run past the camera.
            int n = 0;
            float near = Camera.Near + 1;
            for (int k = 0; k < 3; k++)
            {
                var a = c[k];
                var b = c[(k + 1) % 3];
                float da = _cam.Depth(a) - near, db = _cam.Depth(b) - near;
                if (da >= 0) clipped[n++] = a;
                if ((da >= 0) != (db >= 0)) clipped[n++] = a + (b - a) * (da / (da - db));
            }
            if (n < 3) continue;
            bool ok = true;
            for (int k = 0; k < n && ok; k++) ok = _cam.Project(clipped[k], _view, out screen[k]);
            if (!ok) continue;
            uint fill = KindOf(key) == Kind.User ? Col(0.3f, 1, 0.3f, 0.22f) : Col(1, 0.9f, 0.2f, 0.25f);
            dl.AddConvexPolyFilled(ref screen[0], n, fill);
            dl.AddPolyline(ref screen[0], n, Col(1, 0.9f, 0.2f, 0.95f), ImDrawFlags.Closed, 2f * _ui);
        }

        if (_tool == Tool.Select && _sel.Count > 0 && !TwinPicking) DrawGizmo(dl);
        if (_tool == Tool.Sculpt && _view.Contains(ImGui.GetIO().MousePos)) SculptOverlay(dl);
        if (_tool == Tool.Bridge) BridgeOverlay(dl);
        BridgePieceOverlay(dl);
        TwinOverlay(dl);
        if (_tool == Tool.Vertex)
        {
            // Only the vertices of the loaded area (as for picking): the rest of the level
            // would float as dots in the sky.
            var loaded = _drawMeshes.Select(m => m.Name).ToHashSet();
            foreach (var t in _doc.Tris)
                if (loaded.Contains(t.Mesh))
                    foreach (var v in t.V)
                        if (_cam.Project(Shown(t, v.Pos), _view, out var p)) dl.AddCircleFilled(p, 3.5f, Col(1, 0.85f, 0.1f, 0.9f));
            if (_hoverVertex is { } hv && _cam.Project(Shown(_doc.Tris[hv.Tri], _doc.Tris[hv.Tri].V[hv.K].Pos), _view, out var hp))
                dl.AddCircle(hp, 8, Col(1, 1, 1), 0, 2);
        }
        if (_tool is Tool.Quad or Tool.Triangle)
        {
            var mouse = ImGui.GetIO().MousePos;
            Vector2? prev = null;
            foreach (var p in _points)
                if (_cam.Project(p, _view, out var sp))
                {
                    dl.AddCircleFilled(sp, 5, Col(0.3f, 1, 0.4f));
                    if (prev is { } pv) dl.AddLine(pv, sp, Col(0.3f, 1, 0.4f), 2);
                    prev = sp;
                }
            var target = _pointPreview is { } pp && _cam.Project(pp, _view, out var ss) ? ss : mouse;
            if (prev is { } last && _view.Contains(mouse)) dl.AddLine(last, target, Col(0.3f, 1, 0.4f, 0.6f), 1.5f);
            // Where the next click puts its point.
            if (_view.Contains(mouse)) dl.AddCircleFilled(target, 5 * _ui, Col(1, 0.6f, 0.1f, 0.95f));
        }
        if (_snapHit is { } snap && _cam.Project(snap, _view, out var sn))
            dl.AddCircle(sn, 9, Col(0.2f, 1, 1), 0, 2.5f);
        if (_drag == DragMode.Box)
        {
            var mouse = ImGui.GetIO().MousePos;
            var a = Vector2.Min(_dragStart, mouse);
            var b = Vector2.Max(_dragStart, mouse);
            dl.AddRectFilled(a, b, Col(0.3f, 0.6f, 1, 0.15f));
            dl.AddRect(a, b, Col(0.4f, 0.7f, 1, 0.9f));
        }
        if (_tool == Tool.Eyedropper)
            dl.AddText(ImGui.GetIO().MousePos + new Vector2(14, 10), Col(1, 0.9f, 0.3f), T("eyedropper", "contagocce"));
        dl.PopClipRect();
    }
}
