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
  the launcher's **Mods → Create** page or `CrashBandicoot.ModTools pack`, and its `sha256`
  and `size` must match exactly: the launcher deletes a download whose checksum or size differs.
- `id` and `author` must equal those in the mod's `mod.json`. For a new mod, `author` is the
  GitHub account that holds the release and `id` starts with that account and a dot
  (`some-one.my-mod`). The checks enforce it, so ids cannot clash and authors cannot be faked.
- A released version's file never changes. To fix a mod, publish a new version
  and add it to `versions`.

## Takedown requests

If you own rights to something a listed mod contains, open an
[issue](https://github.com/Matteo842/CrashBandicoot-Launcher/issues/new) in this repository
that names the mod and the content. The entry is removed and the mod is withdrawn
(see below) while the request is looked at. The files are not hosted here: to have a file
itself deleted, contact the author of the mod or GitHub, where the release is.

Problems that would put users at risk (a mod that does harm) can be reported the same way.

## How entries are added

- With the [Submit a mod](https://github.com/Matteo842/CrashBandicoot-Launcher/issues/new?template=submit-mod.yml)
  form. `.github/workflows/store-submit.yml` checks it, writes the entry and prepares a pull request.
- With a pull request that edits `store/index.json`. `.github/workflows/store-validate.yml` checks it.

Both use `CrashBandicoot.ModTools validate-index`: format, unique ids, versions, checksum and
size of every new zip, the installer's own zip checks, `mod.json` against the entry, `details`
against the `README.md` of the newest version, released versions unchanged, downloads still on
the same GitHub account. A maintainer reads the `CHECK` lines (images, sounds, calls such as
`Process.Start`, links in the `README.md`) and merges. The checks do not
prove that a mod is harmless or free of game data.

## Withdrawing a mod

Add an object to the top-level `blocked` array (and remove the entry from `mods` if nothing
of it may stay listed):

```json
"blocked": [
  { "id": "example-mod", "reason": "Contained game files." },
  { "id": "other-mod", "sha256": ["64 hex characters"], "reason": "1.0.0 damaged saves. Update to 1.0.1." }
]
```

- Without `sha256` the whole mod is withdrawn; with it, only those files are.
- The launcher hides a withdrawn mod and does not install it. If the store installed it
  earlier, the launcher turns it off, shows `reason` to the user, and the game does not load
  it. The files stay until the user uninstalls the mod.
- Launchers check when they start, if the store is on and has installed something. The last
  list is kept in `mods/.store/cache/blocked.json`, so it also works offline.
- Mods the user copied into `mods/` by hand are never affected.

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
      "details": "## How to use\n\nHold **R2** to spin.",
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
| `blocked` | array | no | Withdrawn mods: `id`, `reason` and optionally `sha256` (array). See "Withdrawing a mod". |

### Mod

| Field | Type | Required | Meaning |
|-------|------|----------|---------|
| `id` | string | yes | Same as `mod.json` `id`: GitHub account, dot, mod name. Letters, digits, `.`, `_`, `-`; starts with a letter or digit; at most 64 characters. Installed to `mods/<id>/`. |
| `name` | string | yes | Display name. |
| `author` | string | yes | GitHub user name of the account that holds the release. |
| `description` | string | no | Short text shown in the store. |
| `details` | string | no | Long description, shown as "How to use" on the details page. A copy of the `README.md` in the zip of the newest version (its first download), at most 6,000 characters. Missing when that zip has no `README.md`. Line ends are `\n`, tabs are four spaces, no blank lines at the start and end; `index-entry` prints it in this form. See [How to use](../docs/MOD_STORE_AUTHORS.md#how-to-use-the-readmemd). |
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
