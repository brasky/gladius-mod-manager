using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Gladius.Build;

/// <summary>A mod the player has added: where its folder is and whether it is enabled.</summary>
public sealed record ProfileEntry(string Id, string Path, bool Enabled)
{
    public Dictionary<string, string>? Settings { get; init; }

    public Mod Resolve()
    {
        var mod = Mod.Load(Path, Settings);
        if (!Id.Equals(mod.Manifest.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Expected {Id} in {Path}, found {mod.Manifest.Id}.");
        return mod;
    }
}

/// <summary>
/// The player's mod list for one game, in load order (later mods win). <c>gmm install</c> without mod
/// arguments installs the enabled entries in this order.
/// </summary>
public sealed class ModProfile
{
    public List<ProfileEntry> Mods { get; init; } = [];

    public static string DefaultPath(string titleId) => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GladiusModManager", "profiles", titleId.ToUpperInvariant() + ".json");

    public static ModProfile Load(string path)
    {
        if (!File.Exists(path)) return new ModProfile();
        try
        {
            var profile = JsonSerializer.Deserialize<ModProfile>(File.ReadAllText(path));
            if (profile?.Mods == null || profile.Mods.Any(m => m == null || string.IsNullOrWhiteSpace(m.Id)
                || string.IsNullOrWhiteSpace(m.Path)))
                throw new InvalidDataException($"{path}: invalid mod list.");
            return profile;
        }
        catch (JsonException ex) { throw new InvalidDataException($"{path}: {ex.Message}"); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    // Player actions always start from the last successful install: the list holds exactly the
    // installed mods, so an uninstalled mod (and its choices) is gone. With no record, nothing is.
    public ModProfile ForInstalled(InstallRecord? record)
    {
        var result = new ModProfile();
        foreach (var mod in record?.Mods ?? [])
        {
            int i = IndexOf(mod.Id);
            var saved = i < 0 ? null : Mods[i];
            var settings = record!.Choices == null
                ? (saved?.Path == mod.Path ? saved.Settings : null)
                : record.Choices.GetValueOrDefault(mod.Id);
            result.Mods.Add(new ProfileEntry(mod.Id, mod.Path, true) { Settings = settings });
        }
        return result;
    }

    public void Include(string folder)
    {
        var id = Mod.Load(folder).Manifest.Id;
        Add(id, folder);
        if (!Get(id).Enabled)
        {
            SetEnabled(id, true);
            MoveToEnd(id, last: true);
        }
    }

    public int IndexOf(string id) => Mods.FindIndex(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public ProfileEntry Get(string id)
    {
        int i = IndexOf(id);
        return i >= 0 ? Mods[i] : throw new InvalidOperationException($"No mod '{id}' in the mod list (see 'gmm mods list').");
    }

    /// <summary>Adds a mod at the end of the load order, enabled. Re-adding an id updates its folder
    /// and keeps its place and enabled state. Returns true if the mod is new.</summary>
    public bool Add(string id, string directory)
    {
        directory = System.IO.Path.GetFullPath(directory);
        int i = IndexOf(id);
        if (i >= 0)
        {
            Mods[i] = Mods[i] with { Path = directory };
            return false;
        }
        Mods.Add(new ProfileEntry(id, directory, true));
        return true;
    }

    public void Remove(string id) => Mods.RemoveAt(IndexOfExisting(id));

    public void SetEnabled(string id, bool enabled)
    {
        int i = IndexOfExisting(id);
        Mods[i] = Mods[i] with { Enabled = enabled };
    }

    /// <summary>Moves <paramref name="id"/> directly before or after <paramref name="anchor"/>.</summary>
    public void MoveRelative(string id, string anchor, bool after)
    {
        if (id.Equals(anchor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A mod can't be ordered relative to itself.");
        var entry = Mods[IndexOfExisting(id)];
        IndexOfExisting(anchor);
        Mods.Remove(entry);
        Mods.Insert(IndexOf(anchor) + (after ? 1 : 0), entry);
    }

    /// <summary>
    /// Puts the listed mods in the given order, within the positions they already occupy; mods not
    /// listed keep their places.
    /// </summary>
    public void Arrange(IReadOnlyList<string> ids)
    {
        var slots = ids.Select(IndexOfExisting).ToList();
        if (slots.Distinct().Count() != slots.Count)
            throw new InvalidOperationException("Each mod can appear only once in a load order.");
        var entries = slots.Select(i => Mods[i]).ToList();
        slots.Sort();
        for (int i = 0; i < slots.Count; i++) Mods[slots[i]] = entries[i];
    }

    public void MoveToEnd(string id, bool last)
    {
        var entry = Mods[IndexOfExisting(id)];
        Mods.Remove(entry);
        if (last) Mods.Add(entry); else Mods.Insert(0, entry);
    }

    public void ResetSettings(string id)
    {
        int index = IndexOfExisting(id);
        Mods[index] = Mods[index] with { Settings = null };
    }

    public void Configure(string id, string key, string value)
    {
        int index = IndexOfExisting(id);
        var entry = Mods[index];
        var settings = new Dictionary<string, string>(entry.Settings ?? []) { [key] = value };
        var updated = entry with { Settings = settings };
        updated.Resolve();
        Mods[index] = updated;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<ProfileEntry> Enabled => Mods.Where(m => m.Enabled);

    private int IndexOfExisting(string id)
    {
        int i = IndexOf(id);
        return i >= 0 ? i : throw new InvalidOperationException($"No mod '{id}' in the mod list (see 'gmm mods list').");
    }
}

/// <summary>One mod as it was when installed.</summary>
public sealed record InstalledMod(string Id, string Name, string Version, string Path, string Fingerprint)
{
    // Absent in older records. Status must compare like with like until the next install.
    public bool BuildInputsOnly { get; init; }
}

/// <summary>What the last successful <c>gmm install</c> put into the package.</summary>
public sealed record InstallRecord(DateTime Installed, List<InstalledMod> Mods, List<string> Conflicts)
{
    public Dictionary<string, Dictionary<string, string>>? Choices { get; init; }
    public Dictionary<string, RegistryMod>? Origins { get; init; }
    public InstallSnapshot? Snapshot { get; init; }

    public const string FileName = "installed.json";

    /// <summary>A record meaning "nothing installed": the package holds the original files.</summary>
    public static InstallRecord Vanilla() => new(DateTime.UtcNow, [], []);

    public static InstallRecord? Load(string backupDir)
    {
        var path = System.IO.Path.Combine(backupDir, FileName);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new InvalidDataException($"{path}: {ex.Message}"); }
    }

    public void Save(string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        string path = System.IO.Path.Combine(backupDir, FileName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static void Delete(string backupDir)
    {
        if (Directory.Exists(backupDir)) File.Delete(System.IO.Path.Combine(backupDir, FileName));
    }

    public static InstalledMod Describe(Mod mod) => new(
        mod.Manifest.Id, mod.Manifest.Name, mod.Manifest.Version,
        System.IO.Path.GetFullPath(mod.Directory), Fingerprint(mod)) { BuildInputsOnly = true };

    public static string Fingerprint(Mod mod, bool buildInputsOnly = true)
    {
        string files = Fingerprint(mod.Directory, buildInputsOnly);
        if (mod.Settings.Count == 0) return files;
        var values = mod.Settings.Select(s => new { s.Key, s.Value });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(files + JsonSerializer.Serialize(values))));
    }

    /// <summary>Hash the manifest, top-level patch TOMLs and every replacement.
    /// Repository metadata and documentation do not affect the installed game.</summary>
    public static string Fingerprint(string directory, bool buildInputsOnly = true)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var paths = buildInputsOnly ? BuildFiles(directory)
            : Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories);
        var files = paths
            .Select(f => (Rel: System.IO.Path.GetRelativePath(directory, f).Replace('\\', '/'), Full: f))
            .OrderBy(f => f.Rel, StringComparer.Ordinal);
        var buffer = new byte[65536];
        foreach (var (rel, full) in files)
        {
            using var stream = File.OpenRead(full);
            sha.AppendData(Encoding.UTF8.GetBytes(rel));
            sha.AppendData(BitConverter.GetBytes(stream.Length));
            int read;
            while ((read = stream.Read(buffer)) != 0) sha.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static IEnumerable<string> BuildFiles(string directory)
    {
        yield return Path.Combine(directory, "mod.toml");
        string patches = Path.Combine(directory, "patches");
        if (Directory.Exists(patches))
            foreach (var file in Directory.EnumerateFiles(patches, "*.toml")) yield return file;
        string files = Path.Combine(directory, "files");
        if (Directory.Exists(files))
            foreach (var file in Directory.EnumerateFiles(files, "*", SearchOption.AllDirectories)) yield return file;
    }
}
