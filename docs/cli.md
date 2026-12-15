# Command-line guide

[Build GMM](../README.md#install) first. In PowerShell, add the CLI to the current session.

```powershell
$env:Path = "$env:LOCALAPPDATA\GladiusModManager\bin;$env:Path"
```

## Online mods

In **Browse**, filter **All sources** to **Online**, or run `gmm browse --online` and
`gmm install <id> --online`. The [GitHub registry](registry.md) defaults to
`brasky/gladius-mod-manager`. Its [index](../index.json) lists published mods, such as
[Empower Anywhere](https://github.com/brasky/gladius-empower-anywhere). Use **Settings → Mod registries** to enable multiple catalogs.
Authors host their files. Each listing pins a commit and file hashes.

### Updates

The manager checks enabled registries on startup and refresh. Review **Updates** or use
`gmm updates`, then choose a release or run `gmm update --all`. Nothing updates until you
confirm it. Only newer releases with a matching author repository
and ID qualify for batch updates. See [versions and sources](registry.md#versions-and-sources)
for conflicts, local folders and release selection.

## Quick CLI workflow

```powershell
gmm browse D:\Mods
gmm install D:\Mods\my-mod
gmm settings my-mod
gmm set my-mod speed 4
gmm list
gmm launch
```

Close Gladius before running `gmm uninstall my-mod` or `gmm restore`. The CLI looks
for the default Windows installation. Specify `--game <DefaultPackage>` for another location.
While a mod is installed, its ID resolves to its folder. Keep the source folders available.
Uninstalling a mod removes it from the list along with its settings.

Run `gmm` for player commands or `gmm --help` for all tools. Player actions start with the last
successful install and update the saved list on success. Use `gmm mods` for advanced staging
without changing the game. For example, `gmm mods set` stages a setting and `gmm set` applies it
immediately to an installed mod. Use a separate `--profile` for a work-in-progress list.

## More examples

Set `$game` to the package file in your installation.

```powershell
$game = "C:\Games\Gladius\Content\Game\DefaultPackage"
gmm info        $game
gmm disc-ls     $game
gmm bec-ls      $game
gmm bec-verify  $game
gmm bec-extract $game D:\gladius-extracted
gmm hash data/config/skills.tok
gmm god-verify  $game

# build a mod list (load order: later mods win), install it (backs up first), then play as usual
gmm mods add    D:\Mods\blue-menu D:\Mods\my-mod
gmm mods order  my-mod --first
gmm mods disable blue-menu
gmm install     $game
gmm status
gmm launch
gmm restore     $game

# expanded disc image for xemu (no GOD size limit); the source must be unmodified
gmm build-xiso  "$env:LOCALAPPDATA\GladiusModManager\backup\4C410008\DefaultPackage" D:\gladius-modded.iso
gmm disc-hash   D:\gladius-modded.iso
```

The mod list lives in `%LOCALAPPDATA%\GladiusModManager\profiles\<title id>.json`. `gmm install <pkg>`
installs every enabled mod together, in load order; `gmm install <pkg> <mod-dir>...` installs exactly
the folders given instead. Each mod's patches apply on top of the mods before it, so mods that edit
different parts of a file combine. When a later mod overrides an earlier one (a whole-file replacement,
or a `[[set]]` of the same key) the install lists it as a conflict. `gmm status` shows what is
installed, as recorded in `installed.json` next to the backups, and whether it matches the list.

### Incremental installs

The manager and CLI skip unchanged archive installs. GMM tracks the manifest, patch TOMLs,
replacement files, settings and load order. Editing a README or making a Git commit won't
trigger a rebuild. Older install records use the old comparison until the next install.

When a mod outgrows its slot, GMM compresses entries in batches. On later changes it can
[reuse verified streams and keep unchanged disc data in place](research/install-performance.md).
The first repack builds this information automatically. Large changes can still require
staging the whole archive or disc.

Native mods, interrupted writes and changes to package or backup metadata use the full
restore path. The fast check uses file names, sizes and timestamps for large package files.
It cannot detect every edit preserving those attributes. Use `gmm restore <pkg>` for a
verified restore if you suspect damage, then reinstall.

If a FAQ slot is free, in-place installs add an in-game mod list. In your school, choose **Questions**, then **General**,
then **Which mods are installed?**. It lists the installed mods (On), any disabled entries from an advanced profile (Off)
and any conflicts. The game can't change its own files, so you change mods on the PC and run
`gmm install` again. `gmm restore` removes it.

Backups go to `%LOCALAPPDATA%\GladiusModManager\backup\<title id>` by default (`--backup <dir>`
to change). `install` always starts from the backed-up originals, so installing again replaces
the previous mods rather than stacking on them. Mods replace existing archive entries. The game
reads some config files (skills, items, classes, prizes) from its preload packs in
`data/buildpaks/`, so GMM writes edits to those files into the packs too
([details](research/platform-and-formats.md#buildpaks)). When an
entry outgrows its slot, the installer repacks the archive. If the archive needs more room, it
compacts the disc filesystem and shares storage for identical files within the signed block count.
Large installations can back up most of the package. Install writes only data blocks and
leaves the package header and SVOD hash tree as shipped: the official emulator rejects a changed
header (its signature no longer matches) but doesn't check data hashes, so `gmm god-verify` reports the
modded blocks while mods are installed. That's expected.

`gmm build-xiso <src> <out.iso>` writes a new XISO from an unmodified package or XISO, with the
enabled mods (or the mod folders given, or `--no-mods`). The source is only read. Changed archive
entries are appended after the original payloads, so nothing else in `gladius.bec` moves; `--compact`
rebuilds the archive tightly instead (about 55 MB smaller with the current mod list, and slower). Other
files keep their original order. The image is read back before the command finishes. Building from
the installed package while mods are installed is refused, because the mods would apply twice: use
`gmm restore` first, or the full backup copy when an install has compacted the disc. `gmm disc-hash`
prints a SHA-256 for every disc file, for comparing two images with a text diff.

`gmm` is at `src/Gladius.Cli/bin/Debug/net10.0/gmm.exe` after building, or run it with
`dotnet run --project src/Gladius.Cli -- <args>`.

Sources can be a GOD package header (`DefaultPackage`), an XISO or full disc image, or a
`gladius.bec` file. Archive entries without a known name are extracted as
`_unnamed/<hash>.<guessed-ext>`. Help name them by adding paths to `data/known-paths.txt`.
