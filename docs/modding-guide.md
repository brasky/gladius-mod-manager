# Using and making mods

A plain-language guide to how the Gladius Mod Manager will work for **players** (installing mods)
and **mod authors** (making them).

> **Status:** this describes the planned experience. Today GMM can only *read* the game
> (see the [README](../README.md)). Installing and building mods arrives in milestones M1–M3, and the
> in-game event hooks arrive alongside netplay (M3–M5). See [architecture.md](architecture.md).

---

## The one rule

**You can always get your original game back.** GMM combines your copy of Gladius with the
mods you've enabled and writes the result into the installed game, so you play it from the Xbox app
as usual. Before the first change it backs up the original files; `gmm restore` (or the Xbox
app's *Repair*) brings vanilla back.

```
 your game (backed up) ─┐
                        ├─▶  build  ─▶  installed game  ─▶  play from the Xbox app
 your enabled mods ─────┘
```

---

## Part 1: For players

### First-time setup
1. Install **Gladius Mod Manager** (or just the `gmm` command-line tool).
2. On first launch it finds your game (`C:\XboxGames\Gladius\...`) and checks it's an unmodified
   copy. You can point it somewhere else if it's installed elsewhere.
3. Tell it where **xemu** is. Modded builds are played in xemu. They might also run in the Xbox app's
   emulator; that's still being tested.

### Installing a mod
1. Download a mod. Mods are single files ending in **`.gmm`**.
2. Drag it onto the Manager (or click **Add mod**).
3. Tick it to enable it. Use the arrows to change **load order** if you have several mods.
   Mods lower in the list win when two mods change the same thing.
4. Click **Build & Play**. The first build takes a minute; later builds only redo what changed.

Mods with options (e.g. "enemy health multiplier") show a **Settings** button. Change the
values and rebuild.

### Removing or updating a mod
Untick or remove it and click **Build & Play** again. To update, add the newer `.gmm`; the
Manager replaces the old version.

### What the Manager will warn you about

| Message | Meaning | What to do |
|---|---|---|
| **Conflict** | Two mods change the same thing | Pick which one wins by reordering, or disable one |
| **Missing dependency** | A mod needs another mod | Install the mod it names |
| **Contains code** | The mod runs custom code in the game or during the build | Only enable it if you trust the author (see below) |
| **Not online-compatible** | The mod hasn't been checked for multiplayer | It still works offline |

### Playing online
1. Click **Play Online** and join or host a match.
2. Both players must have the **same gameplay mods** (same versions). The Manager compares a
   fingerprint of your builds and, if they differ, lists exactly which mods don't match.
3. Cosmetic-only mods (textures, sounds) **don't** need to match. Your opponent can use different
   ones.

### Command-line equivalents

```
gmm mods add better-balance.gmm
gmm mods enable better-balance
gmm mods order better-balance --after community-fixes
gmm build
gmm play
```

---

## Part 2: For mod authors

### Do I need to write code?

Usually not. There are three levels, and most mods only need the first:

| Level | You write | Good for | Needs code? |
|---|---|---|---|
| **1. Data mods** | Replacement files, small "patch" files, PNG images | Balance changes, new items/skills, new encounters, text, textures | No |
| **2. Build scripts** | A short C# script that edits game data at build time | Sweeping changes ("all enemies +20% HP"), generated content, mod settings | Yes, C# |
| **3. Code mods** | C code that runs *inside the game* and reacts to events | New mechanics, UI, rules the data files can't express | Yes, C |

### What a mod looks like

A mod is a folder (zipped into a `.gmm` file to share):

```
better-balance/
├── mod.toml                     ← required: name, version, etc.
├── files/                       ← whole files that replace the game's
│   └── data/config/gametweaks.tok
├── patches/                     ← small edits to the game's text files
│   └── skills.toml
├── textures/                    ← PNGs that replace in-game textures
│   └── data/.../valens_armor.png
├── scripts/                     ← (level 2) build scripts
│   └── ScaleEnemies.cs
└── code/                        ← (level 3) in-game code
    └── main.c
```

Only `mod.toml` is required. Include just the folders you use.

### `mod.toml`

```toml
id      = "better-balance"          # unique, lowercase, no spaces
name    = "Better Balance"
version = "1.2.0"                   # bump this when you release changes
authors = ["Your Name"]
description = "Tones down Barbarian damage and speeds up battles."

game      = "4C410008"              # Gladius (Xbox)
gmm       = ">=1.0"

# "cosmetic" = looks/sounds only, doesn't affect online play
# "gameplay" = changes rules/stats; online opponents must have the same version
sync = "gameplay"

[dependencies]
community-fixes = ">=2.0"

[load_order]
after = ["community-fixes"]

# Optional: options players can change in the Manager
[settings.enemy_hp_multiplier]
type    = "number"
default = 1.0
min     = 0.5
max     = 3.0
label   = "Enemy health multiplier"
```

### Level 1a: replacing whole files

Put the file under `files/` at the **same path it has inside the game**. To find paths, run
`gmm bec-ls` or extract the game with `gmm bec-extract`.

```
files/data/config/gametweaks.tok    replaces    data/config/gametweaks.tok
```

For entries with unknown paths, use the exact filename from `gmm bec-extract` under
`files/_unnamed/`, such as `files/_unnamed/cd3033c7.ptx`. The eight hexadecimal digits
identify the archive entry. Xbox texture replacements must be native PTX bundles. The installer
can repack oversized entries within the fixed signed disc capacity.

This is simple, but two mods replacing the same file always conflict. For text files, prefer
patches.

### Level 1b: patching text files (recommended)

Most of Gladius's rules live in readable text files, for example `data/config/gametweaks.tok`:

```
// Battle: the base Move order distance limit (in squares)
MOVEORDERLIMIT: 10
```

and `data/config/skills.tok`:

```
SKILLCREATE: "Barbarian BreakDefense", "Attack", "Standard"
SKILLUSECLASS: "Barbarian"
SKILLCOSTS: 1, 0
SKILLCOMBATMODS: -5, 0.4
...
```

A **patch file** describes just your changes. GMM finds the right lines, so your mod
keeps working alongside other mods that edit the same file.

```toml
# patches/balance.toml

# Change a single setting
[[set]]
file  = "data/config/gametweaks.tok"
key   = "MOVEORDERLIMIT"
value = "12"

# Change fields inside one record (a record starts at its SKILLCREATE line)
[[edit]]
file   = "data/config/skills.tok"
record = "Barbarian BreakDefense"
set    = { SKILLCOSTS = "2, 0", SKILLCOMBATMODS = "-5, 0.3" }

# Add a brand-new skill. Counters like NUMENTRIES are updated for you.
[[add]]
file = "data/config/skills.tok"
text = '''
SKILLCREATE: "Barbarian Warcry", "Support", "Standard"
SKILLUSECLASS: "Barbarian"
SKILLCOSTS: 2, 0
'''

# Remove a record
[[remove]]
file   = "data/config/skills.tok"
record = "Barbarian Combo IV"

# Last resort: find-and-replace text
[[replace]]
file = "data/encounters/nordagh/orinskeep/circleofeliteschampionship1.enc"
find = "TOTALPOP:\t300"
with = "TOTALPOP:\t500"
```

Two mods editing **different** records or fields in the same file combine without conflict. Two mods
setting the **same** field conflict, and load order decides which wins.

### Level 1b+: text inside compiled scripts

Dialogue, story scenes and battle setups are compiled scripts (`data/script/bin/*.scb`). Their text
constants (dialogue lines, names, console commands such as `"timespeed=1.0"`) can be replaced, with
the new text any length:

```toml
# patches/scenes.toml
[[script_string]]
file = "_unnamed/a6bdafa0.scb"                   # or the script's real path, once known
find = "wmcammaxdist = 15"                       # must be one of the script's constants, exactly
with = "wmcammaxdist = 15;timespeed = 3.0"       # console commands can be chained with ';'
```

Every place the script uses `find` then uses `with`. The script's code is otherwise unchanged; see
`mods/fast-cutscenes` for a complete example.

### Level 1c: textures

Drop PNGs into `textures/` using the texture's in-game name and the bundle it lives in. `gmm`
will list and export them so you know what to name things. GMM converts them to the
Xbox format when building.

Keep sizes close to the originals. The original Xbox has only 64 MB of memory, and the Manager
warns if a build is likely to run out.

### Level 2: build scripts (C#)

When a change is too big to list by hand, write a small C# script. It runs **when the mod is
built**, not while the game is playing, and edits game data through a typed API:

```csharp
// scripts/ScaleEnemies.cs
using Gladius.ModSdk;

public class ScaleEnemies : IBuildScript
{
    public void Run(BuildContext ctx)
    {
        double hp = ctx.Settings.GetNumber("enemy_hp_multiplier");

        foreach (var school in ctx.Game.EnemySchools)
            foreach (var unit in school.Units)
                unit.Stats.Constitution = (int)Math.Round(unit.Stats.Constitution * hp);

        ctx.Game.Tweaks["MOVEORDERLIMIT"] = "12";
        ctx.Log($"Scaled enemy constitution by {hp}x");
    }
}
```

The API exposes the game's data as objects: `Skills`, `Classes`, `Items`, `StatSets`, `ItemSets`,
`Encounters`, `EnemySchools`, `Leagues`, `Shops`, `Tweaks`, plus raw file access for anything not
modelled yet. Changes made by scripts go through the same conflict checking as patch files.

### Level 2b: in-place data patches (`[[xbe_patch]]`) — working now

Edit raw bytes of the game image (`default.xbe`) in place, on the official emulator, with the game's
signature left intact. This changes **data** — strings, tables, constants, and other bytes the game
reads at runtime. It does **not** change executable logic: the official emulator runs a precompiled
ahead-of-time translation of the game's machine code, not the XBE's own code, so edits to code bytes
have no effect (see `docs/research/platform-and-formats.md`, Tests L–M). Use this for data; use the
engine's DogScript VM (Level 3-ish, data-driven) for behaviour.

```toml
# patches/native.toml
[[xbe_patch]]
off    = "0x342434"                                  # file offset in default.xbe …
# va   = "0x183342434"                               # … or an Xbox virtual address instead
expect = "hex:52 65 73 75 6d 65 20 47 61 6d 65 00"   # original bytes (optional, verified first)
bytes  = "hex:52 65 73 75 6d 65 20 47 4d 4d 00 00"   # or bytes = "str:Resume GMM"
```

See `mods/native-code-demo` for a complete example (it renames the pause-menu "Resume Game" entry).

How it stays safe and legitimate:

* **The header is off-limits.** The XBE header holds the RSA signature and each section's SHA-1
  digest. A patch may only touch bytes *inside a section's data*; `gmm` refuses any edit that
  reaches into the header, so the signature keeps matching and the game still boots.
* **The emulator is patched once, automatically.** The emulator verifies each section's digest
  against the (signed) header, which a byte edit would fail. `gmm install` applies a one-time,
  reversible patch to the emulator that skips that per-section check (`gmm emu-patch` / `gmm
  emu-unpatch` do it by hand; `gmm restore` undoes it). It's located by a byte signature, so it
  survives the emulator module moving, and re-applied on every install in case an Xbox-app update
  or "Repair" reverted it.
* **Conflicts are detected.** Two mods patching the same byte are reported like any other conflict.

**Caveat — data only, in place.** Two hard limits, both inherent to the official emulator (see the
research notes, Tests L–M):
* **XBE code edits are inert.** The emulator executes a Microsoft-precompiled translation of the game
  (`xefu_a66ef748_*.dll`, ~52 MB), not the XBE's machine code. Editing code bytes in the XBE does
  nothing — proven by overwriting the entry point with `HLT` and still booting normally. Native code
  changes are made by patching that **translated image** instead (see "Level 2c" below).
* **No header changes.** Changing any header byte changes the XBE's identity, so the emulator looks
  for a differently-named precompiled image that doesn't exist and fails to boot. That rules out
  adding, growing, relocating or re-mapping sections, and adding imports.

So `[[xbe_patch]]` is for editing existing data bytes. For behaviour changes, use DogScript and the
data/script/texture surfaces.

### Level 2c: native code patches (translated image) — proven, experimental

The emulator runs a Microsoft-precompiled **translation** of the game's code
(`xefu_a66ef748_*.dll`, ~52 MB), and that DLL is patchable with no integrity check — so editing it
*does* change game behaviour. This was proven by locating the per-frame timing wait loop and patching
its back-edge branch: `nop`-ing it removed the frame cap; turning it into an infinite jump froze the
game (then reverted cleanly).

How it works, for anyone extending this:

* The translation is **directly recompiled** x86-64, not interpreted. Register model: `r15` = guest
  memory base, `r14` = guest ESP, `r12` = a CPU-state struct (`[r12-0x3c]` is the pending-interrupt
  flag), and the guest's 32-bit GPRs live in host registers; a guest memory operand is `[reg + r15]`.
* Each guest basic block is: an **entry hook** `mov r8d,<guestPC>; mov r9d,<flags>; call [helper]`,
  then the **directly-translated instructions**, then a **chaining epilogue** that checks the
  interrupt flag and sets the next guest PC in `[rsp+0x20]`.
* To find the host code for a guest address, search the image for its prologue marker
  `41 B8 <little-endian guest VA> 41 B9` (~91,700 blocks). From there you read and patch the
  recompiled host instructions for that routine.

Caveats and why this isn't a one-click feature yet:

* **Per-change reverse-engineering.** You must read the recompiled host code for the target routine
  and craft the host-byte edit by hand. There's no guest-intent→host-patch compiler.
* **Version-specific.** The image name encodes the title version (`xefu_a66ef748_4d8f9694_…`); an
  Xbox-app update or "Repair" can replace it. A packaged mod must locate blocks by marker, verify the
  expected host bytes before writing, back up, and re-apply after updates (like the digest bypass).
* **No `gmm` mod type for this yet** — it's done by hand with the research tools in
  `research/emulator-tools/`. A `[[xefu_patch]]` type (locate-by-marker + verified host-byte edit,
  reversible, auto-reapplied) is the natural next step.

### Level 3: code mods, the in-game API and events

> **Status: aspirational design, not implemented.** This C-based in-game API does not exist yet. Two
> realistic foundations for it: the engine's own **DogScript VM** (a data-driven bytecode the game
> already interprets), and **translated-image patches** (Level 2c, proven) for native behaviour the
> VM can't reach. Treat this section as a target design, not a current capability.

