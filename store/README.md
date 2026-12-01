# Mod store index

`store/index.json` is the list the launcher's mod store shows. It holds **metadata only**:
names, versions, links and checksums. This repository never hosts mod files. Every
download URL points at the mod author's own GitHub release (or another `https://` URL
the author controls).

The launcher reads the file from
`https://raw.githubusercontent.com/Matteo842/CrashBandicoot-Launcher/main/store/index.json`
unless `StoreIndexUrl` in `settings.json` names another URL (or a local file path, handy
when testing an entry before opening a pull request).

Authors: see [docs/MOD_STORE_AUTHORS.md](../docs/MOD_STORE_AUTHORS.md) for how to make,
pack, host and submit a mod.

## Rules for entries

- Only mods made of the author's own work: C# code, textures/audio the author drew,
  recorded or generated. **No game data**: no disc files, dumps, captures, ripped
  textures, ripped audio or anything derived from them. Disc overlay mods that
  redistribute game files are not listed.
- Every entry must carry `"noGameData": true`. The launcher ignores entries without it.
- Download URLs must be `https://`. The file must be a `.zip` made with
  `CrashBandicoot.ModTools pack`, and its `sha256` and `size` must match exactly:
  the launcher deletes a download whose checksum or size differs.
- `id` must equal the `id` in the mod's `mod.json`.
- A released version's file never changes. To fix a mod, publish a new version
  and add it to `versions`.

## Format (schemaVersion 1)

```json
{
  "schemaVersion": 1,
  "mods": [
    {
      "id": "example-mod",
      "name": "Example Mod",
      "author": "your-github-name",
      "description": "One or two sentences shown in the store.",
      "category": "gameplay",
      "kind": "code",
      "homepage": "https://github.com/you/example-mod",
      "iconUrl": "https://github.com/you/example-mod/raw/main/icon.png",
      "screenshots": [],
      "noGameData": true,
      "versions": [
        {
          "version": "1.1.0",
          "minLauncher": "3.0",
          "dependencies": [],
          "changelog": "Fixes the spin timing.",
          "downloads": [
            {
              "platforms": [],
              "url": "https://github.com/you/example-mod/releases/download/v1.1.0/example-mod-1.1.0.zip",
              "sha256": "64 lowercase hex characters",
              "size": 12345
            }
          ]
        }
      ]
    }
  ]
}
```

### Top level

| Field | Type | Required | Meaning |
|-------|------|----------|---------|
| `schemaVersion` | integer | yes | Format version. This document describes `1`. A launcher refuses an index with a higher number and asks the user to update. |
| `mods` | array | yes | One object per mod. Order does not matter; the launcher sorts by name. |

### Mod

| Field | Type | Required | Meaning |
|-------|------|----------|---------|
| `id` | string | yes | Same as `mod.json` `id`. Letters, digits, `.`, `_`, `-`; starts with a letter or digit; at most 64 characters. Installed to `mods/<id>/`. |
| `name` | string | yes | Display name. |
| `author` | string | yes | Author name (GitHub user name is fine). |
| `description` | string | no | Short text shown in the store. |
| `category` | string | no | `gameplay`, `textures`, `audio`, `qol`, `tools`, ... Default `gameplay`. |
| `kind` | string | no | `code` (contains C#) or `assets` (no C#). Default `code`. The launcher warns that `code` mods run code on the user's machine. |
| `homepage` | string | no | `https://` page of the mod (repository, thread). |
| `iconUrl` | string | no | `https://` image, square, small. |
| `screenshots` | string[] | no | `https://` images. Only screenshots the author has the right to share. |
| `noGameData` | bool | yes | Must be `true`: the author states the files contain no game data. |
| `versions` | array | yes | One or more released versions, any order. |

### Version

| Field | Type | Required | Meaning |
|-------|------|----------|---------|
| `version` | string | yes | `major.minor.patch`, optional `-prerelease`. Compared numerically. |
| `minLauncher` | string | no | Oldest launcher version that runs this version, e.g. `3.0`. Default: any. |
| `dependencies` | string[] | no | Ids of other store mods this version needs. Installed first, automatically. |
| `changelog` | string | no | Short text for the update prompt. |
| `downloads` | array | yes | One or more files. |

### Download

| Field | Type | Required | Meaning |
|-------|------|----------|---------|
| `platforms` | string[] | no | Any of `windows`, `linux`, `macos`, `android`. Empty or missing = all platforms. Use several downloads only when a mod truly differs per platform. |
| `url` | string | yes | `https://` URL of the `.zip`. Redirects (GitHub releases) are fine. |
| `sha256` | string | yes | SHA-256 of the zip, 64 hex characters. |
| `size` | integer | yes | Exact size of the zip in bytes. At most 1 GiB. |

### How the launcher picks a version

1. It drops versions whose `minLauncher` is newer than the running launcher, and
   versions with no download for the current platform.
2. It offers the highest remaining `version`. If nothing remains, the mod shows as
   incompatible.
3. An installed mod shows "update available" when that version is higher than the
   one in its install receipt (`mods/.store/<id>.json`).

Mods the user copied into `mods/` by hand are never changed or removed by the store.
