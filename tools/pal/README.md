# PAL (SCES-00344) porting tools

Tools used to bring the European disc up on the NTSC-U recomp. No game data is
kept here: the executables, the generated sources, screenshots and logs live in
the git-ignored work folder `artifacts/pal`.

Set up the work folder once:

```sh
mkdir -p artifacts/pal && cp -r tools/pal/* artifacts/pal/
cd artifacts/pal
mkdir -p eu us
dotnet run --project dump -- "../../Crash Bandicoot (Europe, Australia).cue" eu
dotnet run --project dump -- "../../Crash Bandicoot (USA).chd" us
```

All scripts run from `artifacts/pal`.

| File | What it does |
| --- | --- |
| `scripts/match.py` | USA→EU function map (jal targets + masked-immediate signatures) and data map (lui pairs). Writes `map.json`. |
| `scripts/callsite.py` | Refines the function map: a call at the same instruction of a matched function names the same callee. |
| `scripts/imap.py` | Instruction-level USA→EU address map; `imap.py in.patch out.patch` translates a patch. |
| `scripts/fuzzy.py`, `site.py`, `mdis.py` | Fuzzy function match, call-site lookup, capstone disassembler (`mdis.py eu 8001BB30 20`, `mdis.py us callers 800439A4`). |
| `scripts/gen_pal_post.py` | EU post-pass: translated USA hunks that still match + EU decompressor Duff switches. |
| `scripts/jrtables.py` | Generic: every `jr reg` into a table of `b target` becomes a C# `switch` (plus the fall-through entry). |
| `CrashBandicoot.pal.json` | Recompiler config for the EU exe: HLE SDK names at EU addresses, no FramePacing hooks; only `PalHooks.PreNsInit` at EU NsInit `80015FFC` (Dev Menu warp). Keep in sync with `CrashBandicoot.Launcher/Recomp/CrashBandicoot.pal.json`, and bump `DiscRegion.PalBuild` whenever that file or `main.cs.pal.patch` changes (forces the PAL recompile). |
| `boot/` | Harness: `recomp`, `post <patch> <geomDelta>`, `compile`, `run <secs> [t:btn[:dur]]...`; `PAL_LEVEL=n` boots a level directly (hooks EU NsInit `func_80015FFC`). |
| `scripts/build_eu.sh` | recomp → post-passes → compile. |
| `scripts/runshot.sh`, `shot.ps1` | Run with screenshots (the window is made topmost while shooting). |
| `scripts/sweep.sh`, `sheet.py` | Every level back to back, crash summary in `sweep/results.txt`, contact sheet. |

The geom fix is `PostPassApplier.Apply(..., geomDelta: 0x2C0)`: the EU lightning/fx
geom routines are the USA ones moved up by 0x2C0.
