// Crash Bandicoot 16:9 editor: pick a level, then fix the widescreen side bands by hand
// (copy/move/rotate scenery triangles, draw new textured quads, hide polygons).
// Saves RecompOne.Runtime/WideEdits/level_NN.json, which the game embeds and, when a
// copy sits next to the built game, reloads live.
WideEditor.App.Run(args);
