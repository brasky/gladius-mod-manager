# Research notes: platform, containers and formats

Status as of 2026-12-10. Everything here was derived from the Xbox PC backward-compatibility
release installed at `C:\XboxGames\Gladius`. "Verified" means reproduced by code in this repo
against the real files; "inferred" means a reasoned guess that still needs proof.

## 1. Runtime stack

```
GameLaunchHelper.exe            appx entry point (Xbox app; "gameflt" launcher)
 └─ EmuMenu\EmuMenu.exe         .NET 8 / WinUI 3 launcher: Settings.ini, display, 4 controller slots,
                                keyboard mappings, debug-only "Additional Launch Arguments"
     └─ Emu.exe                 x64 Xbox 360 emulator, D3D12 (VGPUDX12.dll, D3D12Core.dll, dxcompiler.dll)
         │  LaunchArguments.txt: fusion mediaId=4c410008-... titleId=4C410008 aaBoostOn
         │                       aaBoostTargetMsaa=1 configurationId=...61042256
         ├─ Flash\              360 system software: xboxkrnlcf.bin, xam.xex, hud.xex, ...
         ├─ SystemPartition\Compatibility\xefu.xex, xefutitle.xex
         │                      the Xbox 360's original-Xbox emulator
         ├─ xefu_*.dll, xeo3_*.dll (+ *_no.dll variants)
         │                      hash-named x64 PE modules - inferred: precompiled translations of the
         │                      360 modules above (the _no pair is unexplained)
         ├─ XeO3_ShaderCache\4C410008, FFFE07D1   (Gladius, and the OG-Xbox emulator title)
         └─ Game\DefaultPackage + DefaultPackage.data\Data0000..0019   <- the game disc
```

* `Emu.exe` cannot be opened for reading by user processes even though its ACL matches readable
  files (it runs normally). Assumed to be enforced by the Xbox app's game filesystem filter.
  **We do not attempt to read or modify it.** Nothing in GMM requires it.
* Per-user state: `%LOCALAPPDATA%\Packages\Xbox360BackwardCompatibil.PrimaryGladius_ksqcvrsvwz2jp\`
  (empty until first launch; save location still to be confirmed).
* The installed files are managed by the Xbox app and can be repaired/updated at any time.
  GMM may patch them in place, but only after backing up every file it touches (`gmm restore`).

## 2. GOD / SVOD package (verified)

`Content\Game\DefaultPackage` is an STFS-family header:

| Offset | Field | Value |
|---|---|---|
| 0x000 | magic | `PIRS` (Microsoft-signed; RSA signature follows) |
| 0x344 | content type (BE) | `0x00005000` = Xbox Original |
| 0x360 | title ID (BE) | `0x4C410008` (LucasArts) |
| 0x379 | SVOD descriptor | len 0x24, root hash at 0x37D (20 bytes) |
| 0x391 | SVOD features | `0x40` = enhanced GDF layout |
| 0x392 | data block count (24-bit, big-end order) | `0x0C9987` |
| 0x395 | start data block (24-bit LE) | `0x7D51` |
| 0x39D | data file count (BE) | 20 |
| 0x3A9 | volume type (BE) | 1 = SVOD |
| 0x411 | display name (UTF-16BE) | `Gladius™` |

Data files (`Data####`, 0xA1C4000 bytes each): master hash block (0x1000), then 0xCB groups of
[sub-hash block 0x1000 + 0xCC data blocks of 0x1000]. Logical stream = data blocks only.
XDVDFS descriptor at logical 0; disc sector N is at logical sector `N - (2*0x7D51 - 2)`.

Code: `src/Gladius.Formats/Containers/GodPackage.cs`.

**Integrity checks (tested, §7).** The header is signed and the SVOD root hash covers the hash
tree. Emu.exe rejects a package whose header no longer matches its signature (exits ~4 s after
Play), but doesn't check data blocks against the hash tree. So mods write data blocks only and
leave the header and hash tree as shipped. Not yet tested: whether some other path (large asset
streams, a full-file read) checks hashes later.

## 3. Disc contents (verified)

766 files, 3.25 GB:

| Path | Notes |
|---|---|
| `default.xbe` | the game (3.8 MB). PDB path `c:\Projects\Gladius\Protius\Project\xbox\Final\xboxpritus.exe` - engine "Protius" |
| `gladius.bec` | 472 MB archive, 26,558 entries - nearly all moddable content |
| `data/Audio/XBOX/{Arena,Class,...}/` | `.XSB` (2.3 GB), `.XBB`, `.FLO` - per-arena / per-class banks, format TBD |
| `data/movies/*.sfd`, `*.aix` | CRI Sofdec video + CRI ADX audio (existing community tools exist) |

## 4. BEC archive (verified)

```
0x00 char[4]  " ceb"        (u32 LE 0x62656320)
0x04 u16      version = 3
0x06 u16      alignment = 0x800
0x08 u32      entry count
0x0C u32      unknown (0x0B170E1F)
0x10 entry[count], 16 bytes each, sorted by hash:
     u32 hash
     u32 offset           absolute, aligned
     u32 stored | flags   low 24 bits: zlib size (0 = stored raw); high byte: flags
     u32 size             uncompressed size
```

* Payloads: zlib (`78 01`) or raw. Duplicate payloads share offsets (3,927 entries).
* Verified with `gmm bec-verify`: 26,290 compressed, 207 raw, 61 empty, 0 failures.
* Flag `0x02` on 2,796 entries: meaning unknown. The engine's lookup only treats it as an alias
  (offset = index of target entry) when version >= 4, so for v3 it is something else. Preserve it.
