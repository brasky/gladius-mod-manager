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

## Use

```
gmm info        C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm disc-ls     C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm bec-ls      C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm bec-verify  C:\XboxGames\Gladius\Content\Game\DefaultPackage
gmm bec-extract C:\XboxGames\Gladius\Content\Game\DefaultPackage D:\gladius-extracted
gmm hash data/config/skills.tok
gmm god-verify  C:\XboxGames\Gladius\Content\Game\DefaultPackage

# install mods into the game (backs up first), then launch it as usual
gmm install     C:\XboxGames\Gladius\Content\Game\DefaultPackage mods\demo-green-text
gmm launch
gmm restore     C:\XboxGames\Gladius\Content\Game\DefaultPackage
```

Backups go to `%LOCALAPPDATA%\GladiusModManager\backup\<title id>` by default (`--backup <dir>`
to change). `install` always starts from the backed-up originals, so installing again replaces
the previous mods rather than stacking on them. Only changes to existing archive entries that fit
in their original slot are supported so far. Install writes only the changed data blocks and
leaves the package header and SVOD hash tree as shipped: the official emulator rejects a changed
header (its signature no longer matches) but doesn't check data hashes, so `gmm god-verify` reports the
modded blocks while mods are installed. That's expected.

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
| XISO writer, full mod build pipeline | next (M1) |
| Token library, textures, XBE patching, netplay | planned, see the roadmap in the design doc |
