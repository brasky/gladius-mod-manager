using Gladius.Build;

namespace Gladius.Cli;

internal static class RegistryCommand
{
    public static async Task<int> Run(string[] args)
    {
        var client = new ModRegistry();
        switch (args)
        {
            case ["registry", "enable" or "disable", var name]:
                ModRegistry.Sources.Toggle(name, args[1] == "enable");
                break;
            case ["registry", "remove", var remove]:
                ModRegistry.Sources.Remove(remove);
                break;
            case ["registry", "use" or "add", var repository]:
                var index = await client.BrowseAsync(repository);
                ModRegistry.Configure(repository);
                Console.WriteLine($"Using {repository} ({index.Mods.Length} mods).");
                break;
            case ["registry", "publish", var registry, var directory, var repo, var commit, .. var folder] when folder.Length <= 1:
            {
                var release = RegistryMod.Create(directory, repo, commit, folder.FirstOrDefault() ?? "");
                var file = RegistryFiles.Publish(registry, release);
                Console.WriteLine($"Added {release.Id} {release.Version} to {RegistryModFile.PathFor(release.Id)} ({file.Versions.Length} versions).");
                Console.WriteLine($"Run gmm registry verify {registry} {release.Id} once {release.Repository}@{release.Commit[..8]} is pushed, then commit only {RegistryModFile.PathFor(release.Id)}.");
                break;
            }
            case ["registry", "withdraw" or "restore", var registry, var id, var version]:
                RegistryFiles.Withdraw(registry, id, version, restore: args[1] == "restore");
                Console.WriteLine(args[1] == "restore" ? $"{id} {version} is offered again." : $"{id} {version} is withdrawn. Installed copies are unaffected.");
                break;
            case ["registry", "index", var registry]:
                RegistryFiles.WriteIndex(registry);
                Console.WriteLine($"Rebuilt {RegistryFiles.IndexName}.");
                break;
            case ["registry", "check", var registry]:
            {
                var problems = RegistryFiles.Check(registry);
                foreach (var problem in problems) Console.Error.WriteLine(problem);
                if (problems.Count > 0) return 1;
                var mods = RegistryFiles.LoadMods(registry);
                Console.WriteLine($"Valid registry ({mods.Count} mods, {mods.Values.Sum(m => m.Versions.Length)} versions).");
                if (!RegistryFiles.IndexIsCurrent(registry))
                    Console.WriteLine($"Note: {RegistryFiles.IndexName} is out of date. The registry rebuilds it after merge, or run gmm registry index.");
                break;
            }
            case ["registry", "verify", var registry, .. var ids]:
            {
                var mods = RegistryFiles.LoadMods(registry);
                foreach (var id in ids.Where(id => !mods.ContainsKey(id)))
                    throw new InvalidOperationException($"No mods/{id}.json in this registry.");
                foreach (var file in mods.Values.Where(m => ids.Length == 0 || ids.Contains(m.Id)))
                    foreach (var entry in file.Listed)
                    {
                        var temp = Directory.CreateTempSubdirectory("gmm-verify-");
                        try { await new ModRegistry(directory: temp.FullName).FetchAsync(entry); }
                        finally { temp.Delete(recursive: true); }
                        Console.WriteLine($"Verified {entry.Id} {entry.Version} from {entry.Repository}@{entry.Commit}");
                    }
                break;
            }
            case ["registry"]:
                foreach (var source in ModRegistry.Sources.Entries())
                    Console.WriteLine($"{(source.Enabled ? "on " : "off")}  {source.Repository}");
                break;
            default:
                throw new InvalidOperationException("""
                    Usage: gmm registry [add|enable|disable|remove <owner/repo>]
                           gmm registry publish <registry-dir> <mod-dir> <owner/repo> <commit> [folder]
                           gmm registry withdraw|restore <registry-dir> <id> <version>
                           gmm registry index|check <registry-dir>
                           gmm registry verify <registry-dir> [id...]
                    """);
        }
        return 0;
    }

