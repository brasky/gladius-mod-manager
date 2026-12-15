# Gladius Mod Manager: architecture

Status: draft v0.1 (2026-12-10). Research and facts this design relies on are in
[research/platform-and-formats.md](research/platform-and-formats.md).

## 1. Goals and principles

**Goals**
1. Let people make and share **asset mods** (textures, models, audio, text) and **gameplay mods**
   (stats, skills, items, encounters, AI, rules) for *Gladius*.
2. Let mods compose: several mods enabled at once, with conflicts detected and reported.
3. Support **online multiplayer** for battles via game-level netcode (deterministic command lockstep),
   including when mods are installed.
4. Keep the game preservable: vanilla files are always recoverable (backup + restore); every build is
   reproducible.

**Principles**
* **Backups.** GMM backs up affected files before changing the installation.
  Each install starts with the original files.
* **No game content in the repo.** Only code, docs, and derived metadata (paths, offsets, hashes).
  Users supply their own copy of the game.
* **Data first, code second.** Most mods should be data (token edits, assets). Code patches are
  for what data can't express, and they go through a managed patch layer.

## 2. Runtime targets

| | Windows emulator | xemu (open source emulator) | Real hardware |
|---|---|---|---|
| Asset/gameplay mods | If the integrity test passes (research §7) | Yes, XISO output | Yes, XISO |
| Code (XBE) mods | Same condition | Yes | Yes |
| Online multiplayer (game-level) | **No** (closed emulator, no memory bridge) | **Primary target** | Possible later, via the console NIC |
| Interim "remote local play" | Yes, via Parsec / Steam Remote Play | Yes | n/a |

## 3. System overview

```
                 ┌───────────────────────── host PC (.NET 10) ──────────────────────────┐
 user's game ───▶│ Gladius.Formats   GOD/SVOD, XDVDFS, BEC, PTTP, VERS readers/writers   │
 (read-only)     │ Gladius.Tokens    token parser / serializer / field-level patching    │
                 │ Gladius.Xbe       XBE model, section add, patch apply, COFF linker     │
                 │                   (Iced for x86 encode/decode)                         │
                 │ Gladius.Build     resolve mods → merge → emit XISO / GOD + fingerprint │
                 │ Gladius.Bridge    host⇄guest mailbox over emulator memory (xemu)       │
                 │ Gladius.Net       sessions, lockstep protocol, transport               │
                 │ gmm (CLI)  ·  Gladius.Manager (Avalonia GUI)                           │
                 └──────────────┬───────────────────────────────────┬────────────────────┘
                                │ builds                            │ mailbox (shared RAM / GDB)
                                ▼                                   ▼
                 ┌──────────────────────────── emulated console (xemu) ─────────────────────┐
                 │ default.xbe (patched) + guest payload (C / x86 asm in a new section)   │
                 │   hooks: turn loop · human action input · swing meter · RNG · hashes   │
                 └────────────────────────────────────────────────────────────────────────┘
                                ▲
                                │ TCP/WebSocket (phase 1), UDP/QUIC P2P (phase 2)
                 ┌──────────────┴──────────────┐
                 │ Gladius.Server (ASP.NET Core)│ lobby, relay, version/mod-set matching
                 └─────────────────────────────┘
```

## 4. Components

