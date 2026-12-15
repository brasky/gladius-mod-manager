using Gladius.Build;
using Gladius.Formats.Containers;

namespace Gladius.Cli;

public static class PlayerCommand
{
    public const string DefaultPackage = @"C:\XboxGames\Gladius\Content\Game\DefaultPackage";

    internal static int Run(List<string> words, string? game, string path, string backup, bool replace, string? plan)
    {
        string verb = words[0];
        var args = words.Skip(1).ToList();
        var record = InstallRecord.Load(backup);
        bool hasBackup = File.Exists(Path.Combine(backup, Install.ManifestName));
        if (verb == "list")
        {
            Require(args.Count == 0, "list");
            if (record == null && hasBackup) throw new InvalidOperationException("Installation unknown. Run gmm restore first.");
            if (record == null || record.Mods.Count == 0) Console.WriteLine("No mods installed.");
            else foreach (var m in record.Mods) Console.WriteLine($"{m.Id}  {m.Name}  {m.Version}");
            return 0;
        }

        var saved = ModProfile.Load(path);
        var library = saved.ForInstalled(record);
        if (verb != "restore" && record == null && hasBackup)
            throw new InvalidOperationException("Installation unknown. Run gmm restore before changing mods.");
        string id = args.FirstOrDefault() ?? "";
        switch (verb)
        {
            case "install":
                Require(args.Count == 1, "install <id-or-folder>");
                string folder = FindMod(id, library);
                string modId = Mod.Load(folder).Manifest.Id;
                if (library.IndexOf(modId) >= 0 && library.Get(modId) is { Enabled: true } old &&
                    !string.Equals(old.Path, Path.GetFullPath(folder), OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    if (!replace) throw new InvalidOperationException(
                        $"{modId} is already installed from {old.Path}. Review the source and use --replace to switch.");
                }
                library.Include(folder);
                break;
            case "update" or "updates":
                Require(verb == "updates" ? args.Count == 0 : args.Count == 1, verb == "updates" ? "updates" : "update <id> | --all");
                var client = new ModRegistry();
                var catalog = ModCatalog.LoadAsync(client, ModRegistry.Sources.Enabled).GetAwaiter().GetResult();
                foreach (var error in catalog.Errors) Console.Error.WriteLine(error);
                var checks = catalog.CheckAll(record, library);
                if (verb == "updates")
                {
                    if (checks.Length == 0) Console.WriteLine("No mods installed.");
                    foreach (var check in checks)
                        Console.WriteLine($"{check.Installed.Id}  {check.Installed.Version}  {check.Status}  {check.Listing?.Latest.Version}  {check.Listing?.Latest.Repository}");
                    return catalog.Errors.Length == 0 ? 0 : 1;
                }
                var updates = checks.Where(c => c.CanUpdate && (id == "--all" ||
                    c.Installed.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (plan != null && UpdateCheck.Plan(updates) != plan)
                    throw new InvalidOperationException("Update selection changed. Refresh and review the versions again.");
                if (updates.Length == 0)
                {
                    if (id != "--all") throw new InvalidOperationException($"No eligible update for {id}. See gmm updates.");
                    Console.WriteLine("No eligible updates.");
                    return catalog.Errors.Length == 0 ? 0 : 1;
                }
                library = ModCatalog.PrepareUpdatesAsync(library, updates, client, Console.WriteLine).GetAwaiter().GetResult();
                break;
            case "uninstall":
                Require(args.Count == 1, "uninstall <id>");
                RequireInstalled(library, id);
                library.Remove(id);
                break;
            case "order":
                Require(args.Count >= 2, "order <id> (--first | --last | --before <id> | --after <id>), or order <id> <id>...");
                foreach (var named in args.Where(a => !a.StartsWith("--", StringComparison.Ordinal))) RequireInstalled(library, named);
                ModsCommand.Order(library, args);
                break;
            case "settings":
            case "set":
            case "reset":
                Require(args.Count == (verb == "set" ? 3 : 1), verb == "set" ? "set <id> <key> <value>" : $"{verb} <id>");
                RequireInstalled(library, id);
                var entry = library.Get(id);
                if (verb == "settings")
                {
                    var choices = entry.Resolve().Settings;
                    if (choices.Count == 0) Console.WriteLine("This mod has no settings.");
                    foreach (var s in choices)
                        Console.WriteLine($"{s.Label} ({s.Key}) = {s.Value}  [{string.Join(", ", s.Choices)}]");
                    return 0;
                }
                if (verb == "reset") library.ResetSettings(id);
                else
                {
                    var options = entry.Resolve().Settings.FirstOrDefault(s => s.Key == args[1])?.Choices;
                    string value = args[2];
                    if (options != null && !options.Contains(value) && options.Contains(value + ".0")) value += ".0";
                    library.Configure(id, args[1], value);
                }
                break;
            case "restore":
                library.Mods.Clear();
                break;
            default: throw new InvalidOperationException($"Unknown action {verb}.");
        }

        string package = Path.GetFullPath(game ?? DefaultPackage);
        if (!File.Exists(package)) throw new InvalidOperationException("Gladius not found. Use --game <path to DefaultPackage>.");
        using (var pkg = GodPackage.Open(package))
            if (pkg.TitleId != 0x4C410008) throw new InvalidDataException("Select the Gladius package.");

        var mods = library.Enabled.Select(m => m.Resolve()).ToList();
        if (mods.Count == 0 && !hasBackup && record?.Mods.Count > 0)
            throw new InvalidDataException("Original backup missing. Repair Gladius before removing mods.");
        int result = mods.Count == 0 ? Install.Restore(package, backup) : Install.Run(package, mods, backup);
        if (result == 0)
        {
            library.Save(path);
            if (verb == "uninstall") Console.WriteLine($"Uninstalled {id}.");
        }
        return result;
    }

    private static string FindMod(string input, ModProfile library)
    {
        if (Directory.Exists(input)) return Path.GetFullPath(input);
        if (library.IndexOf(input) >= 0 && Directory.Exists(library.Get(input).Path))
        {
            var known = library.Get(input);
            if (!Mod.Load(known.Path).Manifest.Id.Equals(input, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The folder {known.Path} no longer contains {input}. Specify its new folder.");
            return known.Path;
        }
        throw new InvalidOperationException($"Cannot find '{input}'. Provide the mod's folder.");
    }

    private static void RequireInstalled(ModProfile library, string id)
    {
        if (!library.Enabled.Any(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"'{id}' is not installed.");
    }

    private static void Require(bool valid, string usage)
    {
        if (!valid) throw new InvalidOperationException($"Usage: gmm {usage}");
    }
}
