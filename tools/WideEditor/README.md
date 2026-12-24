# 16:9 editor (WideEditor)

*[Italiano](README.it.md)*

Graphical editor to fix the holes in the 16:9 side bands by hand.

Start it with a double-click on `editor.bat` in the main folder (builds and opens the editor),
or run `tools/WideEditor/bin/Release/net10.0/WideEditor.exe`.
The disc comes from the launcher's settings (`CdPath`). Levels are read from your own disc
while the editor runs; no game data is saved.

## What it saves

`RecompOne.Runtime/WideEdits/level_NN.json` (goes into the game at the next build) and a copy in
`CrashBandicoot.Launcher/bin/<Release|Debug>/net10.0-windows/WideEdits/`: a running game reads it
again within half a second of saving, without a restart.

For each mesh of the level:

- `triangles`: your triangles, with the texture of a polygon of the same mesh (`poly`), absolute
  positions, UVs inside the texture page (V 0-127), colors (128 = neutral);
  `behind` = drawn behind the scene (only fills holes), otherwise true depth;
- `hidden`: original polygons not drawn in the 16:9 bands;
- `hiddenRepairs`: automatic repairs switched off (polygon + center of the triangle).

`FramePacing.NativeWideUserEdits.cs` reads it. A triangle shows only when its mesh is drawn
(the camera's zone + neighbor zones), as in the editor with "As in the game".

## Interface

Like Photoshop: at the top the menu (File, Edit, Selection, View, Language, Help) and the options
bar (level, save, undo/redo, snap, grid, what can be selected, options of the active tool); on the
left the strip of tool icons with the brush below it (click = eyedropper); on the right the panels
Tool, View, Camera, Selection. Hover over an icon for its name and explanation. The icons come from
the Windows font `segmdl2.ttf`; without that font the editor uses its own drawings (`IconArt.cs`).

## Language

English or Italian, from the Language menu or the start screen. New users get English; whoever used
the editor when it was only in Italian keeps Italian. In the code every text stands next to its
translation: `T("Save", "Salva")`, or `W(...)` for the labels of buttons and other widgets
(`Lang.cs`). `dotnet run --project tools/WideEditor.TextCheck` finds texts missing in one
language. Saved files do not depend on the language.

## As a mod

`python tools/WideEditor/Mod/make_mod.py <folder>` collects the same sources as the mod
`matteo842.wide-editor`. The launcher compiles it like any code mod and runs the editor in a second
process of its own program (`IModTool`), so nothing but source code is in the zip. With the mod on,
press **Open** in the launcher (Mods > Installed), or hold F12 in a level to open the editor at that
camera. The mod does not use the repository: the disc
comes from the launcher's settings and changes are saved in `WideEdits/` next to the game, starting
from the ones built into the game. File > "Back to the changes built into the game", then Save, removes a
level's own file. American disc only (NTSC-U).

## Controls

- Right-drag: look around (W A S D Q E to fly, Shift fast).
- Wheel: forward/back toward the mouse. Middle-drag: pan the view.
- Left click: select; drag on empty space: box. Ctrl+click adds or removes, Shift+click adds, Alt+box removes.
- Right-click without dragging: menu (duplicate, delete, rotate, mirror, texture, depth...).
- Gizmo on any selection: W moves (arrows, small squares = planes, center square = screen),
  E rotates (rings, step in degrees), R scales. Dragged automatic triangles become yours; originals
  are copied (the original stays). Alt+drag: moves a copy. Snaps to vertices.
- Ctrl+Z / Ctrl+Y / Ctrl+S / Ctrl+D (copy) / Del / F (frame selection) / L (select linked) / Esc.

## Terrain and clean-up

- **Extend the edge** (Selection panel > Terrain, or right-click): the free edges of the selection
  continue with new cells as big as the one behind them, mirrored texture, height that continues,
  fades out or stays flat. By default only toward the bands (left and right). Skips the edges of
  inner holes, lone triangles and rows that would end up over other geometry (so first delete the
  automatic triangles covering that edge).
- **Bridge between two pieces** (Selection > Bridge, or right-click): select both pieces together
  (or mark piece A first) and press "Create bridge": it fills the space between the facing edges,
  attached to all their vertices, with curved (follows the slopes) or straight height and the texture
  of the brush or of piece A, mirrored cell by cell. **Bridge tool (click the vertices)**: click the
  vertices of edge A in a row, Enter, click the vertices of edge B, Enter (Backspace removes the
  last one, Esc starts over).
- **Sculpt terrain** (tool): hold on your triangles to raise, lower, smooth or flatten them (height
  only). Touched automatic triangles become yours; vertices attached to originals stay still.
  Ctrl = invert, Shift = smooth, Ctrl+wheel = radius.
- **Complete from twin** (Selection > Complete from twin, or right-click): select the cut model
  (click, then L) and press "Find the twin". It looks in the whole level for another copy of the
  same model (same textures and shape, moved, rotated or mirrored): the twin in blue, and in light
  green its triangles that the piece is missing, already in the right place. Then put the puzzle
  together: while the preview is open **only the green pieces** can be clicked. Click = choose or
  unchoose the square (white under the mouse, solid green when chosen), double-click or Alt = the
  whole piece with that texture, box = choose those inside (Alt = remove). < > goes through the
  other twins (chosen pieces stay: you can take them from several twins), "Go to the twin" / "Back
  to the piece" move the camera, "search range" limits the green. Enter or "Add the N chosen"
  creates them as yours (one group, selected); Esc closes.
  "Only where missing, around the selection" (on by default): finds the open edges (orange) around
  the selected vertices and offers only the pieces attached to those edges (and those attached to
  them); twins that add nothing there disappear from the list.
- **Select linked (L)**: adds everything attached (yours with yours, automatic of the same mesh,
  originals within their mesh). **Automatic of the mesh**: all of them at once.
- **Box select through** (Selectable): the box also takes what is behind.
