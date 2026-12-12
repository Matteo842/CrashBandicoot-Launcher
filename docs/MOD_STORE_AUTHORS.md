# Publishing a mod in the store

The launcher's mod store is a list of links. This project does **not** host your mod:
you keep the file on your own GitHub release, and the store index
([store/index.json](../store/index.json)) only holds its name, version, link and checksum.

## The one rule: no game data

Your mod must contain **only your own work**: C# code you wrote, textures you drew or
generated, sound you recorded or made. It must **not** contain anything that comes from
the game disc or from the game running:

- no disc files or images (`.bin`, `.cue`, `.iso`, `.chd`, `.nsf`, `.nsd`, `.str`, `.xa`),
- no ripped or dumped textures, models, sounds or music, and nothing edited from them,
- no `captures/` or `dumps/` output, no `disc/` overlay folder.

Crash Bandicoot belongs to its owners. If the store listed game files, the whole project
could be taken down. Mods that replace disc files (disc overlay mods) are therefore not
listed. The `pack` command refuses the file types above, and the launcher refuses to
install a zip that contains them. Every index entry carries `"noGameData": true`: by
submitting, you state that this is true.

## 1. Make the mod

A mod is a folder with a `mod.json`:

```json
{
  "id": "my-mod",
  "name": "My Mod",
  "version": "1.0.0",
  "author": "your-github-name",
  "dependencies": []
}
```

- `id`: letters, digits, `.`, `_`, `-`; starts with a letter or digit; at most 64 characters.
  It never changes after the first release. The store installs to `mods/<id>/`.
- `version`: `major.minor.patch`. Raise it for every release.
- `dependencies`: ids of other store mods yours needs. The store installs them first.

Put C# files (`*.cs`) next to `mod.json`; see the sample mods in `examples/mods/`.
`CrashBandicoot.ModTools scaffold --id my-mod` creates an empty folder to start from.
Test it by copying the folder into `mods/` next to the game and enabling it in the
launcher's Mods page.

## 2. Pack it

```
CrashBandicoot.ModTools pack --mod path/to/my-mod
```

This writes `my-mod-1.0.0.zip` and prints its size and `sha256`. Packing is
deterministic: the same files always give the same zip and the same checksum. Hidden
files, `bin/`, `obj/` and `.git/` are left out; game-data files stop the pack.

## 3. Host it on your own GitHub release

1. Make a public repository for your mod (source code there is welcome, it lets
   people check what the mod does).
2. Create a release, for example tag `v1.0.0`, and attach `my-mod-1.0.0.zip`.
3. Copy the asset's download link. It looks like
   `https://github.com/<you>/<repo>/releases/download/v1.0.0/my-mod-1.0.0.zip`.

Never replace the file of a published release: the checksum in the index would stop
matching and the launcher would refuse the download. Publish a new version instead.

## 4. Make the index entry

```
CrashBandicoot.ModTools index-entry --zip my-mod-1.0.0.zip ^
    --url https://github.com/<you>/<repo>/releases/download/v1.0.0/my-mod-1.0.0.zip ^
    --description "What the mod does, in one or two sentences." ^
    --category gameplay --homepage https://github.com/<you>/<repo>
```

Options: `--category` (`gameplay`, `textures`, `audio`, `qol`, `tools`), `--homepage`,
`--icon <https url>`, `--min-launcher 3.0` (oldest launcher your mod runs on),
`--changelog`, `--platforms windows,linux,macos,android` (leave out = all platforms),
`--author`. The command prints a JSON object.

You can check the entry locally before submitting: put it in a copy of
`store/index.json` and set `"StoreIndexUrl": "C:/path/to/index.json"` in the game's
`settings.json`. The launcher then lists and installs from your copy. Set it back to
`""` afterwards.

## 5. Submit

Open a pull request to this repository that edits only `store/index.json`:

- new mod: add the printed object to the `mods` array;
- new version of your mod: add the object inside `versions` of the printed entry to
  your mod's `versions` array (keep older versions; launchers that are too old for the
  new one still get the old one).

In the pull request, link the mod's source and say in one line what it does. The
maintainer checks the entry and the no-game-data rule, not every line of code: users see
a notice that store mods are third-party and that C# mods run code on their computer.

The index format is described in [store/README.md](../store/README.md).
