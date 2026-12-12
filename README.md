# Gladius Mod Manager

Gladius Mod Manager (GMM) builds, installs and shares mods for the original-Xbox *Gladius* (LucasArts, 2003), as preserved in
the Xbox PC backward-compatibility release. Long-term goal: asset and gameplay mods that compose,
plus online multiplayer through game-level lockstep netcode (on xemu).

* **Using and making mods (start here):** [docs/modding-guide.md](docs/modding-guide.md)
* Design: [docs/architecture.md](docs/architecture.md)
* What we know about the game, containers and formats: [docs/research/platform-and-formats.md](docs/research/platform-and-formats.md)

> This repository contains no game content. You need your own copy of the game.
> `gmm install` writes mods into the installed package under `C:\XboxGames` so the official
> Microsoft emulator runs them. Before the first write it backs up every file it will touch;
> `gmm restore` puts the originals back (the Xbox app's *Repair* also restores them).

## Build

Requires the .NET 10 SDK.

```
dotnet build
dotnet test
```

Every build also copies `gmm` to `%LOCALAPPDATA%\GladiusModManager\bin`. Add that folder to your
user PATH once and `gmm` works from any terminal:

```powershell
[Environment]::SetEnvironmentVariable('Path', [Environment]::GetEnvironmentVariable('Path','User') + ";$env:LOCALAPPDATA\GladiusModManager\bin", 'User')
```

Pass `-p:GmmInstallDir=` to `dotnet build` to skip the copy.

## Use

```
gmm info        C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm disc-ls     C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm bec-ls      C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm bec-verify  C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm bec-extract C:\XboxGames\Gladius\Content\Game\DefaultPackage D:\gladius-extracted
gmm hash data/config/skills.tok
gmm god-verify  C:\XboxGames\Gladius\Content\Game\DefaultPackage

# build a mod list (load order: later mods win), install it (backs up first), then play as usual
gmm mods add    mods\demo-green-text mods\demo-script-text
gmm mods order  demo-script-text --first
gmm mods disable demo-green-text
gmm install     C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm status
gmm launch
gmm restore     C:\XboxGames\Gladius\Content\Game\DefaultPackage

# expanded disc image for xemu (no GOD size limit); the source must be unmodified
gmm build-xiso  %LOCALAPPDATA%\GladiusModManager\backup\4C410008\DefaultPackage D:\gladius-modded.iso
gmm disc-hash   D:\gladius-modded.iso
```

The mod list lives in `%LOCALAPPDATA%\GladiusModManager\profiles\<title id>.json`. `gmm install <pkg>`
installs every enabled mod together, in load order; `gmm install <pkg> <mod-dir>...` installs exactly
the folders given instead. Each mod's patches apply on top of the mods before it, so mods that edit
different parts of a file combine. When a later mod overrides an earlier one (a whole-file replacement,
or a `[[set]]` of the same key) the install lists it as a conflict. `gmm status` shows what is
installed, as recorded in `installed.json` next to the backups, and whether it matches the list.

Every install also adds an in-game mod list: in your school, choose **Questions**, then **General**,
then **Which mods are installed?**. It lists the installed mods (On), the list's disabled mods (Off)
and any conflicts. The game can't change its own files, so you change mods on the PC and run
`gmm install` again. `gmm restore` removes it.

Backups go to `%LOCALAPPDATA%\GladiusModManager\backup\<title id>` by default (`--backup <dir>`
to change). `install` always starts from the backed-up originals, so installing again replaces
the previous mods rather than stacking on them. Mods replace existing archive entries. When an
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

## Status

| | |
|---|---|
| GOD/SVOD, XDVDFS, BEC readers | ✅ verified against the installed game |
| In-place install: BEC entry patching, backup/restore, `[[replace]]`/`[[set]]` patches | ✅ demo mod verified in the official emulator |
| XISO writer (`build-xiso`), byte-for-byte directory encoding | ✅ vanilla image matches the package file for file; not yet booted in xemu |
| Token library, textures, XBE patching, netplay | planned, see the roadmap in the design doc |