    /// <summary>
    /// <c>gmm install &lt;id&gt;[@version] --registry &lt;folder&gt;</c>: install a release listed in a local registry
    /// checkout, such as a pull request checked out with <c>gh pr checkout</c>, before it is merged. The files
    /// come from the author's repository at the pinned commit and are verified exactly as for --online.
    /// </summary>
    public static async Task<int> FromFolder(string[] args)
    {
        const string usage = "Usage: gmm install <id>[@version] --registry <registry-folder> [--replace] [--game <file>] [--profile <file>] [--backup <dir>]";
        var words = new List<string>();
        string? folder = null;
        bool replace = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--registry")
            {
                if (folder != null || i + 1 >= args.Length) throw new InvalidOperationException(usage);
                folder = args[++i];
            }
            else if (args[i] == "--replace") replace = true;
            else words.Add(args[i]);
        }
        if (folder == null || words.Count < 2 || words[0] != "install" || words[1].StartsWith("--", StringComparison.Ordinal)
            || (words.Count - 2) % 2 != 0 || words.Skip(2).Where((_, i) => i % 2 == 0)
                .Any(option => option is not ("--profile" or "--backup" or "--game")))
            throw new InvalidOperationException(usage);
        if (!Directory.Exists(Path.Combine(folder, "mods")))
            throw new InvalidOperationException($"{folder} has no mods folder. Point --registry at a registry checkout.");

        var parts = words[1].Split('@', 2);
        var mods = RegistryFiles.LoadMods(folder);
        if (!mods.TryGetValue(parts[0], out var file))
            throw new InvalidOperationException($"No mods/{parts[0]}.json in {folder}.");
        var selected = parts.Length == 1 ? file.Listed.FirstOrDefault()
            ?? throw new InvalidOperationException($"Every version of {file.Id} is withdrawn. Name one with @version.")
            : file.Versions.FirstOrDefault(v => v.Version == parts[1])
            ?? throw new InvalidOperationException($"{file.Id} has no version {parts[1]}. Listed: {string.Join(", ", file.Versions.Select(v => v.Version))}.");
        if ((file.Withdrawn ?? []).Contains(selected.Version)) Console.WriteLine($"Note: {selected.Id} {selected.Version} is withdrawn in this registry.");
        Console.WriteLine($"Downloading {selected.Name} {selected.Version} from {selected.Source}");
        words[1] = await new ModRegistry().FetchAsync(selected);
        return ModsCommand.Dispatch(replace ? [.. words, "--replace"] : [.. words]);
    }

    public static async Task<int> Online(string[] args)
    {
        bool replace = args.Contains("--replace");
        if (replace && args[0] != "install") throw new InvalidOperationException("--replace requires install.");
        string[] words = args.Where(s => s is not ("--online" or "--replace")).ToArray();
        if (args.Length != words.Length + (replace ? 2 : 1) || words.Length < 1 || (words[0] == "browse" && words.Length != 1)
            || (words[0] == "install" && (words.Length < 2 || words[1].StartsWith("--", StringComparison.Ordinal)
                || (words.Length - 2) % 2 != 0 || words.Skip(2).Where((_, i) => i % 2 == 0)
                    .Any(option => option is not ("--profile" or "--backup" or "--game")))))
            throw new InvalidOperationException("Use gmm browse --online or gmm install <id> --online.");
        var registry = new ModRegistry();
        var index = await ModCatalog.LoadAsync(registry, ModRegistry.Sources.Enabled);
        foreach (var error in index.Errors) Console.Error.WriteLine(error);
        if (words[0] == "browse")
        {
            Console.WriteLine($"{index.Mods.Length} online mods");
            foreach (var group in index.Mods)
                foreach (var release in group.Releases)
                    Console.WriteLine($"{release.Mod.Identity}@{release.Mod.Version}  {release.Mod.Name}  {string.Join(", ", release.Registries)}");
            return index.Errors.Length == 0 ? 0 : 1;
        }
        if (index.Errors.Length > 0 && !words[1].Contains(':'))
            throw new InvalidOperationException("Catalog incomplete. Specify owner/repo:id.");
        var selected = await index.ResolveAsync(registry, words[1]);
        Console.WriteLine($"Downloading {selected.Name} {selected.Version} from {selected.Source}");
        words[1] = await registry.FetchAsync(selected);
        return ModsCommand.Dispatch(replace ? [.. words, "--replace"] : words);
    }
}
