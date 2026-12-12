using System.Globalization;
using Gladius.Build;

namespace Gladius.Cli;

/// <summary>
/// <c>gmm mods ...</c> and <c>gmm status</c>: the player's mod list (load order + enabled flags), and how
/// it compares with what is installed. <c>gmm install &lt;pkg&gt;</c> without mod folders installs the
/// enabled mods from this list.
/// </summary>
internal static class ModsCommand
{
    public const string Usage = """
          gmm mods [list]                       show the mod list (load order; later mods win)
          gmm mods add <mod-dir>...             add mods (enabled, at the end of the load order)
          gmm mods remove <id>...               take mods off the list
          gmm mods enable <id>... / disable <id>...
          gmm mods order <id> (--before <id> | --after <id> | --first | --last)
          gmm status                            what is installed, and whether it matches the list
        """;

    public static string ProfilePath(string? option) =>
        option != null ? Path.GetFullPath(option) : ModProfile.DefaultPath(Install.GladiusTitleId);

    private static string BackupDir(string? option) =>
        option ?? Install.DefaultBackupDir(uint.Parse(Install.GladiusTitleId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));

    public static int Run(IReadOnlyList<string> args, string? profileOption, string? backupOption)
    {
        string path = ProfilePath(profileOption);
        var profile = ModProfile.Load(path);
        string verb = args.Count > 0 ? args[0] : "list";
        var rest = args.Skip(1).ToList();
        switch (verb)
        {
            case "list":
                Print(profile, path, BackupDir(backupOption));
                return 0;
            case "add":
                Need(rest, "gmm mods add <mod-dir>...");
                foreach (var dir in rest)
                {
                    var mod = Mod.Load(dir);
                    bool added = profile.Add(mod.Manifest.Id, dir);
                    Console.WriteLine(added
                        ? $"Added {mod.Manifest.Id} {mod.Manifest.Version}."
                        : $"{mod.Manifest.Id} was already on the list; it now loads from {Path.GetFullPath(dir)}.");
                }
                break;
            case "remove":
                Need(rest, "gmm mods remove <id>...");
                foreach (var id in rest) profile.Remove(id);
                break;
            case "enable" or "disable":
                Need(rest, $"gmm mods {verb} <id>...");
                foreach (var id in rest) profile.SetEnabled(id, verb == "enable");
                break;
            case "order":
                Order(profile, rest);
                break;
            default:
                throw new InvalidOperationException($"Unknown command 'mods {verb}'.\n\n{Usage}");
        }
        profile.Save(path);
        Print(profile, path, BackupDir(backupOption));
        return 0;
    }

    public static int Status(string? profileOption, string? backupOption)
    {
        string backupDir = BackupDir(backupOption);
        var record = InstallRecord.Load(backupDir);
        if (record == null && File.Exists(Path.Combine(backupDir, "backup.json")))
            Console.WriteLine("Mods may be installed, but this install predates install records, so gmm can't say which. " +
                              "'gmm install <pkg>' reinstalls from the mod list; 'gmm restore <pkg>' returns to the original game.");
        else if (record == null || record.Mods.Count == 0)
            Console.WriteLine("No mods installed (the game is as shipped, or was changed outside gmm).");
        else
        {
            Console.WriteLine($"Installed {record.Installed.ToLocalTime():yyyy-MM-dd HH:mm}, in load order:");
            foreach (var m in record.Mods) Console.WriteLine($"  {m.Id} {m.Version}  ({m.Path})");
            foreach (var c in record.Conflicts) Console.WriteLine($"  conflict: {c}");
        }
        Console.WriteLine();
        string path = ProfilePath(profileOption);
        Print(ModProfile.Load(path), path, backupDir);
        return 0;
    }