Code mods are written in C and run inside the game. GMM provides:

* **Events:** your function is called when something happens in the game. Several mods can listen
  to the same event without stepping on each other; GMM calls each in load order.
* **Functions:** a small, stable API to read and change game state, so you don't need to know
  memory addresses.

```c
// code/main.c
#include <gmm.h>

static int on_damage(gmm_damage_event *e)
{
    // Backstabs do 50% more damage
    if (e->flags & GMM_HIT_FROM_BEHIND)
        e->amount = e->amount * 3 / 2;
    return GMM_CONTINUE;           // or GMM_CANCEL to stop the damage entirely
}

static void on_battle_start(gmm_battle_event *e)
{
    gmm_log("Battle started in %s", e->arena_name);
}

GMM_MOD_INIT()
{
    gmm_on_damage(on_damage);
    gmm_on_battle_start(on_battle_start);
}
```

**Planned events.** These only become available once the matching spot in the game has been
reverse-engineered. Events marked *netplay* are needed for online play anyway, so they come first.

| Event | When | Can change the outcome? | Priority |
|---|---|---|---|
| `battle_start` / `battle_end` | Battle loads / finishes | Read-only (`end` reports winner) | netplay |
| `turn_start` / `turn_end` | A unit's turn begins / ends | Read-only | netplay |
| `action_chosen` | A unit picks a move/skill/target | Yes: modify or cancel | netplay |
| `swing_meter` | The timing minigame resolves | Yes: change the result | netplay |
| `damage` | Damage is about to be applied | Yes: change the amount, or cancel | high |
| `unit_knocked_out` | A unit drops to 0 HP | Read-only | high |
| `level_up` | A gladiator gains a level | Yes: change stat gains | medium |
| `file_load` | The game opens a data file | Yes: substitute another file | medium |
| `frame` | Every frame | n/a (keep it fast) | netplay |
| `school_loaded`, `shop_open`, `encounter_selected` | Campaign moments | Mostly read-only | later |

