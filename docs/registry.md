# GitHub mod registry

The default catalog is [brasky/gladius-mod-manager](https://github.com/brasky/gladius-mod-manager).
The manager reads `index.json` from the root of each enabled registry’s public `main` branch
at startup and on refresh. The index lists each mod's newest version; the full version list is in
the mod's own file, `mods/<id>.json`, which the manager downloads when you open a mod's details. The catalog loads in the background. Local and installed mods
remain usable when GitHub is unavailable.

## Players

**Browse** shows local and online mods together. Filter by source or search by name, ID,
author or description. Select a card to review its source and choose **Download and install**.
Cards use the author's thumbnail when available and otherwise show a generated landscape.

Open **Settings → Mod registries** and choose **Add registry** to add a public GitHub URL or
`owner/repo`. Enable or disable each registry individually. The built-in registry can be disabled
but cannot be removed. The CLI and desktop share these settings. When upgrading, only the
previously active source is enabled. Trust every enabled curator to review listings and updates.

```powershell
gmm registry
gmm registry add curator/catalog
gmm registry disable curator/catalog
gmm registry enable curator/catalog
gmm browse --online
gmm install author/repo:my-mod@1.2.0 --online
gmm updates
gmm update --all
gmm update my-mod
```

These repository names and versions are examples. A plain `gmm install <id>` uses a local
folder. Add `--online` to select a registry release.

## Versions and sources

The author repository and mod ID together identify an online mod. Equivalent releases from
multiple registries share a listing. Every version a registry offers can be installed: select one
in the details panel, or append `@version` to the CLI selector. Withdrawn versions aren't offered,
but copies already installed keep working. Different repositories publishing the same ID have separate
listings. Only one can occupy that ID in the installed game. To change publishers, confirm
the replacement in the desktop app or use `gmm install owner/repo:id --online --replace`.

**Updates** checks at startup and on refresh. Nothing installs automatically. The manager
compares the installed version with the registry using SemVer precedence. Stable installations
skip prerelease updates. Only a newer version from the same author repository is eligible.
The Updates badge counts eligible updates. The desktop app asks you to confirm every update,
and the CLI updates only when you run `gmm update`.

An ambiguous source, invalid version, or changed files at the same version requires review.
Local folders have no verified online identity. Review matching IDs before explicitly replacing
a local copy. Missing sources never uninstall mods. If a registry is offline, the other catalogs
remain available and the manager reports the partial check.

**Update all** verifies every selected download and saved choice before one installer run.
The manager checks that the selected releases still match before applying them. Load order and
compatible settings carry forward. A setting removed or changed by the author may require
resetting that mod's settings first. Full installation and recovery rules still apply.

## Author metadata

Add optional top-level fields to `mod.toml` before any settings tables. For example,

```toml
category = "Quality of Life"
changelog = "Added a fourth speed option and fixed a scene transition."
```

Use a short category such as Gameplay, Visuals, Interface, Audio or Quality of Life.
Place an optional `thumbnail.png` beside the manifest (up to 2048 pixels per side).
The manager fetches the preview at the listed commit and checks its digest before displaying it.
Use original artwork you have permission to distribute.

## Publish a catalog

For individual mods, see [Register a mod or publish an update](publishing.md).

A registry is a public GitHub repository with this layout on `main`:

| Path | Contents |
|---|---|
| `mods/<id>.json` | One file per mod: its ID, author repository and every published version, newest first, plus an optional `withdrawn` list. The source of truth. |
| `index.json` | Generated. Each mod's newest offered version. Never edit it by hand. |
| `.github/workflows/verify-registry.yml`, `.github/scripts/verify_registry.py` | The check that runs on pull requests and rebuilds the index after merge. Copy both from the default registry. |

1. Have mod authors publish their files in their own public GitHub repositories.
   A mod can be at the repository root or inside a folder, including a monorepo.
2. Add a version from the exact files at a reviewed commit. The following PowerShell example
   assumes a clean author checkout with the mod in `mods/my-mod`, and the registry cloned at
   `$registry`. For a mod at the root, use `.` as the local directory and omit the final folder argument.

```powershell
$commit = git rev-parse HEAD
gmm registry publish $registry mods/my-mod author/repo $commit mods/my-mod
gmm registry verify $registry my-mod
```

3. Commit only the changed `mods/<id>.json` and open a pull request. The workflow checks every mod
   file and downloads each version of the changed ones at its pinned commit. After merge, it rebuilds
   `index.json` and commits it. Run `gmm registry index $registry` to rebuild it yourself.
4. `gmm registry check $registry` checks every mod file locally. `gmm registry verify $registry`
   downloads every offered version into a temporary folder. Neither installs anything. Check line
   endings if local hashes differ from GitHub: generate from a clean checkout without automatic
   line-ending conversion.

Each ID belongs to one author repository within a registry: `publish` refuses versions of an
existing ID from another repository. To retire a release, `gmm registry withdraw $registry <id> <version>`
keeps it on record but stops offering it. Protect `main`, require the check to pass and use
[CODEOWNERS](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/customizing-your-repository/about-code-owners)
to route changes to each `mods/<id>.json` file to its author for review.

## Review a pull request

The pull request check proves the listing is well formed and that every file downloads with the listed
hash. It can't tell you whether the mod works or is safe. To try it before merging, check the pull
request out in your clone of the registry and install from that folder:

```powershell
gh pr checkout 12
gmm install their-mod-id --registry .
gmm install their-mod-id@1.1.0 --registry .   # a specific version
```

`--registry` reads `mods/<id>.json` from the folder instead of the published index, then downloads and
verifies the files at the pinned commit exactly like `--online`. Add `--replace` to swap out a copy
installed from somewhere else. When you're done, uninstall the mod, or use **Settings → Restore Original
Game**, and switch the clone back with `git checkout main`.

## Trust and limits

Anyone with write access to the registry can change both the pinned commit and its hashes.
Protect the default branch, require review of changes and check ownership on updates.
Review the actual patches, including game scripts and replacement data. A checksum establishes
that you got the listed bytes. It cannot establish that a mod is harmless. The index uses
GitHub HTTPS and has no independent signature or rollback protection.

GitHub [documents why branch and tag references can move and archive compression can change](https://docs.github.com/en/repositories/working-with-files/using-files/downloading-source-code-archives#stability-of-source-code-archives).
Each listing specifies a public repository, full 40-character commit, optional subfolder
(`folder` is an empty string for the root), and a map from relative paths to SHA-256 digests.
The client requests individual files from raw.githubusercontent.com. It follows no redirects,
runs no build steps and extracts no archives. Deleted commits or unavailable repositories can
prevent new installations. Keep the author's repository public.

Version 1 supports `mod.toml`, `thumbnail.png`, `patches/*.toml` and `files/` replacements. Native patches
are excluded. Paths use simple ASCII names with letters, digits, spaces, underscores, periods
and hyphens. The manager sets no limit on file sizes, file counts, versions or the number of mods.
GitHub itself refuses files over 100 MB, and the manager cancels a download only if GitHub sends
nothing for two minutes. Git LFS downloads and private repositories are unsupported.

Verified folders and source metadata are retained under
`%LOCALAPPDATA%\GladiusModManager\downloads` for offline use. The installer rechecks the cached
content on subsequent builds. Uninstall keeps the cache but clears the mod's settings. Removing a listing
from the registry does not uninstall existing copies.