| Component | Responsibility | Notes |
|---|---|---|
| **Gladius.Formats** | Container and asset codecs. | GOD/SVOD, XDVDFS, BEC and PAK1 (`data/buildpaks/`) are verified against the real game. Also handles DogScript string tables and compiled `.tok.brf` skills. |
| **Gladius.Tokens** | Lossless parse/serialize of the engine's `KEY: values` text files; field-level patch application. | Must round-trip byte-for-byte (CRLF, tabs, comments) so unchanged files produce identical output. |
| **Gladius.Textures** | PTTP bundle ⇄ PNG/DDS (unswizzle, DXT decode/encode). | Format still to be decoded. |
| **Gladius.Xbe** | XBE parse/rebuild, add sections, apply byte/asm patches, link guest COFF objects against a game symbol map. | Every patch declares the address ranges it touches; overlapping patches are rejected at build time. |
| **guest/** (C + asm) | Code that runs *inside* the game: hooks, mailbox, RNG split, state hashing. | Built with clang (`i386`, freestanding), linked by Gladius.Xbe. |
| **Gladius.Build** | Resolve mod set → merge → emit BEC, XDVDFS image, optionally GOD; compute the **mod-set fingerprint**. | Deterministic output: same inputs produce byte-identical outputs. |
| **Gladius.Bridge** | Read/write the mailbox in emulated RAM. | Backends: xemu shared RAM, xemu GDB stub; see §8.6. |
| **Gladius.Net** | Lobby client, lockstep session, transport, replay logs. | |
| **Gladius.Server** | Lobby, matchmaking, relay. | Small; self-hostable by the community. |
| **gmm / Gladius.Manager** | CLI for modders and CI; GUI for players. | GUI is cross-platform because xemu users are often on Linux / Steam Deck. |

## 5. Mod package format

This section sketches future features. Use the [patch reference](patch-reference.md) for working syntax.

```
mods/<mod-id>/
  mod.toml
  files/data/...                      whole-file replacements at real archive paths
  patches/data/config/skills.tok.toml field-level token edits
  textures/data/.../<bundle>/<name>.png
  xbe/<patch>.toml (+ guest/*.c)      code patches (address-declared)
```

`mod.toml` (sketch):

```toml
id = "better-balance"
version = "1.2.0"
name = "Better Balance"
requires = { gmm = ">=0.3", game = "4C410008" }
load_after = ["community-fixes"]
conflicts = []
sync = "gameplay"   # "cosmetic" | "gameplay" - gameplay mods must match between online peers
```

**Token patches** address records by key rather than by line, so two mods can touch different
skills in `skills.tok` without conflicting:

```toml
[[edit]]
file = "data/config/skills.tok"
record = { SKILLNAME = "Barbarian Cleave" }
set = { SKILLPOWER = "12" }
```

The exact record keys get decided per file type once `Gladius.Tokens` exists. Compiled sidecars
are handled: GMM recompiles `skills.tok` into `gamestartup.pak` at build time and copies other
edited loose files into the paks that hold them
(see [buildpaks](research/platform-and-formats.md#buildpaks)).

## 6. Build pipeline

1. **Ingest** the user's game (GOD package or XISO). Verify against known hashes of vanilla files
   so the build input is known-good.
2. **Resolve** enabled mods: versions, dependencies, load order. Detect conflicts (same file
   replaced twice; same record field set twice; overlapping XBE patch ranges).
3. **Merge:** files → token patches → texture re-encode → XBE patches + guest link.
   Then sync the preload packs. Edited files the game reads from `data/buildpaks/*.pak` are
   copied in, and `skills.tok` is recompiled to `skills.tok.brf`
   ([BuildPakSync](../src/Gladius.Build/BuildPakSync.cs)).
4. **Emit**
   * a BEC with a rewritten table: unchanged payloads copied verbatim, new ones appended, flags
     preserved, sorted by hash;
   * an XDVDFS image (XISO) for xemu / hardware;
   * a GOD package, only if the integrity test shows the Windows emulator accepts it.
5. **Fingerprint:** SHA-256 over the canonical list of (path, content hash) for every
   sync-relevant file plus the patched XBE. Peers compare it before an online match.

Two-tier option: once XBE patching exists, load a small `mod.bec` through the engine's existing
archive chain. This avoids rewriting the 472 MB archive on every build and makes iteration fast.

## 7. Guest code and XBE patching

* **Guest constraints:** Pentium III (i386 + SSE1, no SSE2), no OS beyond the guest kernel, the
  game's own heap, 64 MB total RAM. Code lives in a new XBE section at a fixed address.
* **Toolchain:** `clang -target i386-pc-windows-msvc -march=pentium3 -ffreestanding -fno-builtin
  -fno-stack-protector -O2 -c`. This produces COFF objects. Gladius.Xbe links them:
  1. applies relocations;
  2. resolves `extern` game functions and globals from `game-symbols.toml` (addresses we
     reverse-engineer, e.g. `g_rng_state = 0x004CA344`);
  3. writes trampolines with Iced.
* **Calling conventions** follow MSVC 7: `__thiscall` for engine methods, `__cdecl` / `__stdcall`
  elsewhere. Clang supports all of them.
* **Patch kinds:**
  * byte patches;
  * instruction rewrites, e.g. retargeting a memory operand;
  * hook trampolines: detour + relocated prologue;
  * data-table edits.

### 7.1 Mod API surface

The proposed API has three levels. See [current support](patch-reference.md) before writing a mod.

| Level | Runs | API | Component |
|---|---|---|---|
| Data | Build time | Declarative patches (`set`, `edit`, `add`, `remove`, `replace`) over token files; file replacement; PNG textures | Gladius.Tokens, Gladius.Textures |
| Build scripts | Build time, on the PC | C# `IBuildScript` over a typed game-data model (`Gladius.ModSdk`) | Gladius.Build |
| Code mods | In the game | C SDK `gmm.h`: event subscriptions + state functions | guest/ runtime + Gladius.Xbe |

**Event dispatch.** GMM owns every hook. Each engine hook site gets exactly one
GMM trampoline, which calls the registered handlers of all mods in load order. Mods never
detour game code themselves, so two mods can't fight over the same instruction bytes. Handlers can
return `CONTINUE` / `CANCEL` and may mutate the event struct where the event allows it.

**Shared with netplay.** The netplay hooks (§8.4) and the mod events are the same mechanism.
`battle_start`, `turn_start/end`, `action_chosen`, `swing_meter` and `frame` are built once
and serve both. Online, event handlers run on every peer. Their effect on gameplay is
deterministic as long as they use `gmm_rand()` (the gameplay RNG stream) and event data only.

**Build scripts run untrusted code** on the user's PC; code mods run untrusted code in the
emulator. The Manager labels both and requires opt-in. Sandboxing build scripts (separate process,
no network or filesystem access beyond the build workspace) is an M2 design item.

## 8. Online multiplayer (game-level netcode)

### 8.1 Model

**Deterministic command lockstep**, 1v1 to start (the engine's `BattleHumanVsHuman` mode).
Each player runs their own xemu with an identical build (same fingerprint). Peers exchange only
**commands** and **checksums**, never video or raw input. Gladius is turn-based, so latency barely
matters and bandwidth is a few hundred bytes per turn.

### 8.2 What must agree

| When | Data |
|---|---|
| Lobby | GMM version, build fingerprint, game build hash |
| Match setup | both schools (roster, stats, equipment, skills), arena/encounter, rules, **RNG seed** |
| Each action | turn #, unit id, action (move / skill / item / wait), target tile/unit, **swing-meter result** |
| Turn boundary | RNG state + hash of battle state (units, HP, positions, statuses) |

The swing meter is a timing minigame. The *acting* player's client measures it locally and sends
the resulting quantized value. The other client applies that value instead of replaying the timing.

### 8.3 Determinism problem: shared RNG (verified)

The game uses one global LCG at `0x004CA344` (`x = x*214013 + 0x26A247`), inlined at about 180
sites, and **visual effects draw from it as well as gameplay** (e.g. particle code at `0x1B7998`).
Effects are frame-rate and camera dependent, so two machines would consume the RNG differently and
desync. Plan:

1. **Partition the RNG.** Classify every inlined site as *gameplay* or *presentation*. Use static
   caller analysis plus dynamic tracing in xemu: log which sites fire during battle resolution vs.
   rendering. Rewrite the memory operand of presentation sites to a second state variable in our
   section. This is a mechanical Iced rewrite once the classification exists.
2. **Seed** the gameplay RNG from the match seed when battle starts.
3. **Check** gameplay RNG state + battle-state hash at every turn boundary. A mismatch is reported
   immediately with both command logs attached, which makes desyncs debuggable.
4. **Other nondeterminism to audit:** frame-time (`dt`) use in gameplay, CRT `rand()` (0x275D6B),
   uninitialized memory, timers, AI think-time limits.

**Fallback if full determinism proves impractical: host-authoritative results.** The host resolves
each action and sends the outcome (hit/miss, damage, effects). The client injects it. This is more
hooks and less elegant, so we only choose it if §8.3 fails.

### 8.4 Guest hooks (to be located by reverse engineering)

| Hook | Purpose |
|---|---|
| Human action selection | Local team: publish chosen command to mailbox. Remote team: wait for and apply a command from mailbox (show "waiting for opponent"). |
| Swing-meter resolution | Local: publish result. Remote: override result. |
| Turn start/end | Exchange RNG state + state hash; turn counter. |
| Battle setup | Inject remote school, seed RNG, select arena/rules. |
| Per-frame tick | Poll mailbox without blocking the emulated CPU. |
| Pause/menus | Disable actions that would diverge (e.g. quitting, debug options). |

### 8.5 Mailbox ABI

A fixed-address struct in a new XBE section (`.gmmnet`). Both sides only append to their own ring
and advance their own read cursor. No locks are needed: single writer per field, plus sequence
numbers.

```c
struct gmm_mailbox {            // little-endian, at fixed VA
    char     magic[4];          // "GMMN"
    uint16_t abi_version;
    uint16_t flags;             // guest: in_battle, waiting_remote, ...
    uint32_t guest_heartbeat;   // incremented each frame by guest
    uint32_t host_heartbeat;    // incremented by bridge
    struct ring to_host;        // guest → host: local commands, turn hashes, events
    struct ring to_guest;       // host → guest: remote commands, seed, school blobs
};
struct ring { uint32_t write_seq, read_seq; uint8_t slots[32][64]; };
```

### 8.6 Bridge backends (xemu)

Ordered by preference. Each one needs a PoC first:

1. **Shared guest RAM.** If xemu/QEMU can back guest RAM with a shared memory file
   (`memory-backend-file,share=on`), .NET maps it with `MemoryMappedFile` and gets zero-copy
   access. Needs a check of what xemu exposes.
2. **GDB remote stub.** xemu has QEMU's gdbstub. .NET implements the RSP client (`m`/`M` packets).
   Risk: memory access may require pausing the VM; measure the cost at 30–60 Hz polling.
3. **Small xemu patch.** Export a named shared-memory window over the guest physical range of
   `.gmmnet`. This is a few hundred lines of C, and we'd try to get it accepted upstream.

The Windows emulator is **not** a netplay target: guest memory inside its translated-code
process has no supported access path.

### 8.7 Transport and protocol

* **Phase 1:** TCP/WebSocket through `Gladius.Server`, which relays. It's NAT-proof and works on
  every OS, and turn-based play doesn't need UDP.
* **Phase 2 (optional):** direct P2P (UDP hole punching or QUIC) with relay fallback.
* **Messages:** `Hello`, `MatchOffer/Accept`, `School`, `MatchStart(seed)`, `Command`,
  `TurnCheck(rng, hash)`, `Chat`, `Resign`, `Desync`. Serialized with MessagePack or
  System.Text.Json source generators. Versioned via `abi_version` + protocol version.
* **Command log** = replay file. The same log drives spectators, replays, and desync triage.

### 8.8 Session flow

```
A (host)                    Server                    B
  │── Hello(fp) ─────────────▶│◀──────────── Hello(fp) ─│
  │◀──────── match found (fingerprints equal) ────────▶│
  │── School(A) ─────────────▶│──────────────────────▶ │
  │◀─────────────────────────│◀──────────── School(B) ─│
  │── MatchStart(seed, arena) ▶│─────────────────────▶ │   both guests load battle, seed RNG
  │   turn n: acting side sends Command; other side applies it
  │◀────── TurnCheck(n, rng, hash) both ways ─────────▶│   mismatch → Desync + logs
```

## 9. Language analysis

### 9.1 What each layer needs

| Layer | Hard requirements |
|---|---|
| Format codecs and build | Fast binary I/O over GBs, zlib, image codecs, determinism, testability |
| XBE patching / linking | x86-32 assemble/disassemble, COFF parsing, precise byte control |
| Guest code | Must run **inside the emulated console**: freestanding i386, no runtime, tiny footprint, MSVC ABI |
| Bridge | Shared memory / sockets, low-latency polling, cross-platform |
| Netcode and server | Async networking, serialization, easy hosting |
| GUI | Cross-platform desktop (Windows + Linux/Steam Deck for xemu users) |
| Community | Approachable for modders; good docs/tooling; easy contribution |

### 9.2 Candidates

| | C# / .NET 10 | C++ | Rust | Python | C (guest only) |
|---|---|---|---|---|---|
| Codecs / build | ★★★ `Span<T>`, `BinaryPrimitives`, built-in `ZLibStream` | ★★★ | ★★★ | ★★ fine for PoCs, slow and loose at scale | — |
| x86 patching | ★★★ **Iced** (fast, full x86 encoder/decoder, MIT) | ★★★ Zydis/asmjit | ★★★ iced-x86 (same lib) | ★★ capstone/keystone bindings | — |
| Guest code | ✗ needs a runtime + GC; no i386 freestanding target | ★★ possible, but C++ runtime features must be avoided | ★★ `no_std` i686 works, but MSVC-ABI interop is clunky | ✗ | ★★★ natural fit |
| Bridge | ★★★ `MemoryMappedFile`, sockets | ★★★ | ★★★ | ★★ | — |
| Netcode / server | ★★★ ASP.NET Core, `System.Net.Sockets`, (QUIC where msquic exists) | ★★ more plumbing | ★★★ tokio | ★★ | — |
| GUI | ★★★ Avalonia (cross-platform), WinUI | ★★ Qt | ★★ egui/Tauri | ★ | — |
| Modder accessibility | ★★★ | ★ | ★★ | ★★★ | ★★ |
| Fit with this stack | EmuMenu itself is .NET 8 | — | — | Current PoCs | — |

### 9.3 Verdict

**Yes, GMM can be written in .NET, with one exception: code that runs inside the
emulated console.**

* **.NET 10 (LTS)** for everything on the host: formats, build pipeline, XBE patcher/linker, bridge,
  netcode, server, CLI, GUI. Proof: `Gladius.Formats` reads all 26,558 archive entries straight
  from the installed GOD package in about 2.4 s, with byte-exact sizes.
* **C + small amounts of x86 asm** for guest payloads, compiled with clang and **linked by our .NET
  tooling**, so modders never need a separate linker. .NET cannot target this environment: the
  CLR/NativeAOT runtimes need an OS and a GC, and the guest is a 64 MB i386 machine already in use
  by the game. Experimental "zero-runtime" C# compilers exist, but they're a poor base for
  something this low-level.
* **Python** stays as the language of the throwaway PoCs in `poc/python`. Nothing new is built on it.
* **Not chosen:** C++ and Rust, which would be equally capable for host code. .NET wins on
  productivity, the Iced/Avalonia/ASP.NET ecosystem, and accessibility for modders.

**Library shortlist** (check licenses before adopting):
* Iced: MIT.
* Avalonia: MIT.
* Tomlyn: BSD-2.
* MessagePack-CSharp: MIT.
* Images: BCnEncoder.Net (MIT) + SkiaSharp (MIT). ImageSharp's split license needs checking.
* Avoid `System.IO.Hashing.Crc32` for BEC: the engine's CRC uses non-standard init/xorout.
* ZLibStream output headers differ from the originals (`78 01`). The engine's inflater should
  accept any valid zlib stream; confirm in M1.
* `System.Net.Quic` requires msquic: built into Windows, a package on Linux, unsupported on macOS.
  This is why phase 1 uses TCP/WebSocket.

## 10. Repository layout

```
docs/                       design (this file), research notes, ADRs (later)
data/known-paths.txt        recovered archive paths (no game content)
poc/python/                 original research scripts (reference only)
src/Gladius.Formats/        container + asset codecs              [exists: read-only GOD, XISO, XDVDFS, BEC]
src/Gladius.Cli/            gmm command-line tool                  [exists]
src/Gladius.Tokens/         token files                            [M2]
src/Gladius.Textures/       PTTP                                   [M2]
src/Gladius.Xbe/            XBE + patching + COFF linker           [M3]
src/Gladius.Build/          mod resolution + emit                  [M1-M2]
src/Gladius.Bridge/         emulator memory mailbox                [M4]
src/Gladius.Net/            lockstep + transport                   [M5]
src/Gladius.Server/         lobby / relay                          [M5]
src/Gladius.Manager/        Avalonia local manager                 [exists]
guest/                      C/asm payloads + game-symbols.toml     [M3+]
tests/                      unit tests (synthetic data); game-file tests opt-in via env var
```

## 11. Roadmap

### Player workflow

The local manager can ship independently of multiplayer. Both clients use `Gladius.Build`
for folder discovery, settings validation, ordered profiles and patch resolution. Installed
mods come from the last successful install record. Other known folders remain available with
their saved settings. The desktop runs the adjacent `gmm` player commands for changes and launch,
displaying their output. Advanced `gmm mods` commands still support staged changes.
This keeps one backup and recovery implementation. The desktop currently targets Windows
packages for installation. XISO creation remains a CLI command.

Next steps in order of player impact

1. Preview conflicts and removals before writing. Incremental installs already plan from
   the original backup files before modifying the package. Extend this to full installs
   and retain the previous working mod set if a write fails.
2. Return structured progress, warnings and results from a shared installer service.
   Test both clients against the same synthetic package and verify rollback after a failed write.
3. Remember verified game and library locations, add a desktop XISO destination and test
   the full workflow on Linux. Keep archive import separate from the [GitHub registry](registry.md), which downloads only the files listed at a pinned commit.

### Longer-term milestones

| Milestone | Deliverable | Exit criteria |
|---|---|---|
| **M0** ✅ | Research + read-only .NET readers | `gmm bec-verify` passes on the installed game |
| **M1** | BEC writer, XDVDFS (XISO) writer; integrity test on the Windows emulator | A one-line `gametweaks.tok` change visibly works in xemu; GOD viability known |
| **M2** | Tokens library, mod manifest, build pipeline, PTTP decode | Two mods editing the same file merge cleanly; one texture replaced in-game |
| **M3** | XBE layer: new section, Iced patches, clang→COFF link, symbol map | A C payload runs in-game (e.g. on-screen version/debug toggle) |
| **M4** | Netplay research: battle loop, human input, swing meter, RNG site classification; bridge PoC | .NET reads/writes the guest mailbox at ≥30 Hz in xemu; RNG sites classified |
| **M5** | Netplay alpha: 1v1 exhibition over the relay, turn checks, replays | 20 consecutive online battles without desync |
| **M6** | Manager lobby UX, spectating and online profiles | Non-technical users can install mods and play online |

## 12. Risks and open questions

| Risk | Impact | Mitigation |
|---|---|---|
| Windows emulator rejects modified packages | Mods are xemu/hardware-only | Integrity test early (M1); xemu is the design's primary target anyway |
| Gameplay depends on frame time or other hidden nondeterminism | Lockstep desyncs | Turn checks catch it early; host-authoritative fallback |
| RNG site classification is wrong | Subtle desyncs | Dynamic tracing plus long soak tests; per-turn RNG check pinpoints the turn |
| Compiled sidecars (`*_strings.bin`, `*_lines.bin`) need regeneration | Token edits ignored or crash | Resolved: format reversed, GMM recompiles into `gamestartup.pak` |
| No supported xemu memory-access path at needed rate | Bridge blocked | Three backend options; upstreamable patch as last resort |
| 64 MB RAM budget | Big texture or guest code mods crash | Build-time budget report per bundle; keep guest payload small |
| Installed package updated by the launcher | Ingest breaks | Vanilla-hash verification at ingest; offsets keyed by XBE hash |
| Remaining archive paths unnamed | Modders see hashes | Keep growing `known-paths.txt`; unnamed files extract by hash + guessed extension |