    /// <summary>The mod folders to install: the ones given, or else the enabled mods from the list.</summary>
    public static IReadOnlyList<string> InstallList(IReadOnlyList<string> modDirs, string? profileOption)
    {
        if (modDirs.Count > 0) return modDirs;
        string path = ProfilePath(profileOption);
        var enabled = ModProfile.Load(path).Enabled.ToList();
        if (enabled.Count == 0)
            throw new InvalidOperationException(
                "No mods are enabled. Add some with 'gmm mods add <mod-dir>', or run 'gmm restore <pkg>' for the original game.");
        Console.WriteLine($"Installing the enabled mods from the mod list: {string.Join(", ", enabled.Select(e => e.Id))}");
        return enabled.Select(e => e.Path).ToList();
    }

    /// <summary>The list's disabled mods, for the in-game mod list. Empty when mod folders were given.</summary>
    public static IReadOnlyList<ModListRow> DisabledRows(IReadOnlyList<string> modDirs, string? profileOption)
    {
        if (modDirs.Count > 0) return [];
        return ModProfile.Load(ProfilePath(profileOption)).Mods.Where(m => !m.Enabled).Select(m =>
        {
            try
            {
                var manifest = Mod.Load(m.Path).Manifest;
                return new ModListRow(manifest.Name, manifest.Version, Enabled: false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return new ModListRow(m.Id, "", Enabled: false);
            }
        }).ToList();
    }

    private static void Order(ModProfile profile, List<string> rest)
    {
        const string usage = "gmm mods order <id> (--before <id> | --after <id> | --first | --last)";
        if (rest.Count < 2) throw new InvalidOperationException($"Usage: {usage}");
        string id = rest[0];
        switch (rest[1])
        {
            case "--first" or "--last" when rest.Count == 2:
                profile.MoveToEnd(id, last: rest[1] == "--last");
                break;
            case "--before" or "--after" when rest.Count == 3:
                profile.MoveRelative(id, rest[2], after: rest[1] == "--after");
                break;
            default:
                throw new InvalidOperationException($"Usage: {usage}");
        }
    }

    private static void Print(ModProfile profile, string profilePath, string backupDir)
    {
        if (profile.Mods.Count == 0)
        {
            Console.WriteLine("The mod list is empty. Add mods with 'gmm mods add <mod-dir>'.");
            return;
        }
        var installed = InstallRecord.Load(backupDir)?.Mods ?? [];
        Console.WriteLine("Mod list (load order: later mods win)");
        var current = new List<(string Id, string Fingerprint)>();
        int n = 0;
        foreach (var entry in profile.Mods)
        {
            string version = "?", state;
            string? fingerprint = null;
            try
            {
                var mod = Mod.Load(entry.Path);
                version = mod.Manifest.Version;
                fingerprint = InstallRecord.Fingerprint(entry.Path);
                var inst = installed.FirstOrDefault(i => i.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
                state = inst == null ? "not installed"
                    : !entry.Enabled ? "installed; disabled, so the next install removes it"
                    : inst.Fingerprint == fingerprint ? "installed"
                    : "changed since install";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
            {
                state = $"can't load: {ex.Message}";
            }
            if (entry.Enabled) current.Add((entry.Id, fingerprint ?? ""));
            Console.WriteLine($"  {++n,2}  {(entry.Enabled ? "on " : "off")}  {entry.Id,-24} {version,-9} {state}");
            Console.WriteLine($"           {entry.Path}");
        }
        foreach (var gone in installed.Where(i => profile.IndexOf(i.Id) < 0))
            Console.WriteLine($"   -  installed but not on the list: {gone.Id} {gone.Version}");

        bool upToDate = current.Count == installed.Count
            && current.Zip(installed).All(p => p.First.Id.Equals(p.Second.Id, StringComparison.OrdinalIgnoreCase)
                                             && p.First.Fingerprint == p.Second.Fingerprint);
        Console.WriteLine(upToDate
            ? "The installed game matches the enabled mods."
            : "The installed game doesn't match the enabled mods yet: run 'gmm install <pkg>' (Gladius must be closed).");
        Console.WriteLine($"List file: {profilePath}");
    }

    private static void Need(List<string> rest, string usage)
    {
        if (rest.Count == 0) throw new InvalidOperationException($"Usage: {usage}");
    }
}