**Planned functions** (examples): `gmm_unit_get_stat` / `gmm_unit_set_stat`, `gmm_unit_team`,
`gmm_battle_units`, `gmm_show_message`, `gmm_setting_number` (reads your `mod.toml` settings),
`gmm_rand` (multiplayer-safe random number), `gmm_alloc` (memory from a reserved pool), `gmm_log`.

**Rules for code mods**
* **Randomness:** use `gmm_rand()` for anything that affects gameplay. It stays identical on both
  machines online. Use `gmm_rand_cosmetic()` for visual-only randomness.
* **No waiting:** event handlers must return quickly. Never loop waiting for something.
* **Memory:** use `gmm_alloc`; the game's 64 MB is already almost fully used.
* **Escape hatch:** raw patches at specific addresses are possible (`code/patches.toml`), but
  they're fragile and conflict-prone. Ask for a new event instead when you can.

You compile nothing by hand: the build step compiles `code/*.c` with the bundled toolchain.

### Making your mod multiplayer-friendly
* Set `sync = "cosmetic"` only if the mod truly can't change a battle's outcome (textures,
  sounds, UI text). The Manager trusts this flag. A wrong flag causes desyncs, and GMM
  will flag a desync caused by your mod.
* Gameplay code mods must only use `gmm_rand()` and the event API's values. Don't read the clock or
  anything that differs between machines.

