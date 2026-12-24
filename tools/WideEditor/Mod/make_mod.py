"""Collects the editor's sources as a mod folder, ready for mods/ or for the pack command.

    python tools/WideEditor/Mod/make_mod.py <folder>

Writes <folder>/matteo842.wide-editor. Only source code and texts: no game data.
"""
import shutil
import sys
from pathlib import Path

MOD = Path(__file__).resolve().parent
EDITOR = MOD.parent


def main() -> None:
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    out = Path(sys.argv[1]) / "matteo842.wide-editor"
    if out.exists():
        # Never a folder that is something else.
        if not (out / "ModEntry.cs").is_file():
            sys.exit(f"{out} exists and is not this mod")
        shutil.rmtree(out)
    out.mkdir(parents=True)
    files = [f for f in sorted(EDITOR.glob("*.cs")) if f.name != "Program.cs"]
    files += [MOD / "ModEntry.cs", MOD / "mod.json", MOD / "README.md"]
    for f in files:
        shutil.copyfile(f, out / f.name)
    print(f"{len(files)} files -> {out}")


if __name__ == "__main__":
    main()
