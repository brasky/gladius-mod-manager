# Gladius Mod Manager

Install and manage mods for *Gladius* on Windows. You need a local installation
with a `Content\Game\DefaultPackage` file.

## Install

1. Install the **.NET 10 SDK**.
2. Download and extract this repository or clone it with Git.
3. Open PowerShell in the repository folder and run the following commands.

```powershell
dotnet build
dotnet run --project src/Gladius.Manager
```

Use the second command to reopen the manager. If Gladius isn't detected, open
**Settings → Gladius game file** and select `Content\Game\DefaultPackage` in the game folder.

## Use mods

Close Gladius before changing mods. The manager backs up the files it changes.
Only install mods you trust.

1. Open **Browse** and select a mod. Choose **Install** or **Download and install**.
   For a folder containing `mod.toml`, use **Settings → Install local mod**.
2. Choose **Launch Gladius** to play.
3. Use **Installed** to adjust settings, reorder or uninstall mods. Check **Updates** for new versions.

To remove all mods, choose **Settings → Restore Original Game**.

[Make, register and update a mod](docs/publishing.md) · [Command-line guide](docs/cli.md)

## License

Gladius Mod Manager is released under the [MIT License](LICENSE). Mods listed in the registry belong to
their authors and are covered by their own licenses. Gladius and its artwork belong to their owners;
the manager reads them from your own installation and doesn't distribute them.
