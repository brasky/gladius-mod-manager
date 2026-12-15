namespace Gladius.Build;

public sealed record RegistrySource(string Repository, bool Enabled);

public sealed class RegistrySettings(string file)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // Legacy files had one active source on line one. Do not silently trust other saved sources.
    public List<RegistrySource> Entries()
    {
        var sources = new List<RegistrySource>();
        if (File.Exists(file))
            foreach (var line in File.ReadLines(file).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                bool enabled = line[0] == '+' || (line[0] != '!' && sources.Count == 0);
                var repo = ModRegistry.RepositoryName(line[0] is '+' or '!' ? line[1..] : line);
                if (!sources.Any(s => Names.Equals(s.Repository, repo))) sources.Add(new(repo, enabled));
            }
        if (!sources.Any(s => Names.Equals(s.Repository, ModRegistry.DefaultRepository)))
            sources.Add(new(ModRegistry.DefaultRepository, sources.Count == 0));
        return sources;
    }

    public IReadOnlyList<string> Read() => Entries().Select(s => s.Repository).ToList();
    public IEnumerable<string> Enabled => Entries().Where(s => s.Enabled).Select(s => s.Repository);

    public void Select(string repository)
    {
        var repo = ModRegistry.RepositoryName(repository);
        Save(Entries().Where(s => !Names.Equals(s.Repository, repo)).Prepend(new(repo, true)));
    }

    public void Toggle(string repository, bool enabled)
    {
        var sources = Entries();
        int i = sources.FindIndex(s => Names.Equals(s.Repository, ModRegistry.RepositoryName(repository)));
        if (i < 0) throw new InvalidOperationException("Unknown registry.");
        sources[i] = sources[i] with { Enabled = enabled };
        Save(sources);
    }

    public void Remove(string repository)
    {
        var repo = ModRegistry.RepositoryName(repository);
        if (Names.Equals(repo, ModRegistry.DefaultRepository))
            throw new InvalidOperationException("The built-in registry cannot be removed.");
        var current = Entries();
        current.RemoveAll(s => Names.Equals(s.Repository, repo));
        Save(current);
    }

    private void Save(IEnumerable<RegistrySource> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var temp = file + ".tmp";
        File.WriteAllLines(temp, entries.Select(s => (s.Enabled ? "+" : "!") + s.Repository));
        File.Move(temp, file, overwrite: true);
    }
}
