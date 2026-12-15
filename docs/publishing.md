# Make and publish a mod

## Make a mod

1. Copy the contents of the [Blue Menu folder](examples/blue-menu) into a new Git repository. Put `mod.toml` and the `patches` folder at the root.
2. In `mod.toml`, give the mod a unique `id`, name and description. Start with `version = "1.0.0"` and keep `game = "4C410008"`.
3. In `patches/menu.toml`, change the last three numbers in `with` to your red, green and blue values. Leave `find` unchanged. See [more recipes](game-files.md) for other edits.
4. Close Gladius. Use **Settings → Install local mod** to select your folder. Launch the game to check the menu color, then close it and uninstall the test copy.

## Register the mod

Commit and push your mod to a public GitHub repository.
The registry supports data patches and replacements. [Native patches are local only](patch-reference.md#native-data-edits).

Each mod has one file in the registry, `mods/<id>.json`, listing every version you've published.
`gmm registry publish` writes it for you.

1. Fork [the registry](https://github.com/brasky/gladius-mod-manager) and clone your fork next to your mod.
2. After [building GMM](../README.md#install), open PowerShell 7 in your clean mod checkout. Replace
   `your-name/your-mod` with your GitHub repository and `..\gladius-mod-manager` with your fork's folder.

```powershell
$env:Path = "$env:LOCALAPPDATA\GladiusModManager\bin;$env:Path"
$registry = "..\gladius-mod-manager"
gmm registry publish $registry . your-name/your-mod (git rev-parse HEAD)
gmm registry verify $registry your-mod-id
```

`publish` records the commit and a SHA-256 hash for every file. `verify` downloads them from GitHub
and checks the hashes. If they differ, check for unpushed commits, uncommitted edits or line-ending
conversion. For a mod in a subfolder, add the folder as a final argument (see the
[registry guide](registry.md#publish-a-catalog)).

3. In your fork, commit only `mods/your-mod-id.json`, push and open a pull request against
   `brasky/gladius-mod-manager` on `main`. Leave `index.json` alone; it is rebuilt automatically.
   A check on the pull request downloads your files again and must pass before merge.

After merge, refresh **Browse → Online** to see the listing.

## Publish an update

Keep the same mod ID and GitHub repository. Increase `version` in `mod.toml` (for example,
`1.0.0` to `1.0.1`) and optionally add a short `changelog`. Versions must be
[SemVer](https://semver.org), such as `1.2.0` or `2.0.0-beta.1`. Test, commit and push the changes.

Pull the latest registry into your fork, then repeat [registration](#register-the-mod) with the new commit.
`publish` adds the version to your existing file and keeps the older ones, so players can still choose
them. A version can't be published twice; bump the version instead. After merge, players with an older
online release see the new one under **Updates**.

To stop offering a broken release without deleting its record, run
`gmm registry withdraw $registry your-mod-id 1.0.1` and open a pull request with the changed file.
`gmm registry restore` offers it again. Withdrawing never uninstalls existing copies.
