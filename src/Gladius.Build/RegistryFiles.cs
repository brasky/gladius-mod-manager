using System.Text.Json;
using Semver;

namespace Gladius.Build;

/// <summary>
/// One mod's file in a registry, <c>mods/&lt;id&gt;.json</c>: every published version, newest first.
/// A version listed in <see cref="Withdrawn"/> stays on record but is no longer offered.
/// </summary>
public sealed record RegistryModFile(int Schema, string Id, string Repository, RegistryMod[] Versions)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Withdrawn { get; init; }

    /// <summary>The versions offered to players, newest first.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<RegistryMod> Listed =>
        Versions.Where(v => !(Withdrawn ?? []).Contains(v.Version, StringComparer.Ordinal));

    public static string PathFor(string id) => $"mods/{id}.json";
}

/// <summary>
/// Reads and writes a registry checkout. <c>mods/&lt;id&gt;.json</c> files are the source of truth;
/// <c>index.json</c> is generated from them and lists only each mod's newest offered version. Authors
/// change only their mod file, so pull requests for different mods never conflict; the registry's
/// workflow rebuilds the index after merge.
/// </summary>
public static class RegistryFiles
{
    public const int Schema = 2;
    public const string IndexName = "index.json";

    public static RegistryModFile ParseModFile(byte[] bytes, string? expectedId = null)
    {
        RegistryModFile? file;
        try { file = JsonSerializer.Deserialize<RegistryModFile>(bytes, ModRegistry.Json); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid mod file JSON: {ex.Message}", ex); }
        if (file?.Schema != Schema || file.Versions == null || file.Versions.Length == 0)
            throw new InvalidDataException($"Expected schema {Schema} with at least one version.");
        ModRegistry.CheckRepository(file.Repository);
        if (expectedId != null && !file.Id.Equals(expectedId, StringComparison.Ordinal))
            throw new InvalidDataException($"{RegistryModFile.PathFor(expectedId)} lists {file.Id}. The file name must match the mod ID.");
        SemVersion? previous = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var version in file.Versions)
        {
            if (version == null) throw new InvalidDataException($"{file.Id}: empty version entry.");
            version.Validate();
            if (version.Id != file.Id || !version.Repository.Equals(file.Repository, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{file.Id} {version.Version}: every version must have the file's ID and repository.");
            var parsed = Release.Parse(version.Version)
                ?? throw new InvalidDataException($"{file.Id}: '{version.Version}' is not a SemVer version such as 1.2.0.");
            if (!seen.Add(version.Version)) throw new InvalidDataException($"{file.Id}: version {version.Version} is listed twice.");
            if (previous != null && parsed.ComparePrecedenceTo(previous) >= 0)
                throw new InvalidDataException($"{file.Id}: versions must be listed newest first ({version.Version} after {previous}).");
            previous = parsed;
        }
        foreach (var withdrawn in file.Withdrawn ?? [])
            if (!seen.Contains(withdrawn)) throw new InvalidDataException($"{file.Id}: withdrawn version {withdrawn} is not listed.");
        return file;
    }

    /// <summary>All mod files of a registry checkout, keyed by mod ID.</summary>
    public static SortedDictionary<string, RegistryModFile> LoadMods(string registry)
    {
        var mods = new SortedDictionary<string, RegistryModFile>(StringComparer.Ordinal);
        string folder = Path.Combine(registry, "mods");
        if (!Directory.Exists(folder)) return mods;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal))
        {
            string id = Path.GetFileNameWithoutExtension(path);
            try { mods.Add(id, ParseModFile(File.ReadAllBytes(path), id)); }
            catch (InvalidDataException ex) { throw new InvalidDataException($"mods/{id}.json: {ex.Message}", ex); }
        }
        if (mods.Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } clash)
            throw new InvalidDataException($"Mod IDs differ only by case: {string.Join(", ", clash)}.");
        return mods;
    }

    /// <summary>
    /// The index for these mod files, ordered by ID: each mod's newest offered version and, when that is a
    /// pre-release, also its newest stable version, so players on stable releases still see stable updates.
    /// </summary>
    public static RegistryIndex BuildIndex(IEnumerable<RegistryModFile> mods) =>
        new(Schema, mods.OrderBy(m => m.Id, StringComparer.Ordinal).SelectMany(IndexEntries).ToArray());

    private static IEnumerable<RegistryMod> IndexEntries(RegistryModFile mod)
    {
        var listed = mod.Listed.ToArray();
        if (listed.Length == 0) yield break;
        yield return listed[0];
        if (Release.Parse(listed[0].Version)?.IsPrerelease == true &&
            listed.FirstOrDefault(v => Release.Parse(v.Version)?.IsPrerelease == false) is { } stable)
            yield return stable;
    }

    public static byte[] Serialize<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, ModRegistry.Json).Replace("\r\n", "\n") + "\n";
        return System.Text.Encoding.UTF8.GetBytes(json);
    }

    /// <summary>Problems in the mod files that make the checkout unpublishable.</summary>
    public static List<string> Check(string registry)
    {
        try { LoadMods(registry); }
        catch (InvalidDataException ex) { return [ex.Message]; }
        return [];
    }

    /// <summary>Whether <c>index.json</c> lists exactly what <see cref="WriteIndex"/> would, ignoring formatting.</summary>
    public static bool IndexIsCurrent(string registry)
    {
        string index = Path.Combine(registry, IndexName);
        if (!File.Exists(index)) return false;
        try
        {
            var actual = ModRegistry.Parse(File.ReadAllBytes(index));
            return Serialize(actual).AsSpan().SequenceEqual(Serialize(BuildIndex(LoadMods(registry).Values)));
        }
        catch (InvalidDataException) { return false; }
    }

    public static void WriteIndex(string registry) =>
        Write(Path.Combine(registry, IndexName), Serialize(BuildIndex(LoadMods(registry).Values)));

    /// <summary>Adds a release to its mod file, creating the file for a new mod. The index is left alone.</summary>
    public static RegistryModFile Publish(string registry, RegistryMod release)
    {
        release.Validate();
        if (Release.Parse(release.Version) == null)
            throw new InvalidDataException($"'{release.Version}' is not a SemVer version such as 1.2.0. Update mod.toml.");
        var mods = LoadMods(registry);
        if (mods.Keys.FirstOrDefault(k => k.Equals(release.Id, StringComparison.OrdinalIgnoreCase) && k != release.Id) is { } other)
            throw new InvalidDataException($"The registry already has {other}; IDs must not differ only by case.");
        RegistryModFile file;
        if (mods.TryGetValue(release.Id, out var existing))
        {
            if (!existing.Repository.Equals(release.Repository, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{release.Id} is published from {existing.Repository}. Another repository can't add versions.");
            if (existing.Versions.Any(v => v.Version == release.Version))
                throw new InvalidDataException($"{release.Id} {release.Version} is already published. Bump the version in mod.toml.");
            var versions = existing.Versions.Append(release)
                .OrderByDescending(v => Release.Parse(v.Version)!, SemVersion.PrecedenceComparer).ToArray();
            file = existing with { Versions = versions };
        }
        else file = new RegistryModFile(Schema, release.Id, release.Repository, [release]);
        Save(registry, file);
        return file;
    }

    public static RegistryModFile Withdraw(string registry, string id, string version, bool restore = false)
    {
        var mods = LoadMods(registry);
        if (!mods.TryGetValue(id, out var file)) throw new InvalidOperationException($"No mods/{id}.json in this registry.");
        if (!file.Versions.Any(v => v.Version == version)) throw new InvalidOperationException($"{id} has no version {version}.");
        var withdrawn = (file.Withdrawn ?? []).Where(v => v != version);
        if (!restore) withdrawn = withdrawn.Append(version);
        var list = withdrawn.OrderByDescending(v => Release.Parse(v)!, SemVersion.PrecedenceComparer).ToArray();
        file = file with { Withdrawn = list.Length == 0 ? null : list };
        Save(registry, file);
        return file;
    }

    private static void Save(string registry, RegistryModFile file)
    {
        ParseModFile(Serialize(file), file.Id);
        Directory.CreateDirectory(Path.Combine(registry, "mods"));
        Write(Path.Combine(registry, RegistryModFile.PathFor(file.Id)), Serialize(file));
    }

    private static void Write(string path, byte[] bytes)
    {
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
