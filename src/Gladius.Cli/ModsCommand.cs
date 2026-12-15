using System.Globalization;
using Gladius.Build;

namespace Gladius.Cli;

/// <summary>
/// <c>gmm mods ...</c> and <c>gmm status</c>: the player's mod list (load order + enabled flags), and how
/// it compares with what is installed. <c>gmm install &lt;pkg&gt;</c> without mod folders installs the
/// enabled mods from this list.
/// </summary>
public static class ModsCommand
{
    public const string Usage = """
          gmm mods list                         show the saved list
          gmm mods add <mod-dir>...             add folders
          gmm mods remove <id>...               forget mods and their settings
          gmm mods enable <id>... / gmm mods disable <id>...
          gmm mods order <id> (--before <id> | --after <id> | --first | --last)
          gmm mods order <id> <id>...           put these mods in this order
          gmm mods settings <id> / set <id> <key> <value> / reset <id>
          gmm status                            what is installed, and whether it matches the list
        """;

    public static string ProfilePath(string? option) =>
        option != null ? Path.GetFullPath(option) : ModProfile.DefaultPath(Install.GladiusTitleId);

    public static string BackupDir(string? option) =>
        option ?? Install.DefaultBackupDir(uint.Parse(Install.GladiusTitleId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));

    public static int Dispatch(string[] args)
    {
        var words = new List<string>();
        var options = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                words.Add(arg);
                continue;
            }
            if (options.ContainsKey(arg)) throw new InvalidOperationException($"Duplicate option {arg}.");
            if (arg == "--all" && args[0] == "update") { words.Add(arg); continue; }
            if (arg == "--replace" && args[0] == "install") { options.Add(arg, ""); continue; }
            if ((arg == "--plan" && args[0] == "update") || arg is "--profile" or "--game" || (arg == "--backup" && args[0] != "build-xiso"))
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                    throw new InvalidOperationException($"{arg} requires a path.");
                options.Add(arg, args[i]);
            }
            else if (args[0] == "build-xiso" && arg is "--compact" or "--no-mods")
                options.Add(arg, "");
            else if (arg is "--first" or "--last" or "--before" or "--after" &&
                     (words[0] == "order" || words.Take(2).SequenceEqual(["mods", "order"])))
                words.Add(arg);
            else throw new InvalidOperationException($"Unexpected option {arg}.");
        }

        string? profile = options.GetValueOrDefault("--profile");
        string? backup = options.GetValueOrDefault("--backup");
        string? game = options.GetValueOrDefault("--game");
        bool packageInstall = words[0] == "install" && words.Count > 1 &&
            (words.Count > 2 || File.Exists(words[1]));
        if (words[0] is "update" or "updates" or "uninstall" or "list" or "set" or "reset" or "settings" or "order"
            || (words[0] == "install" && !packageInstall) || (words[0] == "restore" && words.Count == 1))
            return PlayerCommand.Run(words, game, ProfilePath(profile), BackupDir(backup),
                options.ContainsKey("--replace"), options.GetValueOrDefault("--plan"));
        if (game != null) throw new InvalidOperationException("Use --game with a player command, or supply the package directly.");
        switch (words[0])
        {
            case "restore":
                if (words.Count != 2) throw new InvalidOperationException("Usage: gmm restore <pkg>");
                return Install.Restore(words[1], backup);
            case "status":
                if (words.Count != 1) throw new InvalidOperationException("Usage: gmm status");
                return Status(profile, backup);
            case "install":
            case "build-xiso":
                bool iso = words[0] == "build-xiso";
                int start = iso ? 3 : 2;
                if (words.Count < start) throw new InvalidOperationException(iso
                    ? "Usage: gmm build-xiso <src> <out.iso> [mod-dir]..." : "Usage: gmm install <pkg> [mod-dir]...");
                bool vanilla = options.ContainsKey("--no-mods");
                if (vanilla && words.Count > start)
                    throw new InvalidOperationException("--no-mods cannot be combined with mod folders.");
                var list = !vanilla && words.Count == start ? ModProfile.Load(ProfilePath(profile)) : null;
                var mods = list == null ? words.Skip(start).Select(Mod.Load).ToList()
                    : list.Enabled.Select(e => e.Resolve()).ToList();
                if (!vanilla && mods.Count == 0)
                    throw new InvalidOperationException("No mods enabled. Use 'gmm add <folder>' or 'gmm restore <pkg>'.");
                return iso ? BuildXiso.Run(words[1], words[2], mods, options.ContainsKey("--compact"))
                    : Install.Run(words[1], mods, backup, DisabledRows(list));
            case "mods":
                words.RemoveAt(0);
                break;
        }
        return Run(words, profile, backup);
    }

    private static int Run(IReadOnlyList<string> args, string? profileOption, string? backupOption)
    {
        string path = ProfilePath(profileOption);
        var profile = ModProfile.Load(path);
        string verb = args.Count > 0 ? args[0] : "list";
        var rest = args.Skip(1).ToList();
        switch (verb)
        {
            case "browse":
                if (rest.Count != 1) throw new InvalidOperationException("Usage: gmm browse <folder>, or gmm browse --online");
                foreach (var item in CatalogItem.Browse(rest[0]))
                {
                    if (item.Mod is not Mod mod) Console.Error.WriteLine(item.Error);
                    else Console.WriteLine($"{mod.Manifest.Id}  {mod.Manifest.Name} {mod.Manifest.Version}  {item.Directory}\n  {mod.Manifest.Description}");
                }
                return 0;
            case "settings":
                if (rest.Count != 1) throw new InvalidOperationException("Usage: gmm settings <id>");
                var settings = profile.Get(rest[0]).Resolve().Settings;
                if (settings.Count == 0) Console.WriteLine("This mod has no settings.");
                foreach (var setting in settings)
                    Console.WriteLine($"{setting.Label} ({setting.Key}) = {setting.Value}  [{string.Join(", ", setting.Choices)}]");
                return 0;
            case "set":
                if (rest.Count != 3) throw new InvalidOperationException("Usage: gmm set <id> <key> <value>");
                profile.Configure(rest[0], rest[1], rest[2]);
                break;
            case "reset":
                if (rest.Count != 1) throw new InvalidOperationException("Usage: gmm reset <id>");
                profile.ResetSettings(rest[0]);
                break;
            case "list":
                if (rest.Count != 0) throw new InvalidOperationException("Usage: gmm list");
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

    private static IReadOnlyList<ModListRow> DisabledRows(ModProfile? profile)
    {
        if (profile == null) return [];
        return profile.Mods.Where(m => !m.Enabled).Select(m =>
        {
            try
            {
                var manifest = Mod.Load(m.Path).Manifest;
                return new ModListRow(manifest.Name, manifest.Version, Enabled: false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidCastException or FormatException)
            {
                return new ModListRow(m.Id, "", Enabled: false);
            }
        }).ToList();
    }

    internal static void Order(ModProfile profile, List<string> rest)
    {
        const string usage = "gmm order <id> (--before <id> | --after <id> | --first | --last), or gmm order <id> <id>...";
        if (rest.Count < 2) throw new InvalidOperationException($"Usage: {usage}");
        string id = rest[0];
        switch (rest[1])
        {
            case var _ when !rest.Any(a => a.StartsWith("--", StringComparison.Ordinal)):
                profile.Arrange(rest);
                break;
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
        var record = InstallRecord.Load(backupDir);
        var installed = record?.Mods ?? [];
        if (profile.Mods.Count == 0 && installed.Count == 0)
        {
            Console.WriteLine("The mod list is empty. Add mods with 'gmm mods add <mod-dir>'.");
            return;
        }
        Console.WriteLine("Mod list (load order: later mods win)");
        var current = new List<(string Id, string Fingerprint)>();
        int n = 0;
        foreach (var entry in profile.Mods)
        {
            string version = "?", state;
            string? fingerprint = null;
            try
            {
                var mod = entry.Resolve();
                version = mod.Manifest.Version;
                var inst = installed.FirstOrDefault(i => i.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
                fingerprint = InstallRecord.Fingerprint(mod, inst?.BuildInputsOnly ?? true);
                state = inst == null ? "not installed"
                    : !entry.Enabled ? "installed; disabled, so the next install removes it"
                    : inst.Fingerprint == fingerprint ? "installed"
                    : "changed since install";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or InvalidCastException or FormatException)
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
        if (record == null && File.Exists(Path.Combine(backupDir, "backup.json")))
            Console.WriteLine("No install record available to compare with this list.");
        else if (current.Count == 0 && installed.Count > 0)
            Console.WriteLine("No mods enabled. Run 'gmm restore <pkg>' to remove installed mods.");
        else if (record == null && current.Count == 0)
            Console.WriteLine("No enabled mods or recorded install.");
        else Console.WriteLine(upToDate
            ? "The installed game matches the enabled mods."
            : "The installed game doesn't match the enabled mods yet: run 'gmm install <pkg>' (Gladius must be closed).");
        Console.WriteLine($"List file: {profilePath}");
    }

    private static void Need(List<string> rest, string usage)
    {
        if (rest.Count == 0) throw new InvalidOperationException($"Usage: {usage}");
    }
}
