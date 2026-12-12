using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Gladius.Build;

/// <summary>A mod the player has added: where its folder is and whether it is enabled.</summary>
public sealed record ProfileEntry(string Id, string Path, bool Enabled);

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
        try { return JsonSerializer.Deserialize<ModProfile>(File.ReadAllText(path)) ?? new ModProfile(); }
        catch (JsonException ex) { throw new InvalidDataException($"{path}: {ex.Message}"); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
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

    public void MoveToEnd(string id, bool last)
    {
        var entry = Mods[IndexOfExisting(id)];
        Mods.Remove(entry);
        if (last) Mods.Add(entry); else Mods.Insert(0, entry);
    }

    public IEnumerable<ProfileEntry> Enabled => Mods.Where(m => m.Enabled);

    private int IndexOfExisting(string id)
    {
        int i = IndexOf(id);
        return i >= 0 ? i : throw new InvalidOperationException($"No mod '{id}' in the mod list (see 'gmm mods list').");
    }
}

/// <summary>One mod as it was when installed.</summary>
public sealed record InstalledMod(string Id, string Name, string Version, string Path, string Fingerprint);

/// <summary>What the last successful <c>gmm install</c> put into the package.</summary>
public sealed record InstallRecord(DateTime Installed, List<InstalledMod> Mods, List<string> Conflicts)
{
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
        File.WriteAllText(System.IO.Path.Combine(backupDir, FileName),
            JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void Delete(string backupDir)
    {
        if (Directory.Exists(backupDir)) File.Delete(System.IO.Path.Combine(backupDir, FileName));
    }

    public static InstalledMod Describe(Mod mod) => new(
        mod.Manifest.Id, mod.Manifest.Name, mod.Manifest.Version,
        System.IO.Path.GetFullPath(mod.Directory), Fingerprint(mod.Directory));

    /// <summary>SHA-256 over every file in the mod folder (relative path and contents), so an edited
    /// mod is noticed even if its version number didn't change.</summary>
    public static string Fingerprint(string directory)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = System.IO.Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => (Rel: System.IO.Path.GetRelativePath(directory, f).Replace('\\', '/'), Full: f))
            .OrderBy(f => f.Rel, StringComparer.Ordinal);
        foreach (var (rel, full) in files)
        {
            var data = File.ReadAllBytes(full);
            sha.AppendData(Encoding.UTF8.GetBytes(rel));
            sha.AppendData(BitConverter.GetBytes((long)data.Length));
            sha.AppendData(data);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
