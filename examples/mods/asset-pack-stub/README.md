# Asset Pack Stub

Declarative (no C#) asset pack via `mod.json` → `assets`. Synthetic checkers only — **no game art**.

```
asset-pack-stub/
  mod.json
  textures-hd/0000000000000000.png   # HD texture pack (assets.hdTextures)
  textures/demo_tile_a.png           # VRAM-Load replace (assets.textures)
  textures/demo_tile_b.png
```

**HD textures** (`assets.hdTextures`) are the way to retexture real Crash art: files in
`textures-hd/` are named by the hash of the texture they replace, at any integer scale.
Real names come from your own in-game dump (Dev Menu → Mods → Dump textures, written to
`dumps/textures/<game>/`). The all-zero name here is a placeholder that matches nothing,
so this stub shows the layout without changing the game. Never put dumped images in a mod:
paint your own. See docs/MODDING.md, "HD textures (draw-time)".

**VRAM-Load replace** (`assets.textures`) only fits 16-bit direct-colour uploads; Crash's
4/8-bit texture pages cannot be retextured that way.

When `assets` is present, only listed files register (no folder scan). First mod in load order wins per catalog id / texture hash — this stub loads before `texture-replace-stub` alphabetically, so it usually owns `demo_tile_*`.

Optional folders for later packs: `audio/<id>.wav` (schema in docs; WAV→SPU not wired), `disc/<ISO-path>` (use `assets.disc` or legacy scan without `assets`).

`gen-stub-pngs.ps1` regenerates every PNG here from code.
