using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gladius.Build;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;

namespace Gladius.Cli;

/// <summary>
/// Installs mods into the installed GOD package in place, so the official emulator runs them.
/// Every file is backed up before it is first written, and every install starts from those originals.
/// </summary>
internal static class Install
{
    public const string GladiusTitleId = "4C410008";
    // App user model ID of the Xbox PC backward-compatibility release (GameLaunchHelper.exe).
    public const string GladiusAppId = "Xbox360BackwardCompatibil.PrimaryGladius_ksqcvrsvwz2jp!App";
    private const string ManifestName = "backup.json";

    private sealed record BackupFile(string Path, long Size, string Sha256);
    private sealed record BackupManifest(string Package, DateTime Created, List<BackupFile> Files);

    public static string DefaultBackupDir(uint titleId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GladiusModManager", "backup", titleId.ToString("X8"));

    public static int Run(string package, IReadOnlyList<string> modDirs, string? backupDir)
    {
        package = Path.GetFullPath(package);
        var mods = modDirs.Select(Mod.Load).ToList();
        uint titleId;
        using (var g = GodPackage.Open(package)) titleId = g.TitleId;
        foreach (var m in mods)
            if (m.Manifest.Game != null && !m.Manifest.Game.Equals(titleId.ToString("X8"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{m.Manifest.Id} is for title {m.Manifest.Game}, not {titleId:X8}.");
        backupDir ??= DefaultBackupDir(titleId);
        EnsureNotRunning();

        // Always build from vanilla: put back anything a previous install changed.
        if (File.Exists(Path.Combine(backupDir, ManifestName)))
        {
            Console.WriteLine("Restoring originals from the previous install...");
            RestoreFiles(package, backupDir);
        }

        // Plan every write while the package is open read-only.
        var writes = new List<(long Logical, byte[] Data)>();
        var expected = new Dictionary<string, byte[]>();
        using (var pkg = GodPackage.Open(package))
        {
            var fs = new Xdvdfs(pkg);
            var becFile = fs.Find("gladius.bec") ?? throw new FileNotFoundException("gladius.bec not found on disc.");
            long becVolume = (long)becFile.StartSector * Xdvdfs.SectorSize;
            using var bec = BecArchive.Open(fs.OpenFile(becFile), ownsStream: true);

            var changed = ModBuilder.Apply(mods, path => bec.TryGetEntry(path, out var e) ? bec.Read(e) : null);
            foreach (var (path, data) in changed.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                bec.TryGetEntry(path, out var entry);
                var plan = bec.PlanReplace(entry, data);
                writes.Add((pkg.VolumeToLogical(becVolume + plan.PayloadOffset), plan.Payload));
                writes.Add((pkg.VolumeToLogical(becVolume + plan.TableOffset), plan.TableRecord));
                expected[path] = data;
                Console.WriteLine($"  {path}: {entry.Size} -> {data.Length} bytes " +
                                  $"(stored {plan.Payload.Length:N0} of slot, entry {entry.Hash:x8})");
            }
        }
        if (writes.Count == 0)
        {
            Console.WriteLine("Mods change nothing; the package is vanilla.");
            return 0;
        }

        var affected = GodPackageWriter.AffectedFiles(package, writes.Select(w => (w.Logical, w.Data.Length)));
        Backup(package, backupDir, affected);

        // Data blocks only: the emulator rejects a changed header (signature) but doesn't check the
        // hash tree, so the header and hash blocks stay as shipped. See GodPackageWriter.
        Console.WriteLine($"Writing {writes.Count} ranges ({affected.Count} files)...");
        using (var writer = GodPackageWriter.Open(package))
            foreach (var (logical, data) in writes) writer.WriteLogical(logical, data);

        // Read back through the normal reader to prove the game will see the new contents.
        using (var pkg = GodPackage.Open(package))
        {
            var fs = new Xdvdfs(pkg);
            using var bec = BecArchive.Open(fs.OpenFile(fs.Find("gladius.bec")!), ownsStream: true);
            foreach (var (path, data) in expected)
            {
                if (!bec.TryGetEntry(path, out var e) || !bec.Read(e).AsSpan().SequenceEqual(data))
                    throw new InvalidDataException($"Read-back of {path} does not match. Run 'gmm restore'.");
            }
        }
        Console.WriteLine($"Installed {string.Join(", ", mods.Select(m => $"{m.Manifest.Name} {m.Manifest.Version}"))}. " +
                          $"Read-back OK. Originals are in {backupDir}");
        return 0;
    }

    public static int Restore(string package, string? backupDir)
    {
        package = Path.GetFullPath(package);
        if (backupDir == null)
        {
            using var g = GodPackage.Open(package);
            backupDir = DefaultBackupDir(g.TitleId);
        }
        if (!File.Exists(Path.Combine(backupDir, ManifestName)))
        {
            Console.WriteLine($"No backup in {backupDir}; nothing to restore.");
            return 0;
        }
        EnsureNotRunning();
        RestoreFiles(package, backupDir);
        Console.WriteLine("Restored the original files.");
        return 0;
    }

    public static int Launch()
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{GladiusAppId}") { UseShellExecute = false });
        Console.WriteLine("Launching Gladius through the Xbox app...");
        return 0;
    }

    private static void Backup(string package, string backupDir, IReadOnlyList<string> files)
    {
        var root = Path.GetDirectoryName(package)!;
        var manifestPath = Path.Combine(backupDir, ManifestName);
        var manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath))!
            : new BackupManifest(package, DateTime.UtcNow, []);
        if (!string.Equals(manifest.Package, package, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{backupDir} holds a backup of {manifest.Package}, not {package}.");

        if (manifest.Files.Count == 0)
        {
            // First backup: make sure we are about to save a consistent package, not a damaged one.
            Console.WriteLine("Checking the package hash tree before the first backup...");
            var problems = SvodHashTree.Verify(package);
            if (problems.Count > 0)
                throw new InvalidDataException($"The installed package is not consistent ({problems[0]}); " +
                                               "repair the game in the Xbox app first.");
        }

        foreach (var rel in files)
        {
            if (manifest.Files.Any(f => f.Path.Equals(rel, StringComparison.OrdinalIgnoreCase))) continue;
            var dst = Path.Combine(backupDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(Path.Combine(root, rel), dst, overwrite: true);
            manifest.Files.Add(new BackupFile(rel, new FileInfo(dst).Length, Sha256(dst)));
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"  backed up {rel}");
        }
    }

    private static void RestoreFiles(string package, string backupDir)
    {
        var root = Path.GetDirectoryName(package)!;
        var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(backupDir, ManifestName)))!;
        foreach (var f in manifest.Files)
        {
            var src = Path.Combine(backupDir, f.Path);
            if (Sha256(src) != f.Sha256) throw new InvalidDataException($"Backup of {f.Path} is damaged; repair the game in the Xbox app.");
            var dst = Path.Combine(root, f.Path);
            if (File.Exists(dst) && new FileInfo(dst).Length == f.Size && Sha256(dst) == f.Sha256) continue;
            File.Copy(src, dst, overwrite: true);
            Console.WriteLine($"  restored {f.Path}");
        }
    }

    private static void EnsureNotRunning()
    {
        foreach (var name in new[] { "Emu", "EmuMenu", "GameLaunchHelper" })
            if (Process.GetProcessesByName(name).Length > 0)
                throw new InvalidOperationException($"Close Gladius first ({name}.exe is running).");
    }

    private static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }
}
