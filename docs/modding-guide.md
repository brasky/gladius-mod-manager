# Using and making mods

**Making a mod?** [Build a blue menu](#make-your-first-mod) or jump to the
[game files and recipes](game-files.md) and [GMM patch reference](patch-reference.md).

## Backups and recovery

GMM backs up the original files before applying mods to your installation.
Close the game and run `gmm restore` to restore those files.

```
 your game (backed up) ─┐
                        ├─▶  build  ─▶  installed game  ─▶  play Gladius
 your enabled mods ─────┘
```

---

## Part 1: For players

### Browse and install

For published mods, filter **Browse** to **Online**, review the GitHub source and select **Download and install**.
See [the registry guide](registry.md) for trust, publishing and offline use.

Check **Updates** for new releases. **Update all** applies eligible updates in one pass.
Every update shows the version change and waits for your confirmation.

### Local folders

1. [Build GMM](../README.md#install) and run `dotnet run --project src/Gladius.Manager` from
   the repository root. Close Gladius before making changes. GMM checks the default Windows
   installation. Use **Settings → Choose file** to choose another `DefaultPackage` if needed.
2. Choose **Browse**, select a mod and click **Install**. **Settings → Install local mod** also lets you
   pick a single mod folder to install immediately or a library folder to browse.
   Extract archives first. Only install mods you trust and keep their folders in place.
3. Choose **Installed** to adjust settings or change load order. Drag mods to reorder them, or
   right-click a mod for **Move to top** and **Move to bottom**, then click **Apply load order**
   (or **Discard**). Settings apply immediately. Later edits can override earlier ones or fail to match.
   **Reset settings** restores defaults. Right-click any mod for its install, update and uninstall actions.
4. **Uninstall** removes a mod while keeping its folder and choices under **Browse**.
   Removing the last mod restores the original game. **Settings → Restore Original Game** removes all
   mods at once. Use **Launch Gladius** to start the game.

For xemu, use the [CLI XISO workflow](cli.md#more-examples).

### Command-line equivalents

```powershell
gmm browse D:\Mods
gmm install D:\Mods\my-mod
gmm install D:\Mods\blue-menu
gmm order blue-menu --first
gmm order my-mod blue-menu
gmm settings my-mod
gmm set my-mod speed 2
gmm uninstall blue-menu
gmm list
gmm launch
```

---

## Make your first mod

Think of a patch as a saved Find and Replace. GMM applies it before Gladius starts.
Players can undo it by uninstalling your mod.

### 1. Make two files

Copy the [starter folder](examples/blue-menu) or create these files in a text editor.
Save as UTF-8 and check Windows didn't add a second extension like `mod.toml.txt`.

**`blue-menu/mod.toml`** tells GMM what to show players.

```toml
id = "blue-menu"
name = "Blue Menu"
version = "1.0.0"
game = "4C410008"
description = "Changes orange menu text to sky blue."
```

**`blue-menu/patches/menu.toml`** tells GMM what to change.

```toml
[[replace]]
file = "data/config/ui.txt"
find = "COLOR Menu\t225 168 104"
with = "COLOR Menu\t100 200 255"
```

Keep `\t` as typed. It matches a tab. The numbers are red, green and blue, each from 0 to 255.

### 2. Try it

Close Gladius. Uninstall any other mod changing that color.
Choose **Settings → Install local mod**, select the folder containing `mod.toml`, then **Launch Gladius**.
Look for sky blue in place of orange menu text.

Or [build GMM](../README.md#install) and run this from the folder containing `blue-menu` in PowerShell.

```powershell
gmm browse .\blue-menu
gmm install .\blue-menu
gmm launch
```

`browse` reads the mod. Only a build or install checks whether the patch matches the game.
Close the game, change **only** the numbers in `with`, then repeat the install and launch commands.
Use `gmm uninstall blue-menu` to remove it. Keep the folder in place until then.

### 3. Make it yours

Uninstall the starter before changing its ID. Give your mod a unique ID and name. Replace the menu patch with one of these.

| I want to change… | Start here |
|---|---|
| Movement, damage or player settings | [Battle rules](game-files.md#battle-rules) |
| Prices, stock or names | [Items and shops](game-files.md#items-and-shops) |
| Rewards or a particular fight | [Leagues and encounters](game-files.md#leagues-and-encounters) |
| Classes, stats, equipment or skills | [Units and skills](game-files.md#units-and-skills) |
| Dialogue or scene timing | [Story and scripts](game-files.md#story-and-scripts) |
| A texture or another binary file | [Whole files](patch-reference.md#whole-files) |

Patch the `data/config/` path even for skills and items, which the game reads from a preload pack.
GMM updates the pack for you. See [files the game preloads](patch-reference.md#files-the-game-preloads).

### 4. Share it

Test from a save just before the change, then uninstall and compare. Zip the folder
with `mod.toml` at its top level. Players extract it and select **Settings → Install local mod**.
Include your patches and assets you can redistribute. Leave the extracted game out.
For **Browse → Online**, [publish a registry listing](publishing.md#register-the-mod).
