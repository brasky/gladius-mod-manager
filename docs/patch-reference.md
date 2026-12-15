# GMM patch reference

[First mod](modding-guide.md#make-your-first-mod) · [Game files and recipes](game-files.md)

GMM builds changes into the game. It has no runtime event API, C# build scripts,
Lua loader or automatic dependency ordering. For a bulk edit, generate ordinary TOML
patches with your own tool and ship the result. See the [design draft](architecture.md)
for proposed features.

## Folder and manifest

* **`mod.toml`** requires strings `id`, `name` and `version`. Use a stable, unique ID
  like `myname-faster-turns`. GMM compares IDs without regard to case. Bump the version
  (e.g. `1.0.1`) for each release so [updates](registry.md#versions-and-sources) work.
* Set `game = "4C410008"` to check the game title ID. Optional fields include
  `authors = ["Your Name"]`, `description`, `category` and `changelog`. Put them
  above any settings. [Thumbnail and publishing limits](registry.md#author-metadata).
* Use `patches/*.toml` directly inside `patches`. Nested patches are skipped.
  GMM rejects top-level `code/`, `scripts/` and `textures/`. Some older examples
  include `sync` or `gmm` fields. The loader doesn't enforce them.

## Patch rules

Each block needs `file`, the path inside `gladius.bec`, plus the strings below.
Repeat the double brackets for each edit. Quote numbers too.

| Block | Fields | What happens |
|---|---|---|
| [`[[set]]`](game-files.md#battle-rules) | `key`, `value` | Changes one `KEY: value` line. Omit the colon. Ignores key case and keeps indentation and trailing `//` comments. |
| [`[[replace]]`](game-files.md#items-and-shops) | `find`, `with` | Matches literal text exactly once, including case and spacing. No regex. Use `with = ""` to delete the match. |
| [`[[script_string]]`](game-files.md#story-and-scripts) | `find`, `with` | Matches one complete, referenced DogScript string. Redirects every use in that script. Length can change. No NUL characters. |

A `set` key must occur once in the **whole file**. For repeated keys, use `replace`
and include a unique neighbor in both strings. In double quotes, `\t` means tab,
`\r\n` means a Windows line break, `\"` means a quote and `\\` means a backslash.
Single-quoted TOML strings keep backslashes literal. Game text uses Latin-1.
Stick to characters the game's font can display.

There is no `[[edit]]`, `[[add]]` or `[[remove]]`. If you insert a record by replacing
text, maintain counts like `NUMENTRIES` and references yourself. The game can impose
additional limits. Try changing one existing record first.

**How script edits work.** Think of a script as a list of lines and directions to read
them. GMM adds a new line and changes the directions. The original text stays in the file.
A second mod targeting it can fail with “No instruction loads”. Technically,
[DogScript](../src/Gladius.Formats/Scripts/DogScript.cs) appends to the `NSTR` table
and scans `CODE` for matching string loads. It doesn't recompile logic.
Avoid raw text edits that shift bytes in a binary.

## Files the game preloads

The game reads `skills.tok`, `items.tok`, `classdefs.tok`,
`prizes.tok` and `swingmeter.tok` from `data/buildpaks/gamestartup.pak`, and the fonts from
`sysinit.pak`. Patch or replace the `data/config/` file rather than the pak. After all mods
apply, GMM copies each changed file into any pak that holds an identical original copy.
Skills are compiled there, so GMM recompiles `skills.tok` into the pak's `skills.tok.brf`.
Its compiled form holds only ASCII. If a mod replaces a whole pak, edits to the loose
files reach only the entries it left unchanged. Skills still recompile on top of its
`skills.tok.brf`. See [buildpaks](research/platform-and-formats.md#buildpaks).

## Settings

Use one [`[settings.key]` table](game-files.md#battle-rules) per choice.
Keys accept letters A–Z, digits, underscores and hyphens. Each needs a `label`,
a nonempty array of string `choices` and an exact `default` from that list.

GMM substitutes `${key}` once in `value` or `with` when settings are declared.
Paths, search terms, whole files and native patches stay fixed. Choices are stored outside
the mod while it is installed and are cleared when it is uninstalled. With Gladius closed and the mod installed, players change them like this.

```powershell
gmm settings my-mod
gmm set my-mod speed 4.0
gmm reset my-mod
```

## Whole files

Mirror an **existing** archive path under `files/`. For example,
`files/data/config/ui.txt` replaces all of `data/config/ui.txt`. Every file counts,
including editor backups. Keep those outside the mod. GMM can repack larger entries
within the installed package's capacity. Separate disc files aren't archive entries.

Unknown names extract as `_unnamed/<eight hex digits>.<guess>`. The digits are the
archive ID (hash). Use the extracted path in `file` or under `files/`.
For example, `files/_unnamed/cd3033c7.ptx` needs a native texture bundle in the game's
format. Renaming a PNG won't convert it.

`gmm hash data/script/bin/scene04u_battle.scb` prints `93558720`. Both that path and
`_unnamed/93558720.sgod` address the same entry. Use **one spelling** across the
load order, including the extension. GMM rejects two different paths to one hash.

## Order and conflicts

1. GMM starts from the originals and processes mods in player order.
2. Within a mod, whole files go first. Then patch filenames sort in ordinal order.
   Use `01-base.toml` and `02-followup.toml` to force a sequence.
3. Within each file, all `replace` blocks run first, then `set`, then `script_string`.
   Blocks of the same type run top to bottom.

Each patch sees the previous result. Later whole files discard earlier edits.
Later sets of the same key win. GMM reports both as conflicts between mods.
A missing or ambiguous match stops the build. Document any required order for players.

## Test without installing

Run from the repo root with a clean source and a fresh output filename. Allow several
GB for a disc image. Set `$game` to your clean package path. Explicit folders use default settings.

```powershell
$game = "C:\Games\Gladius\Content\Game\DefaultPackage"
gmm build-xiso $game "$HOME\blue-test.iso" .\docs\examples\blue-menu
```

`Read-back OK` means GMM found the edited bytes in the new image. Playtest separately.
If a package already has mods installed, use an unmodified source or a complete backup.

| Symptom | Check |
|---|---|
| Found 0 times | Check tabs, line endings, case and earlier mods. Compare against a clean extraction. |
| Found several times | Include a unique record name and adjacent lines in `find` and `with`. |
| File missing | Use the archive path without `files/`. Check `gmm bec-ls $game` or compare hashes. |
| Installed but unchanged | Reinstall after saving. Check `gmm list`, conflicts, campaign, save state and whether the scene uses a compiled script. Look for another copy of the file in `data/buildpaks/*.pak`, which the game may read instead. |
| Can't compile into gamestartup.pak | The skills line uses a non-ASCII character or more than 255 tokens. |
| Invalid saved choice | Run `gmm reset <id>` to clear old choices, then retry. |

## Native data edits

**Experimental, local installs only.** `[[xbe_patch]]` edits existing `default.xbe` section
data. The installer also attempts to modify the emulator. Tell players before they install.
The pause menu demo was retired because writing the bytes didn't establish that the label
changed in game. Uninstalling the last native mod while keeping data mods can leave the
emulator modified. Close Gladius and run
`gmm restore` to remove all mods and restore the emulator, then reinstall any data mods.
Registry v1 rejects native patches. `build-xiso` omits them.

Use exactly one quoted `off` (file offset) or `va` (guest virtual address), decimal or
`0x` hex. Supply `bytes` with `hex:` or `str:` (Latin-1). Include the optional
same-length `expect` to catch mismatched builds. Avoid overlapping writes.
The official emulator runs pretranslated code, so changing XBE instructions won't
implement new behavior. [Platform findings](research/platform-and-formats.md).

## Emulator code edits

**Experimental, local installs only.** The official emulator runs a pretranslated copy of the
game's code from `xefu_*.dll` in the game’s `Content` folder, so a behaviour change has to be
made there. `[[emu_patch]]` replaces bytes in that copy:

```toml
[[emu_patch]]
find = "hex:43 C7 04 3E 00 20 00 00 ..."   # at least 16 bytes, found exactly once
with = "hex:43 C7 04 3E 20 20 00 00 ..."   # same length
```

* `find` must occur exactly once across the modules and `with` at most once. GMM reads which
  one is present to tell whether the patch is applied, so include enough context, such as
  the translated block's return-address immediate, to make both unique.
* Install applies the patches before it writes any game file. If a signature no longer
  matches, for example after a game update, the install stops without changing anything.
* GMM records the patches it applied in `emu-code.json` in the backup folder. Uninstall
  and `gmm restore` undo them even if the mod folder is gone. An app repair also undoes them.
* Registry installs reject these patches, and `build-xiso` ignores them.

To find a site, locate the guest routine in `default.xbe`, then search the module for its
translated form. A guest `push imm32` appears as `mov dword [r14+r15], imm32`, and a guest
`call` stores its return address with `mov dword [r14+r15-4], <return address>`.

For example, the story's MOVIE event handler (default.xbe `0x101CF0`) stops a movie on B, Back
or Start. Its guest `push 0x2000` at `0x101D60` precedes the call returning to `0x101D71`. Widening
that mask to `0x2020` (Start or A) lets A skip too. The signature includes the next `push 4`,
the pad-state address `0x3AD658` and the return address, so it matches this one site:

```toml
[[emu_patch]]
find = "hex:43 C7 04 3E 00 20 00 00  45 8D 76 FC  43 C7 04 3E 04 00 00 00  B9 58 D6 3A 00  43 C7 44 3E FC 71 1D 10 00"
with = "hex:43 C7 04 3E 20 20 00 00  45 8D 76 FC  43 C7 04 3E 04 00 00 00  B9 58 D6 3A 00  43 C7 44 3E FC 71 1D 10 00"
```

Implementation details live in the [loader and patcher](../src/Gladius.Build/Mod.cs),
[buildpak sync](../src/Gladius.Build/BuildPakSync.cs),
[settings parser](../src/Gladius.Build/ModSetting.cs) and [installer](../src/Gladius.Cli/Install.cs) and [emulator code patcher](../src/Gladius.Build/EmuCodePatch.cs).
