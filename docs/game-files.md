# Find the game file you need

[First mod](modding-guide.md#make-your-first-mod) · [Patch rules and errors](patch-reference.md)

Examples target the Windows release, title `4C410008`. Each patch below matched the original
archive. The gameplay effects still need playtesting. Put patches in `patches/change.toml`.

## Search your copy

Use a clean game and a fresh output folder. Run these PowerShell commands from the GMM repo.
Set `$game` to your installed package path.
Extraction reads the game and writes a separate copy. Editing that copy alone has no effect.

```powershell
$game = "C:\Games\Gladius\Content\Game\DefaultPackage"
$out = "$HOME\Gladius-files"
gmm bec-extract $game $out --names .\data\known-paths.txt
Get-ChildItem $out -Recurse -File -Include *.tok,*.enc,*.txt,*.csv |
    Select-String -SimpleMatch "Belted Wrap" -Encoding Latin1
```

Use PowerShell 7 for `Latin1`, or open the folder in your editor and search across files.
Always patch the `data/config/` path, even for files the game reads from
`data/buildpaks/gamestartup.pak` (skills, items, classes, prizes and the swing meter).
GMM copies the change into the pak when it installs.
With mods installed, extract from a clean disc image or [complete backup](cli.md#incremental-installs).
Use paths relative to `$out` in patches, with forward slashes.

## Battle rules

In `data/config/gametweaks.tok`, `MOVEORDERLIMIT` is the base move limit (10 squares).
`FREEMOVEDIST` and `MOVETOATTACKORDERLIMIT` are separate. Test a normal move with the same
unit on open ground. A higher limit alone may not give a slow unit more movement.

```toml
[[set]]
file = "data/config/gametweaks.tok"
key = "MOVEORDERLIMIT"
value = "12"
```

**Let players choose.** Replace `"12"` above with `"${limit}"`. Append this to **`mod.toml`**.

```toml
[settings.limit]
label = "Move limit in squares"
choices = ["8", "10", "12"]
default = "12"
```

For a stronger rear attack, use `DAMFACEBACKBASEMULT` and `"2.0"` (original `1.50`).
Compare the same attack from directly behind and in front. Angles and status effects matter.
For timing, follow a skill's `SKILLMETER` name to `METERCREATE` in `data/config/swingmeter.tok`.
Each meter has its own zones. Editing a shared meter can affect several skills.

## Items and shops

**Lower the Belted Wrap cost.** Search `data/config/lookuptext_eng.txt` for the displayed
name. The number before the first `^` is 482. In `items.tok`, `ITEMDISPLAYNAMEID: 482`
appears four times. Include the internal name so only the Water version changes.

```toml
[[replace]]
file = "data/config/items.tok"
find = "ITEMCREATE: \"Water Belted Wrap\", \"Armor\", \"Armor\", \"Arcane\", 62\r\n\tITEMDESCRIPTIONID: 602\r\n\tITEMDISPLAYNAMEID: 482\r\n\tITEMCOST: 19968"
with = "ITEMCREATE: \"Water Belted Wrap\", \"Armor\", \"Armor\", \"Arcane\", 62\r\n\tITEMDESCRIPTIONID: 602\r\n\tITEMDISPLAYNAMEID: 482\r\n\tITEMCOST: 9984"
```

<details>
<summary>How do I get the exact spacing for another item?</summary>

In PowerShell 7, swap in its internal name below. This copies everything from the name
through the first cost and shows tabs, quotes and line breaks the way TOML needs them.
Use the output for both `find` and `with`, then change the last number in `with`.

```powershell
$file = Get-Content "$out\data\config\items.tok" -Raw -Encoding Latin1
$match = [regex]::Match($file, '(?s)ITEMCREATE: "Water Belted Wrap".*?ITEMCOST: \d+')
$match.Value | ConvertTo-Json -Compress
```

Check that the result contains one item. If the name contains regex punctuation,
escape it or copy the lines manually.

</details>

**Find a seller.** Search `data/towns/shops/` for the internal name `Water Belted Wrap`.
One match is `shoptrikatapro.tok`. Check the campaign and tier before testing.
For a stock swap, replace the quoted name on one unique `ITEM` row with another
`ITEMCREATE` name. Keep the numeric columns intact. Check level requirements and buy it
on a test save. Changing the item definition can affect every shop that sells it.

## Leagues and encounters

**Change a completion reward.** In `data/towns/leagues/fjordfallen_leagues.tok`, follow
`LEAGUE` → `PRIZECOMPLETION` → the matching `PRIZE` in `data/config/prizes.tok`.
This doubles both cash numbers for one reward.

```toml
[[replace]]
file = "data/config/prizes.tok"
find = "PRIZE \t\"AheadOfThePackUrsula\"\r\nPRIZECASH\t300 600"
with = "PRIZE \t\"AheadOfThePackUrsula\"\r\nPRIZECASH\t600 1200"
```

Despite its name, `AheadOfThePackUrsula` is also used by `PackValens` at index 0.
For just one league, change its reference to another existing prize using enough surrounding
lines to identify the league. Test before claiming the reward. Mastery uses `PRIZEMASTERY`.

**Change one fight.** Find its `.enc` under `data/encounters/<region>/<arena>/`.
This changes one championship’s `TOTALPOP` from 300 to 500. Its effect in battle is unconfirmed.

```toml
[[set]]
file = "data/encounters/nordagh/orinskeep/circleofeliteschampionship1.enc"
key = "TOTALPOP"
value = "500"
```

Check each `TEAM` block for its `SCHOOL`, `GRIDFILE` and `UNITDB` rows. For a named unit
swap, match the unique row and keep the spawn label (e.g. `Start2`). Check the battle
script for references to the old unit before changing it. Test the opening and the win condition.

## Units and skills

Start at `CREATECLASS` in `data/config/classdefs.tok`. Follow `SKILLUSENAME` to
`SKILLUSECLASS` in `data/config/skills.tok`. Multiple classes can share data.
Search `_unnamed/*.txt` for the class and the following markers.

| Goal | Search for | Example entry |
|---|---|---|
| Base stats by level | `STATSET export Class: Bandit` | `00201c25.txt` → `MODCORESTATSCOMP` |
| Gear by level | `ITEMSET export Class: Gwazi` | `00f63412.txt` → `MODITEMSCOMP` |
| Which skills a unit gets | `SKILLSET export Class: Gungnir` | `01c98439.txt` → `MODLEVELRANGESKILL` |

Match the variant **and** level. For example, this shifts the start of one skill range
from 1 to 2. Test with a freshly generated unit. A saved roster may keep old choices.

```toml
[[replace]]
file = "_unnamed/01c98439.txt"
find = 'MODLEVELRANGESKILL:  skillsetcomb,  1, 30, "Gungnir ExplodingJavelin"'
with = 'MODLEVELRANGESKILL:  skillsetcomb,  2, 30, "Gungnir ExplodingJavelin"'
```

The skill itself has a separate `SKILLLEVEL` and `SKILLJOBPOINTCOST`.

**Skills are compiled.** The game reads skills from `skills.tok.brf` in
`data/buildpaks/gamestartup.pak`, not from `data/config/skills.tok`. Patch `data/config/skills.tok`
as usual; GMM recompiles your changes into the pak when it installs. Don't edit the loose
`data/config/skills_lines.bin` or `skills_strings.bin`. The game doesn't use them.
Lines your mod doesn't change keep the pak's version. Seven shipped skills differ from the loose
text there, such as Mongrel affinity prerequisites that name Legionnaire skills. Compiled
skills hold ASCII only, so GMM rejects accented characters in `skills.tok`.
[Empower Anywhere](https://github.com/brasky/gladius-empower-anywhere) is a worked example.
See [the format notes](research/platform-and-formats.md#buildpaks).

## Story and scripts

**Change Urlan's line after Ursula's first hit.** Follow `storyevents.tok` → `Scene04U.enc`
→ `BATTLESCRIPT`. The encounter names `Scene04u_battle.scp`. The compiled version lives
under `data/script/bin/` with a `.scb` extension.

```toml
[[script_string]]
file = "data/script/bin/scene04u_battle.scb"
find = "Lucky blow!"
with = "You got me that time!"
```

Search the compiled script for the exact line. `scriptedscenes.tok` uses different punctuation.
To find other lines, run the [script search](#search-script-strings) below.

* **Skip a movie.** Comment out the movie's event in `storyevents.txt`. Each match includes the next movie to distinguish the campaigns.
  While a story movie plays, a new press of B, Back or Start stops it (the handler is at
  `0x101CF0` in default.xbe). An [emulator code edit](patch-reference.md#emulator-code-edits) adds A.
* **Speed up a scene.** Change existing console commands at scene start and restore speed
  at the end. Test skipping too.
  Commands work where the script already executes a command. Putting one in dialogue displays text.

## Search script strings

Run this from the same PowerShell session after extraction. It lists matching text and filenames.
A hit in the binary is a lead. A build checks whether the script actually loads the string.

```powershell
Get-ChildItem $out -Recurse -File -Include *.scb,*.sgod | ForEach-Object {
    $path = $_.FullName
    $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($path))
    $text.Split([char]0) | Where-Object { $_ -like '*Pirgos, Master*' } |
        ForEach-Object { "$path  $_" }
}
```

For the Pirgos line, expect `_unnamed/a6bdafa0.sgod`. See [hash paths](patch-reference.md#whole-files)
if another mod uses `.scb` for the same entry.