* Lookup (`default.xbe` VA `0x001FA680`): strip archive root prefix, lowercase A-Z, collapse
  separators to `/`, hash, binary search; **on miss, fall through to a chained archive** at
  `this+0x14C`. Strings `$$\gladius.bec`, `$$\lang_ENG.bec`, `z:\gladius.bec` are present.
* Hash (VA `0x002251A0`): reflected CRC-32, poly 0xEDB88320, **init 0, no final XOR**.
* Names: 2,154 of 26,558 recovered (`data/known-paths.txt`) from path strings in scripts and the XBE.

Code: `src/Gladius.Formats/Bec/`.

## 5. Payload formats

| Kind | Count | Status |
|---|---|---|
| Text token files (`.tok`, `.enc`, `.scp`, `.grd`, `.cut`, `.m3k`, `.prp`, ...) | ~60% | Readable. `KEY: values` lines, `//` comments, CRLF |
| `PTTP` texture bundles (`.ptx`) | 3,699 | Chunks: `NAME` (tga names), `DTNT`, `NMPT`, `PFHD` (headers), `PADD`, `PTDT` (pixels, likely NV2A swizzled/DXT) |
| `VERS` chunked binaries | 15,069 | Generic container: models, `.pan` camera tracks, ... Chunks `CPRT HEDR NAME BLNM MASK BLTK BKTM BOOL DCPT DCPD DCRT DCRD` |
| `PAK1`, `SGOD`, `TINT`, `PMS2` | small | TBD |
| `*_strings.bin`, `*_lines.bin` | few | Compiled sidecars, e.g. `config/skills_strings.bin` next to `skills.tok`. **Editing a .tok may require regenerating these.** |

Key gameplay files: `config/{skills,classdefs,gametweaks,prizes,badges,enemyschools,world,worldmap,
storyevents,battlefx,newfx,swingmeter,mapgridstyles}.tok`; stat sets (`MODCORESTATSCOMP:`),
item sets (`MODITEMSCOMP:`), encounters (`data/encounters/**`), leagues (`towns/leagues/*_leagues.tok`).

Path macros used by the engine: `$d` → `data`, `$l` → `data/levels`, `$t` → textures (exact
expansion TBD), `$$` → archive/disc root.

## 6. default.xbe facts relevant to mods and netcode

* Base 0x10000, entry 0x168F57 (retail XOR), 21 sections incl. `.text` 0x12000-0x29F964,
  `.rdata` 0x33B160, `.data` 0x37B840 (BSS to 0x5B3FC0).
* **No networking**: no XNet/XOnline sections, no network kernel imports.
* Local multiplayer exists: `IsMultiplayer`, `BattleHumanVsHuman`, `PLAYER 2 SCHOOL`,
  `Human vs Human: %d`, `IsHuman`.
* **Game RNG**: global state at `0x004CA344`, `state = state*214013 + 0x26A247`, result
  `(state >> 16) & 0x7FFF`, inlined at ~180 sites. Used by gameplay *and* by visual effects
  (e.g. particle code at 0x1B7998). CRT `rand()` separately at 0x275D6B.
* Debug/dev strings: `ShowVersion`, `ForceTime`, `ForceWeather`, `norandomencounters`,
  `Unknown Token %s in file %s`, `Version: %s Final QA 1`.
* Fonts and loading screens are embedded as XBE sections (`PermFontTGA`, `LoadingScreenTGA`, ...).

## 7. Experiments still to run

1. **Integrity test** (decides how modded builds can reach the Microsoft emulator). The emulator
   only loads from the install folder, so: back up the affected `Data####` file, change it, launch,
   then restore the backup (the Xbox app's *Repair* also restores it).
   a. change one byte inside a *raw-stored* text entry (stored size 0 in `gmm bec-ls`, so the edit
      stays a valid file), no hash fix → boots? file loads?
   b. same change with the SVOD hash tree recomputed → boots?
   If (a) or (b) works, GOD output is viable. If only an untouched signature works, modded builds
   target xemu (and real hardware) only - we do not attempt to bypass signature checks.

   **Results so far (2026-12-10):**
   * (b) with `demo-green-text` (Data0017/0018 sub-hash blocks, every master hash block and the
     header root hash rewritten; `god-verify` clean): EmuMenu → Play → `Emu.exe` starts, then
     exits within seconds with no error shown. Its log only records hardware detection.
   * Control (originals restored by `gmm restore`, same `gmm launch` → Play): boots to the
     title menu (New Game / Load Game / Options). So the launch path is fine and the modified
     package is what fails.
   * Test A: one byte of XDVDFS sector padding (after `WANDERINGSOUL.XSB`, never read by the
     game) changed, full hash chain + header hashes recomputed → same failure: `Emu.exe` exits
     ~4 s after Play. The emulator rejects a package whose header no longer matches its signature.
   * Test B = (a): `demo-green-text` data written, original header and all original hash blocks
     put back (so 2 data blocks fail their SVOD hash) → **boots, and the menu text is green**.
     At least for these blocks, the emulator doesn't check the data hash tree.
   * Conclusion: for the Microsoft emulator, install must leave the header and hash blocks
     untouched and write only data blocks. Recomputing the hash tree is what breaks it.
2. Find the save location and format after a first launch.
3. Confirm max local players (2 confirmed; 4 believed).
4. Identify the battle turn loop, action selection for human units, and swing-meter resolution.
