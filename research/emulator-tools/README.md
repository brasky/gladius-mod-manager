# Emulator research tools (proof-of-concept / live-debug harness)

These Python scripts are the throwaway-grade proof-of-concept harness used to reverse-engineer how
the **official Microsoft Xbox Original backward-compatibility emulator** runs Gladius, and to answer
the question *"can we make native code / header changes to the game?"*.

They are kept for reference and reproducibility. They are **not** part of the `gmm` build and are not
needed to use the mod manager. The conclusions they produced are written up in
[`../../docs/research/platform-and-formats.md`](../../docs/research/platform-and-formats.md) — see
**Tests H through M** in section 7.

> Scope: all of this targets the official emulator on the user's own machine, modding a game they own.
> Nothing here is required for normal modding — the shipped, reliable mod surface is data / script /
> texture edits and the engine's DogScript VM.

## Headline finding

The emulator does **not** execute the XBE directly. It loads a set of Microsoft-precompiled,
**ahead-of-time (AOT) translated images**, selected by a hash of the XBE's identity:

- `xefu_69c41281_*.dll` (~1.6 MB) — the loader / startup shim.
- `xefu_a66ef748_*.dll` (~52 MB) — **Gladius's entire game code**, AOT-translated (~141k guest blocks,
  guest `0x10000..0x5f0017`), in a **call-threaded** form (each block is a sequence of
  `mov r8d,<guestPC>; mov r9d,<op-selector>; call [handler_table[op]]`).

Consequences, each demonstrated with the tools here:

1. **Changing any XBE header byte** makes the emulator look for a differently-named translated image
   that does not exist → fatal `Failed to load translated image` at ~18 s. (Test L.)
2. **Editing XBE code bytes is inert.** Overwriting the entry point with `HLT` (which would fault
   instantly if executed) and booting → the game runs normally. The XBE's code is never run; the
   precompiled translation is. (Test M.)
3. Native code *can* only be changed by patching the translated image (`xefu_a66ef748`) itself — it is
   a patchable, integrity-unchecked DLL that does execute — but it is a baked op-selector/handler-call
   stream, so meaningful edits require reverse-engineering the call-threaded format, not ordinary x86
   patching.

## Requirements

- Windows (x64), Python 3.11+.
- `pip install capstone` (disassembly; used by `emutrace.py` and `crashinfo.py`).
- The Gladius BC title installed, and `gmm` built (for `gmm launch` / `gmm poke` / `gmm emu-patch`).
- Run the scripts from this directory (they resolve sibling imports via their own path), e.g.
  `python -I emudbg.py probe`.

These scripts attach to / read / write the running `Emu.exe` via the Win32 debug and process APIs.
They are destructive to a *running* game session only (they can park, break into, or terminate it);
they never modify installed files themselves — file edits are done through `gmm`. Terminate is done
via `OpenProcess(PROCESS_TERMINATE)+TerminateProcess` because `taskkill` needs elevation this context
lacks.

## The tools

| Script | What it does |
|---|---|
| `emudbg.py` | Base utilities + CLI. `probe` (find Emu.exe, enumerate modules, read patched DLL bytes in memory), `candebug` (test `DebugActiveProcess`), `dump` (dump Emu.exe code regions to `emu_code.bin`), `waitpark` (block until Emu.exe is running and parked at the xefu spin — used to synchronise the automated launch→trace cycle). Importable: `find_pids`, `modules`, `rpm`, `k32`. |
| `emutrace.py` | The live tracer. Requires a spin-wait (`EB FE`) patched into the xefu DLL at the verify entry so booting parks the loader thread. Attaches via the Win32 debug API, breaks in, sets software + hardware (DR0/DR7) breakpoints to follow the SHA-1 digest from the native hasher into the guest-side comparison, and dumps the consumer sites to `verify_emu.bin`. Provides `make_ctx()` (16-byte-aligned `CONTEXT_AMD64`) and `modinfo()`. |
| `crashinfo.py` | Reproduces the header-edit crash under the debugger: parks at the spin, forces the header gate open in memory, releases, and captures the first-chance access violation (faulting instruction, registers, disassembly) — showing it lands in the XBE relocation/import-fixup loop because the verify's success-path setup was skipped. |
| `sampler.py` | Suspends each Emu.exe thread briefly, reads RIP, and buckets by module — revealing which image the game actually executes in (this is how `xefu_a66ef748` was identified as the game-code image vs. the kernel images and the dynamic JIT region). |
| `pe.py` | Minimal PE parser (section table, RVA↔file-offset) used by the static-analysis one-liners. |

## Typical automated cycle (no manual restarts)

1. Patch a spin-wait into the xefu DLL (parks boot at the verify) and/or `gmm poke` the XBE for the
   experiment.
2. `gmm launch`, then `python -I emudbg.py waitpark` to wait for the parked state.
3. Run `emutrace.py` / `crashinfo.py` / `sampler.py` as needed.
4. Terminate Emu.exe via the API, revert the spin / poke, and verify a clean boot.

All experiments in the write-up were reverted afterwards and the install verified booting.