### Sharing your mod
```
gmm mod check ./better-balance     # validates mod.toml, patches apply cleanly, no conflicts with vanilla
gmm mod pack  ./better-balance     # → better-balance-1.2.0.gmm
```
Never include original game files in your mod, only the files you made or changed.

### Trust and safety
Level 1 mods are pure data and can't run code. Level 2 and 3 mods **run code**: build scripts on
your PC during the build, and code mods inside the emulated game. The Manager labels these and asks
before enabling them the first time.

---

## Quick answers

**Do mods get an API?** Yes, at three levels:
1. **Data:** a declarative patch format (`[[set]]`, `[[edit]]`, `[[add]]`, ...) over the game's own
   text files. No code needed.
2. **Build scripts:** a C# API over typed game data (`Skills`, `Items`, `EnemySchools`, ...).
3. **In-game:** a C API with functions to read and change game state.

**Can mods be notified of events?** Yes, code mods subscribe to events such as `battle_start`,
`turn_start`, `action_chosen`, `damage` and `level_up`. Many of these events can also *change* what
happens. GMM dispatches each event to every interested mod in load order, so mods don't
fight over the same hook.

**Why C and not C# for in-game code?** In-game code runs inside the emulated original Xbox, which has no
.NET runtime and only 64 MB of memory. Everything that runs on your PC (the Manager, building,
build scripts, online play) is .NET. Details are in the
[language analysis](architecture.md#9-language-analysis).

**Can I script in Lua instead?** Not in the first version. Embedding a small Lua interpreter in the
game is technically possible (~200 KB), but keeping it deterministic for online play needs extra
care. We'll revisit it once the C API is stable.
