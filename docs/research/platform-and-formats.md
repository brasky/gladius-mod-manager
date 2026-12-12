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
   If (a) or (b) works, GOD output is viable. 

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
   * Test C: `default.xbe` path string `$$\gladius.bec` → `t:\gladius.bec` (2 bytes), modded
     archive placed in `T:` → `Emu.exe` exits ~12 s after Play, log `TITLE Fusion exiting, reason = 2`,
     archive never opened (Z: cache untouched).
   * **Test D (2026-12-11): the XBE itself is integrity-checked, data-only writes are not enough.**
     Patched 11 bytes of a pure string in `default.xbe` (`"Resume Game"` → `"GMM OK Game"`, file
     offset 0x342434, in Data0019) as a data-block write — header and SVOD hash blocks untouched,
     same mechanism that makes the texture/script mods boot. Result: title exits on launch,
     `TITLE Fusion exiting, reason = 2`. A plain string edit cannot crash game code, so this is a
     load-time rejection, not a code fault.
     - The XBE's bytes are read from the package at runtime, *not* baked into the recompiler DLLs:
       XBE-resident strings (`Final QA 1`, `GodCameraRoll`, `wmCamDebug`, `CastleGreySkull`,
       `norandomencounters`) appear in none of `Content\xefu_*.dll` / `xeo3_*.dll`. So the check is a
       targeted integrity check on the executable, distinct from the per-block SVOD tree (bulk assets
       in Test B booted while mismatching that tree).
     - Naming (per user): **Fusion** is the original-Xbox emulator, shipped as a 360 title and run
       inside **XeO3 / Fission**, the Xbox 360 emulator. `xefu_*` = Fusion CPU modules, `xeo3_*` =
       XeO3 modules. The rejection is Fusion's, at the OG-Xbox layer.
     - No editable expected-hash sidecar found: `Partition1\Compatibility\config.bin` is all zeros,
       `SystemExtPartition\system.manifest` is the generic 360 dashboard manifest (dash.xex/Guide),
       and the recompiler DLLs don't carry the XBE image. The executable's integrity is anchored in
       the signed package header, which Test A showed cannot be updated without reason=2.
   * **Test E (2026-12-11): two integrity layers; the first is beatable without a key, the second is RSA.**
     Each XBE section header stores `SHA-1(rawSize_LE ‖ section_bytes)` at section-header offset 0x24
     (reproduced exactly for every section). Patching a byte in `.rdata` (the `"Resume Game"` string)
     AND rewriting that section's digest — both data-block writes inside `default.xbe` — got **past**
     the layer that caused reason=2. Result: the title no longer exits; it now **hangs at the
     original-Xbox boot splash** and never reaches the game. So the section-digest check (layer 1) is
     satisfiable by honest recomputation, no key needed.
   * **Test F (2026-12-11): the hang is the XBE header RSA signature.** On an otherwise-vanilla game,
     flipped a single byte in the XBE digital-signature field (offset 0x4, 256 bytes, which is NOT
     itself covered by the signature) → **same splash hang**. Nothing hashed changed, so the only
     thing affected is signature validity. Conclusion: Fusion's emulated Xbox kernel verifies the
     retail RSA signature over the XBE header (the header includes the per-section digests, so fixing
     a section digest in Test E necessarily invalidated the signature → the Test E hang is the same
     wall). We cannot forge this signature (Microsoft private key).
   * **Conclusion for native code mods on the Microsoft emulator:** the executable is gated by the
     emulated kernel's RSA signature check. Layer 1 (section digests) is beatable; layer 2 (header
     signature) is not, short of **bypassing the signature check inside Fusion** — patching the
     emulator/kernel so unsigned XBEs run (the OG-Xbox modchip/softmod equivalent), or replacing the
     verification public key and re-signing with our own. This is the route being pursued on the
     official emulator (user has authorization). The alternative is **xemu**, which performs no such
     check and also removes the fixed disc-size budget (`gmm build-xiso`). DogScript/data mods remain
     the route that already works unmodified. Tooling: `gmm poke` / `gmm unpoke` apply and revert raw
     XBE byte patches (own backup, independent of the mod backup); `poke` takes multiple
     `<offset> <repl>` pairs so a byte edit and its section-digest fix land together.
   * **Test G (2026-12-11): the emulator's recompiled DLLs are patchable and XeO3 runs the patched
     bytes.** The stack is XeO3/Fission (360 emulator, Windows x64) → Fusion (OG-Xbox emulator) →
     Gladius. `C:\XboxGames\Gladius\Content\xefu_*.dll` / `xeo3_*.dll` are XeO3 AOT-recompiled guest
     code (x64 PE; r15 = guest memory base, r14 = guest stack, XBE mapped at guest 0x10000, guest
     return addresses pushed before `jmp` = recompiled CALLs). `xefu_69c41281_00027bcf.dll` hosts the
     recompiled guest XBE-load path (`cmp dword[rsi+r15],0x48454258` XBEH check at va 0x1800360a9 /
     file 0x354ad; section-table walk emitting guest XBE NTSTATUS like 0xC0050001/0xC0050002). Flipped
     the XBEH magic immediate (0x58->0x59) in that DLL and launched a vanilla package → `reason=2`
     (loader rejected the valid magic), proving XeO3 executes the patched bytes with no cache
     regeneration and no cache integrity check. So **bypassing the signature check by patching these
     DLLs is viable**; the remaining work is locating the signature-verify branch in the recompiled
     guest kernel and forcing it to accept. Caution: the `RSA1`/`XBEH` *string* hits inside these DLLs
     are coincidental bytes in recompiled code, not real key/markers — the pubkey and RSA verify are
     in guest-kernel data/code. Authenticated Users have Modify on the DLLs (patchable without
     elevation); `Emu.exe` is ACL-locked.
   * **Test H (2026-12-11): SOLVED — native code mods run on the official emulator, signature intact.**
     The two gates are separable. The section-digest check is the recompiled guest `XeLoadSection`:
     at host va 0x18003575c it does `test al,al; jne success`, where `al` is the digest-match result
     from the SHA-and-compare at 0x1800351c9 (args: section digest ptr `lea eax,[rsi+0x24]`, raw addr,
     raw size). Patching that `jne`->`jmp` (DLL file offset **0x34b5c**, `0x75`->`0xEB`) makes every
     section-digest check pass. Then modifying only section DATA while leaving the XBE header
     byte-identical keeps the RSA signature valid (the signature covers the header, which holds the
     digests — untouched here). Confirmed on-screen: `"Resume Game"`->`"GMM OK Game"` in `.rdata`,
     header untouched, digest-bypass patch applied → the in-game pause menu shows "GMM OK Game".
     **Recipe for native code/data mods on the Microsoft emulator:** (1) one-time, patch
     `xefu_69c41281_00027bcf.dll` @0x34b5c `75`->`EB`; (2) per mod, edit bytes inside existing XBE
     sections (`.text` code included) and never touch the header (offsets below the first section's
     raw address: the signature at 0x4 and every section's SHA-1 digest at sechdr+0x24). Limitation:
     in-place edits only — no new/resized/relocated sections or new imports (those are header
     changes). Reversible: `gmm unpoke` for the package, restore the DLL from backup or via the Xbox
     app's Repair. Robustness: the DLL patch is in the MS install and is reverted by an Xbox-app
     update/Repair, so it must be reapplied. This makes damage formulas, the swing meter, and other
     logic DogScript can't reach moddable on the official emulator — gmm should manage the DLL patch
     and header-safe section patching as a first-class, reversible code-mod type.

   * **Built into gmm (2026-12-11).** Done. `[[xbe_patch]]` mod type (`off`/`va`, `bytes` hex/str,
     optional `expect`) in `Mod`; `XbeImage` parses sections and enforces header-safety
     (`SectionForFileRange`/`IsHeaderOffset` — a patch must lie inside a section's raw data, never the
     header). `EmuDigestPatch` locates the digest-check site by the byte signature
     `84 C0 75 57 BF 90 01 00 C0` (`test al,al; jne; mov edi,0xC0000190`) across the `xefu_*.dll`
     modules and flips the `jne`->`jmp`; `gmm emu-patch` / `emu-unpatch`, idempotent, with backup.
     `gmm install` applies the emu patch automatically when any mod has XBE patches, then patches
     default.xbe **at its final location after the BEC repack/compaction relocates it** (a post-pass),
     with conflict detection and read-back; `gmm restore` reverts both. Validated end-to-end:
     `mods/native-code-demo` ("Resume Game"->"Resume GMM") installs alongside the four data mods and
     reads back correct, header byte-identical.

### Caveat 1 (in-place edits only): analysis and the path to lifting it

   The signed header can't change, so a patch can only overwrite bytes that already exist and are
   already mapped. Measuring Gladius's `default.xbe` (21 sections, base 0x10000, headers 0x2000):
   the sections are **tightly packed** — total trailing-zero slack that is both file-backed and
   mapped is **≈25 bytes**. The ~60 KB of inter-section file "gaps" are 0x1000 alignment padding
   that is outside every section's raw range: not mapped to any VA and not loadable as code without a
   header change. So there is effectively no free in-place cave space for new code.

   Two routes to more space, neither using any other emulator:
   1. **Donor section (in-place, no header change, no new emulator patch).** Overwrite the bytes of
      an existing section the mod doesn't need (candidate data sections: `DSPImage` 0x6168, `DOLBY`
      0x716c, `PermFontTGA`/`LoadingScreenTGA`, etc.; or dead code inside `.text`) with new code/data,
      and redirect existing code to it with in-place jumps. Executing code from a non-exec section
      depends on whether Fusion enforces per-section NX (OG Xbox effectively did not; likely RWX) —
      untested. Game-specific and destructive to whatever was there, but needs nothing new.
   2. **Signature bypass (general; needs a second one-time emulator patch).** Bypass the header
      signature/hash check the same way the section-digest check was bypassed. With both checks
      bypassed the header becomes free to rewrite: grow a section's raw/virtual size, add a new
      section for new code, even add kernel imports. gmm would then also need to grow default.xbe in
      the package (the existing repack/compaction disc-budget machinery already relocates files) and
      fix up the header fields (section count/sizes, image size, headers size). This is the real lift
      for arbitrary new code; status below.

   * **Header gate located (2026-12-11).** `STATUS_INVALID_IMAGE_HASH` (0xC0000190) appears at exactly
     two sites in xefu_69c41281; one is the per-section digest gate (0x18003575e), the other is the
     **header gate at 0x1800362bf**, in the recompiled `XeLoadImageHeader` right after the header
     bounds checks (guest fields 0x10108/0x10118/0x1011c/0x10120). It does `jmp 0x1800351a4` (a thunk
     that dispatches into guest kernel code at 0x80023ea0, return 0x800244f2 — the verify), then
     `test eax,eax; jne success` at **file 0x356bd** (`0x75`, target 0x1800362c9), else
     INVALID_IMAGE_HASH. Unique byte signature `85 C0 75 0A BF 90 01 00 C0` (distinct from the digest
     gate's `84 C0 75 57 ...`).

   * **Test I (2026-12-11): the naive header-gate flip is NOT sufficient.** With both gates bypassed
     (digest 0x34b5c + header 0x356bd `75`->`EB`) and one byte of the signature field (file 0x4)
     flipped (the Test F edit), the title no longer hangs — it **crashes** with an access violation in
     a `xeo3_*.dll` reading a near-null guest pointer (fault addr ~guest_base+0xC). So we got past the
     gate, but the verify routine (guest 0x80023ea0) leaves required state (a struct/pointer) unset
     when it fails internally; forcing the outer `jne` skips that setup and later kernel code derefs
     null. To bypass cleanly, go INSIDE the verify (guest 0x80023ea0) and force its internal pass/fail
     comparison so the routine runs its full success path and returns a valid result, instead of
     flipping the caller's branch. Next: trace guest 0x80023ea0's recompiled block, find its internal
     compare, retest. (Reverted after the test; digest gate left in place.)

   * **Test J (2026-12-11): live debugging — the signature verify is NATIVE Emu.exe code.** Built a
     Win32 tracer (scratchpad/emudbg.py, emutrace.py). Confirmed we can `DebugActiveProcess` the
     running Emu.exe and Read/WriteProcessMemory it (NOT a Protected Process at runtime). Method: patch
     a spin-wait (`EB FE`) into xefu at the verify entry (file 0x356b6 / host 0x1800362b6) so boot
     parks there; attach; break in with a temp INT3; read guest base from r15 (= 0x300000000, XBE at
     guest 0x10000); set a HARDWARE read breakpoint on the signature (host r15+0x10004); run free. The
     HW bp fired at **Emu.exe+0x227b** — a generic big-endian copy loop (`mov eax,[rcx]; bswap eax; mov
     [rdx],eax`) at Emu+0x2274 copying the signature (r8=0x10 dwords = 64 bytes) into a stack buffer.
     Caller (stack return addr) = **Emu+0x17da** (`mov ecx,0x40`); XBE load/verify cluster =
     **Emu+0x7eeba / 0x7f4d1 / 0x7fd37**, higher frames 0x189xxx. So XBE signature handling is Emu.exe
     host C++ code; the xefu 0x362bd gate is a separate guest-kernel layer.
   * **Deployment blocker for the signature route (2026-12-11).** Emu.exe cannot be patched on disk:
     its ACL carries a process-trust-label ACE **S-1-19-512-4096** (the DLLs don't), so the file is
     unreadable/unwritable even closed, even to admin, without defeating the trust protection (which
     would also likely break the WindowsApps package). The xefu/xeo3 DLLs in the same folder are freely
     patchable (Authenticated Users: Modify, hardlinked to the WindowsApps copy) — that's why the
     digest-gate patch deploys cleanly. The ONLY way to bypass the Emu.exe native verify is a RUNTIME
     in-memory patch (WriteProcessMemory) applied every boot before the verify runs — feasible via the
     spin-wait + attach mechanism, but it means gmm needs a resident debugger-based launch shim.
     Contrast: the donor-section route (overwrite an unneeded existing section with new code; header
     untouched; uses only the already-deployed digest bypass) needs none of this.

   * **Test K (2026-12-11): full verify architecture + crash root cause (automated live debugging).**
     Added an automated harness (scratchpad: emudbg.py `waitpark`/`dump`, emutrace.py, crashinfo.py)
     that launches via `gmm launch`, waits for the spin-park, attaches, traces, and kills — no manual
     restarts. Findings: (1) The verify DRIVER is Emu.exe code (SHA1_Init at Emu+0x1764, SHA1_Transform
     at Emu+0x178c with the SHA-1 round constants; driver at Emu+0x8080c). Emu.exe computes SHA-1 over
     the header. (2) The computed digest flows BACK into recompiled GUEST code (xeo3 modules:
     xeo3_622eab6a+0xe9f4 copies it; xeo3_5fb3687c+0x1602b/+0x18b5c move it into guest structures) —
     so the DIGEST COMPARISON is guest-side (in patchable DLLs), not Emu.exe. (3) Crash root cause:
     reproduced Test I under the debugger — the access violation is at **xefu+0x35aa7** in the XBE
     RELOCATION/import-fixup loop (`add ecx, edi` with edi=0x80010000 = XBE base; walks a table by
     rdx+=4 to a null terminator). When the verify is bypassed instead of genuinely passing, the
     loader state the verify's success path sets up (a base/table pointer; rbp was garbage 0xd0014b34,
     rdx ran to 0x5b5ef1d6) is never initialized, so relocation walks garbage → AV. CONCLUSION: the fix
     is to make the verify genuinely PASS (so its success path runs), i.e. patch the guest-side digest
     COMPARISON to always-match — a DLL patch (deployable like the digest gate), NOT an Emu.exe patch,
     so the earlier "needs a runtime shim" worry is likely moot. REMAINING: the comparison is spread
     across dynamically-dispatched recompiled guest code (guest 0x80023ea0's body; host address only
     resolvable at runtime) and has not yet been pinned to a single branch; there may also be more than
     one verification layer. Finding and patching it is automatable but still an open, uncertain hunt.

   * **Test L (2026-12-11): the decisive barrier — per-title AOT translation keyed by XBE identity.**
     We DID locate the signature comparison: it is the guest RSA PKCS#1-v1.5 verify, AOT-recompiled
     into static, patchable xeo3 code (`xeo3_622eab6a+0xea1e` = the 20-byte SHA-1 digest memcmp;
     `+0xeb02..+0xeb56` = PKCS#1 padding `00 01 FF..FF 00` checks; `+0xeb58` `mov qword[rbx],1` =
     success; `+0xeb81` `and qword[rbx],0` = fail). A 2-byte patch at file 0xdf81 (`48 83`->`EB D5`,
     redirecting the fail store to the success store) forces the verify to always pass — a clean,
     deployable DLL patch. **But testing it revealed a more fundamental gate that fires first.** With
     the signature byte flipped (any header change) and a vanilla gate, the emulator boots partway
     (allocates ~1.8 GB, initializes the kernel) and then FATALS at ~18 s:
       `Failed to create translated image path from xefu_90c29cfe_b5b4f026_f2458394_ad15ce6a_aee16eb2`
       `FATAL ERROR - Failed to load translated image xefu_90c29cfe_...`
     The official emulator does NOT execute the XBE directly. It loads a **precompiled, per-title
     ahead-of-time (AOT) code translation** — the file `xefu_69c41281_00027bcf.dll` IS Gladius's
     translated code — and the translated-image NAME is derived from the **XBE's identity (header/
     signature hash)**. Change any header byte -> new identity -> the emulator looks for a differently
     named translated image (`xefu_90c29cfe...`) that only Microsoft's offline translator could have
     produced -> fatal. CONSEQUENCES:
       1. **Header edits are blocked outright** (new/grown/relocated sections, new imports) — not by
          the signature verify but by the AOT-image-name lookup. The signature crack is therefore MOOT
          for this goal; defeating it does not help, because the title's code image is missing.
       2. **Native x86 CODE injection is not viable on this emulator.** The title's code runs from the
          precompiled AOT translation, not re-derived from (edited) XBE bytes; the emulator relies on
          matching precompiled images rather than re-translating modified code. (A runtime JIT path
          exists for some blocks, but the main title image is AOT and identity-matched.)
       3. **In-place DATA edits remain the reliable, proven mod surface** (header byte-identical, the
          shipped digest bypass): textures, strings, tables, engine/script data, DogScript — anything
          the game reads from guest memory at runtime. The shipped "native-code-demo" is in fact a
          DATA edit (the UI string "Resume Game"->"Resume GMM"), which is exactly why it works.
       4. **Disc-space expansion (P0) is unaffected** — it is a package/XISO-repack concern that never
          touches the XBE or its translation.
     NET: caveat 1 (no header edits) is not a bug to fix but an architectural property of the official
     emulator's AOT model. Mod strategy should center on DATA/texture/script edits and disc repack,
     not native code. The full signature-verify RE and the automated live-debug harness are retained
     as research; all experiments were reverted and the clean install verified booting (sustained).

   * **Test N (2026-12-11): native code changes DO work — by patching the translated image.** Follow-up
     to Tests L–M: although the XBE's code is never executed, the AOT translation that *is* executed
     (`xefu_a66ef748_*.dll`) is a patchable, integrity-unchecked DLL, and editing it changes behaviour.
     Confirmed end-to-end: a runtime RIP sampler found the hottest game-code loop at RVA `0x1438234`
     (the per-frame timing/vsync busy-wait — guest ~`0x2ac184`, `cmp eax,edi; jb loop` polling a timer
     at guest `[edx]`). Patching its back-edge `jb`(72)→`nop nop` removed the frame cap (game ran, no
     crash); patching it `jb`→`jmp`(EB) made the wait infinite and the game **froze** (user-confirmed:
     cursor dead, menu unresponsive) — then reverted cleanly to a normal boot. So:
       - XBE code edit (HLT at entry) → inert.
       - `xefu_a66ef748` code edit → takes effect (run / freeze as patched).
     TRANSLATION FORMAT (how to patch): blocks are DIRECTLY recompiled (not interpreted). Register
     model: `r15` = guest memory base, `r14` = guest ESP (`lea r14d,[r14±N]` = push/pop), `r12` = a
     CPU-state struct (`[r12-0x3c]` = pending-interrupt flag), and guest GPRs live in host regs
     (e.g. guest `eax` in `eax`, with the 64-bit reg used to form `[reg+r15]` guest-memory operands).
     Each block = an entry hook `mov r8d,<guestPC>; mov r9d,<flags>; call qword[rip+<helper>]`, then the
     directly-translated guest instructions (e.g. `lea r8d,[rbp-D]; inc dword[r15+r8]` = guest
     `inc dword[mem]`), then a chaining epilogue that checks the interrupt flag and sets the next guest
     PC (`mov [rsp+0x20],<next PC>`). LOCATING code: every guest address is embedded as an immediate in
     its block prologue, so a guest VA → host site mapping is just a search for `41 B8 <VA> 41 B9`
     (~91.7k blocks in this image). CAVEATS for a tool: the game-code image is per-title-version named
     (`xefu_a66ef748_4d8f9694_...`), so an Xbox-app update can change it; patches must be located by
     marker + verified against expected host bytes, and re-applied after updates (like the digest
     bypass). Crafting a patch still requires reading the recompiled host code for the target guest
     routine — doable per-change, not a one-click feature. All experiments reverted; install verified
     booting (sustained).

   * **Reproducing the translated-image fault (Test L), step by step.** The point of this procedure is
     to demonstrate the identity-keyed AOT lookup: change one byte of the signed header, and the
     emulator looks for a translated image that does not exist and stops. It is fully reversible and
     touches only the user's own installed copy.

     1. Target. The game's `default.xbe` lives inside the GOD package at
        `C:\XboxGames\Gladius\Content\Game\DefaultPackage` (header file `DefaultPackage`, payload in
        `DefaultPackage.data\Data####`). The XBE header's signature field is 256 bytes at XBE offset
        `0x4`. Changing any header byte changes the XBE identity; `0x4` is a convenient, inert choice
        because the signature is not otherwise interpreted once validation is in play.
     2. Make the change (one byte), via gmm's raw editor, which writes through the package to the XBE
        and records an undo:
            gmm poke "C:\XboxGames\Gladius\Content\Game\DefaultPackage" default.xbe 0x4 hex:b9
        (`b9` is arbitrary — any value different from the current byte works. gmm reads it back and
        prints the exact `gmm unpoke ...` needed to revert.)
     3. Leave the emulator's own files (`xefu_*.dll`, `xeo3_*.dll`, `Emu.exe`) untouched and vanilla.
        No section-digest change is needed — editing only the signature field does not alter any
        section's bytes, so the per-section digests still match on their own.
     4. Launch (`gmm launch`, or normally from the Xbox app) and watch. The emulator starts, brings up
        its kernel and allocates working set to ~1.8 GB over the first ~10 s, then at ~18 s stops with
        the hardware-diagnostics dialog and, in the log, lines of the form:
            GENERAL Failed to create translated image path from xefu_<newhash>_<...>
            GENERAL FATAL ERROR - Failed to load translated image xefu_<newhash>_<...>
        where `<newhash>` differs from the shipped `xefu_69c41281_00027bcf` — that is the renamed
        lookup produced by the one-byte identity change. Log path:
        `%LOCALAPPDATA%\Packages\Xbox360BackwardCompatibil.PrimaryGladius_ksqcvrsvwz2jp\LocalCache\Local\logs\stdout.txt`.
     5. Revert, and confirm a clean boot:
            gmm unpoke "C:\XboxGames\Gladius\Content\Game\DefaultPackage"
        then launch again — it boots and runs normally (sustained > 30 s), confirming the install is
        back to its original state.

     Interpretation: the fault is not a validation rejection and not a corruption of any emulator file;
     it is the identity-keyed AOT image selection failing to find a precompiled translation for the
     modified XBE. This is the same mechanism whether the header byte touched is the signature or any
     other header field, which is why header edits cannot be made to boot on this emulator.

   * **Test M (2026-12-11): where game code lives, and why XBE code edits do nothing.** Pursuing a way
     to enable native code changes, we found the game's code and its execution model:
       - A runtime sampler (scratchpad `sampler.py`: suspend each Emu.exe thread, read RIP, bucket by
         module) shows guest execution in the xeo3 kernel images and in `xefu_a66ef748` — a DIFFERENT,
         5-part-named image than the startup shim `xefu_69c41281`.
       - All translated images (including the 5-part ones) are SHIPPED in the package dir; none is
         generated at runtime. There is no runtime translator — the emulator selects among a fixed set
         of Microsoft-precompiled images.
       - Scanning each image for embedded guest-address immediates: `xefu_a66ef748` is 52 MB and holds
         ~141k game-code block markers spanning guest `0x10000..0x5f0017` — i.e. it IS Gladius's whole
         game code, ahead-of-time translated. (`xefu_69c41281`, 1.6 MB, is only the loader/startup
         shim.)
       - The translation is CALL-THREADED. Each guest basic block is a short host sequence of
         `mov r8d,<guestPC>; mov r9d,<op-selector>; call qword[rip+<handler-table>]` repeated per
         micro-op, then a jump onward. The actual semantics live in shared handler functions selected
         by the op-selector; the per-title image is a baked dispatch stream, not native x86 game logic.
       - DECISIVE TEST: with the digest bypass on (so a `.text` edit is accepted), we overwrote the
         XBE entry point (guest `0x168f57`, XBE file `0x158f57`) with `HLT` bytes (privileged — would
         fault instantly if executed) and booted. The game ran normally (sustained > 40 s). On a system
         that executed the XBE, `HLT` at the entry point would fail immediately. Therefore the XBE's
         code bytes are NOT executed — the precompiled translation is. Editing XBE code is inert.
     CONCLUSION: "native code changes" cannot be achieved by editing the XBE (its code is never run).
     The game's native code is the call-threaded translation in `xefu_a66ef748`, which IS a patchable,
     integrity-unchecked DLL and does execute — so native code modding is *possible in principle* by
     patching that image, but it means editing a baked op-selector/handler-call stream, which requires
     reverse-engineering the call-threaded format and handler semantics (a large, specialised effort),
     not ordinary x86 patching. For game-logic changes the practical levers remain the engine's own
     DogScript VM and data/script/texture edits, which change behaviour without touching native code.
     All experiments reverted; install verified booting with its mods (digest bypass on).


## 8. Emulated hard drive (Microsoft emulator)

Per-user state is in `%LOCALAPPDATA%\Packages\Xbox360BackwardCompatibil.PrimaryGladius_ksqcvrsvwz2jp\LocalCache\Local\`:

| Path | What |
|---|---|
| `VirtualDrive\Harddisk\Cache1\RawPartition` | FATX image (`XTAF`, big-endian, 64 KB clusters, FAT16, cluster 1 at 0x12000, ~2.2 GB). Root holds `Xbox0`, `Xbox1`, `Xbox2` = the original Xbox's `X:`, `Y:`, `Z:` cache partitions |
| `VirtualDrive\Harddisk\Partition1\Compatibility\Xbox1\TDATA`, `UDATA` | Plain Windows folders = original Xbox `E:\TDATA` / `E:\UDATA` (title data `T:`, saves `U:`) |
| `logs\stdout.txt` | Emulator log (hardware detection; `TITLE Fusion exiting, reason = N` on title exit) |
| `Settings.ini` | EmuMenu display/audio settings |

Gladius uses `Z:` as a read cache for the archive (code at `0x1FA260`): on **every** archive open it
recreates `z:\gladius.bec` (`CREATE_ALWAYS`), sizes it to the disc file, writes the header and
entry table, and zeroes `z:\gladius.cba`, a bitmap with one bit per entry (26,558 / 8 + 1 = 3,320
bytes). Entries are copied from disc to the same offset in `z:\gladius.bec` the first time they are
read, in 2 KB sectors. So nothing placed on `Z:` beforehand survives, and the disc copy is always
authoritative. Header field `0x0C` (low 24 bits, flags in the top byte) is rounded up to 0x800 and
used as an allocation size; that rounded value is what differs in the cached header.

## 9. Disc space budget (Microsoft emulator)

The package size is fixed by the signed header, and code can't be patched (§7), so mods must fit in
the existing 3,382 MB volume.

| Source | Size |
|---|---|
| Gaps between files (largest 34 MB, then 29, 20, 11, 10) | 129 MB |
| Recompressing archive entries with zlib level 9 (sampled: PTTP 96.5%, VERS 96.4%, text 93.8%) | ~16 MB |
| Zero padding inside files | ~2 MB |
| Archive textures today (PTTP, 3,106 unique) | 242 MB stored / 415 MB raw |
| Audio (`data/Audio`, arena banks 1,476 MB, voice 441 MB, music 220 MB) | 2,364 MB |
| Movies (`data/movies`) | 411 MB |

`gladius.bec` is followed directly by `default.xbe`, and the volume has no free tail. Growing the
archive therefore means relocating the files after it (allowed: directory entries and file data
are data blocks, and `default.xbe`'s bytes don't change) and/or freeing space by re-encoding audio
or movies. Doubling every texture's resolution would need roughly +1.2 GB raw, so full HD texture
packs need xemu (where GMM builds the image and size is not fixed) and a RAM budget either way
(64 MB console).

## 10. XDVDFS directory encoding (verified)

Checked against all 252 directories of the original disc (the unmodified backup package, whose SVOD
hash tree is consistent). `XdvdfsDirectory.Encode` reproduces every one byte for byte
(`RealDiscTests`, run with `GMM_ORIGINAL_PACKAGE` set to that package).

* Volume descriptor: magic, u32 root sector, u32 root size, FILETIME at 0x1C, zeros, magic again at 0x7EC.
* Record: u16 left, u16 right (4-byte units from the directory start, 0 = none), u32 sector, u32 size,
  u8 attributes, u8 name length, name. Padded with 0xFF to 4 bytes.
* Tree order: bytes compared with ASCII a-z uppercased (so `_` sorts after letters). Each subtree's
  root is the **lower** middle of its sorted range; records are laid out in pre-order. Choosing the
  upper middle instead misses 6 of the 252 directories.
* A record never crosses a 0x800 sector: the rest of the sector is 0xFF and the record starts the next
  one. Directory sizes are whole sectors, tail 0xFF.
* Attributes: every file 0x80, every directory 0x10. No empty files or directories exist, so GMM
  refuses to write them rather than guess their encoding.
* Data order on the disc is not by name: movies start at sector 64,164 and `gladius.bec` and
  `default.xbe` come last. `XisoBuilder` keeps the original relative order.

### XISO output (`gmm build-xiso`)

* Vanilla image: 3,252,871,168 bytes (the GOD volume's 129 MB of gaps are gone). `gmm disc-hash` of
  the image and of the package match for all 766 files.
* With the current mod list (texture-remaster-xbox, demo-script-text, skip-intro-movie,
  fast-cutscenes; 564 archive entries replaced), `gladius.bec` grows from 472,020,992 bytes to
  781,342,720 when changes are appended, or 725,876,639 with `--compact`. 47 MB of that difference
  is replaced payloads left behind by appending; the rest is recompression.
* **Open risk, inferred:** the game recreates `z:\gladius.bec` at the archive's full size on every
  open (§8). The three cache partitions share a ~2.2 GB image, so Z: is about 750 MB. An archive
  near or past that may fail to cache, and the game's handling of that failure is unknown. The
  chained-archive lookup (§4, `$$\lang_ENG.bec`) may be a way to add content without growing
  `gladius.bec`. Both need testing in xemu.
* Not yet tested: booting either image in xemu.

## 11. Experiments still to run (continued)

2. Find the save location and format after a first launch.
3. Confirm max local players (2 confirmed; 4 believed).
4. Identify the battle turn loop, action selection for human units, and swing-meter resolution.
