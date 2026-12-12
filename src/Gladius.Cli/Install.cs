using System.Diagnostics;
using System.Globalization;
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

    public static int Run(string package, IReadOnlyList<string> modDirs, string? backupDir,
                          IReadOnlyList<ModListRow>? disabledMods = null)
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

        var dropped = (InstallRecord.Load(backupDir)?.Mods ?? [])
            .Where(old => !mods.Any(m => m.Manifest.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (dropped.Count > 0)
            Console.WriteLine($"Removing previously installed mods not in this install: {string.Join(", ", dropped.Select(d => d.Id))}");

        // Always build from vanilla: put back anything a previous install changed.
        if (File.Exists(Path.Combine(backupDir, ManifestName)))
        {
            Console.WriteLine("Restoring originals from the previous install...");
            RestoreFiles(package, backupDir);
        }
        if (Directory.Exists(backupDir)) InstallRecord.Vanilla().Save(backupDir); // until this install succeeds
        var record = new InstallRecord(DateTime.UtcNow, mods.Select(InstallRecord.Describe).ToList(), []);

        // Plan every write while the package is open read-only.
        var writes = new List<(long Logical, byte[] Data)>();
        var expected = new Dictionary<string, byte[]>();
        using var repacked = new FileStream(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20, FileOptions.DeleteOnClose);
        using var stagedDisc = new FileStream(
            Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20, FileOptions.DeleteOnClose);
        long archiveLogical;
        Stream stagedData = repacked;
        using (var pkg = GodPackage.Open(package))
        {
            var fs = new Xdvdfs(pkg);
            var becFile = fs.Find("gladius.bec") ?? throw new FileNotFoundException("gladius.bec not found on disc.");
            long becVolume = (long)becFile.StartSector * Xdvdfs.SectorSize;
            archiveLogical = pkg.VolumeToLogical(becVolume);
            using var bec = BecArchive.Open(fs.OpenFile(becFile), ownsStream: true);

            var screen = mods.Select(m => new ModListRow(m.Manifest.Name, m.Manifest.Version, Enabled: true))
                             .Concat(disabledMods ?? []).ToList();
            var replacements = PlanReplacements(mods, bec, record.Conflicts, expected, screen);

            try
            {
                foreach (var (hash, data) in replacements)
                {
                    bec.TryGetEntry(hash, out var entry);
                    var plan = bec.PlanReplace(entry, data);
                    writes.Add((archiveLogical + plan.PayloadOffset, plan.Payload));
                    writes.Add((archiveLogical + plan.TableOffset, plan.TableRecord));
                }
            }
            catch (NotSupportedException ex)
            {
                Console.WriteLine($"{ex.Message} Repacking the BEC...");
                bec.Repack(repacked, replacements, (long)pkg.DataBlockCount * GodPackage.BlockSize);
                writes.Clear();
                Console.WriteLine($"Repacked archive uses {repacked.Length:N0} bytes (original extent {becFile.Size:N0}).");
                if (repacked.Length > becFile.Size)
                {
                    var layout = new XdvdfsRepack(pkg, fs, becFile);
                    Console.WriteLine($"Staging a compacted disc with {layout.Capacity:N0} bytes available for the archive...");
                    byte[] rootSector = layout.Stage(stagedDisc, repacked);
                    writes.Add((20, rootSector));
                    archiveLogical = layout.LogicalOffset;
                    stagedData = stagedDisc;
                }
            }
        }
        bool hasXbe = mods.Any(m => m.XbePatches.Count > 0);
        if (writes.Count == 0 && stagedData.Length == 0 && !hasXbe)
        {
            Console.WriteLine("Mods change nothing; the package is vanilla.");
            record.Save(backupDir);
            return 0;
        }

        var ranges = writes.Select(w => (w.Logical, w.Data.Length));
        for (long offset = 0; offset < stagedData.Length; offset += 1L << 30)
            ranges = ranges.Append((archiveLogical + offset, (int)Math.Min(1L << 30, stagedData.Length - offset)));
        var affected = GodPackageWriter.AffectedFiles(package, ranges);
        Backup(package, backupDir, affected);

        // Data blocks only: the emulator rejects a changed header (signature) but doesn't check the
        // hash tree, so the header and hash blocks stay as shipped. See GodPackageWriter.
        Console.WriteLine($"Writing mod data ({affected.Count} package files)...");
        try
        {
            using (var writer = GodPackageWriter.Open(package))
            {
                stagedData.Position = 0;
                var buffer = new byte[1 << 20];
                int read;
                while ((read = stagedData.Read(buffer)) > 0)
                {
                    writer.WriteLogical(archiveLogical, buffer.AsSpan(0, read));
                    archiveLogical += read;
                }
                foreach (var (logical, data) in writes) writer.WriteLogical(logical, data);
            }

            using var pkg = GodPackage.Open(package);
            var fs = new Xdvdfs(pkg);
            var archive = fs.Find("gladius.bec") ?? throw new InvalidDataException("gladius.bec missing after install.");
            using var bec = BecArchive.Open(fs.OpenFile(archive), ownsStream: true);
            foreach (var (path, data) in expected)
            {
                if (!bec.TryGetEntry(ReplacementHash(path), out var e) || !bec.Read(e).AsSpan().SequenceEqual(data))
                    throw new InvalidDataException($"Read-back of {path} does not match.");
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            try { RestoreFiles(package, backupDir); }
            catch (Exception restoreError) when (restoreError is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                InstallRecord.Delete(backupDir); // state unknown
                throw new InvalidOperationException(
                    $"Install failed ({error.Message}). Restore also failed ({restoreError.Message}). Originals are in {backupDir}.", restoreError);
            }
            throw new InvalidOperationException($"Install failed and originals were restored: {error.Message}", error);
        }

        // Native code mods: patch default.xbe at its final location and bypass the emulator's
        // section-digest check, so the edits run with the header (and its signature) left intact.
        try
        {
            ApplyXbePatches(package, backupDir, mods, record.Conflicts);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            try { RestoreFiles(package, backupDir); EmuDigestPatch.Remove(EmuDigestPatch.ContentDir(package)); }
            catch (Exception restoreError) when (restoreError is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                InstallRecord.Delete(backupDir);
                throw new InvalidOperationException(
                    $"XBE patch failed ({error.Message}). Restore also failed ({restoreError.Message}). Originals are in {backupDir}.", restoreError);
            }
            throw new InvalidOperationException($"XBE patch failed and originals were restored: {error.Message}", error);
        }

        record.Save(backupDir);
        Console.WriteLine($"Installed {string.Join(", ", mods.Select(m => $"{m.Manifest.Name} {m.Manifest.Version}"))}. " +
                          $"Read-back OK. Originals are in {backupDir}");
        return 0;
    }

    /// <summary>Applies every mod's <c>[[xbe_patch]]</c> to default.xbe at its final location in the
    /// package, after ensuring the emulator digest check is bypassed. Header edits and overlaps are
    /// rejected/reported so the RSA signature stays valid.</summary>
    internal static void ApplyXbePatches(string package, string backupDir, IReadOnlyList<Mod> mods, ICollection<string> conflicts)
    {
        var patches = mods.SelectMany(m => m.XbePatches.Select(p => (Id: m.Manifest.Id, Patch: p))).ToList();
        if (patches.Count == 0) return;

        string content = EmuDigestPatch.ContentDir(package);
        if (EmuDigestPatch.Status(content) == EmuDigestPatch.State.Patched)
            Console.WriteLine("Emulator already patched for native code mods.");
        else if (!EmuDigestPatch.Apply(content, backupDir))
            Console.WriteLine("  warning: could not find the emulator's digest-check site; XBE code mods will not run until it is patched (gmm emu-patch).");

        byte[] xbe;
        long xbeLogical;
        using (var pkg = GodPackage.Open(package))
        {
            var fs = new Xdvdfs(pkg);
            var entry = fs.Find("default.xbe") ?? throw new FileNotFoundException("default.xbe not found on disc.");
            xbeLogical = pkg.VolumeToLogical((long)entry.StartSector * Xdvdfs.SectorSize);
            using var s = fs.OpenFile(entry);
            xbe = new byte[entry.Size];
            s.ReadExactly(xbe);
        }
        var img = new XbeImage(xbe);

        var owner = new Dictionary<long, string>();
        var resolved = new List<(long Offset, byte[] Bytes)>();
        foreach (var (id, p) in patches)
        {
            long off = p.FileOffset ?? img.VirtualToFileOffset(p.VirtualAddress!.Value)
                ?? throw new InvalidDataException($"{p.Source}: va 0x{p.VirtualAddress:X} is not inside any XBE section.");
            if (off < 0 || off + p.Bytes.Length > xbe.Length)
                throw new InvalidDataException($"{p.Source}: xbe_patch at 0x{off:X}+{p.Bytes.Length} is past the end of default.xbe.");
            if (img.IsHeaderOffset(off) || img.SectionForFileRange(off, p.Bytes.Length) is null)
                throw new InvalidDataException($"{p.Source}: xbe_patch at 0x{off:X} is not inside a section's data; editing the XBE header would break the signature.");
            if (p.Expect != null && !xbe.AsSpan((int)off, p.Expect.Length).SequenceEqual(p.Expect))
                throw new InvalidDataException($"{p.Source}: xbe_patch 'expect' does not match the current bytes at 0x{off:X} in default.xbe.");
            for (int i = 0; i < p.Bytes.Length; i++)
            {
                if (owner.TryGetValue(off + i, out var prev) && prev != id)
                    conflicts.Add($"default.xbe: {id} overwrites 0x{off + i:X}, which {prev} also patches.");
                owner[off + i] = id;
            }
            p.Bytes.CopyTo(xbe, (int)off);
            resolved.Add((off, p.Bytes));
        }
        foreach (var c in conflicts.Where(c => c.StartsWith("default.xbe:", StringComparison.Ordinal))) Console.WriteLine($"  conflict: {c}");

        var writes = resolved.Select(r => (xbeLogical + r.Offset, r.Bytes)).ToList();
        var affected = GodPackageWriter.AffectedFiles(package, writes.Select(w => (w.Item1, w.Bytes.Length)));
        Backup(package, backupDir, affected);
        Console.WriteLine($"Patching default.xbe ({patches.Count} native edit(s))...");
        using (var writer = GodPackageWriter.Open(package))
            foreach (var (logical, bytes) in writes) writer.WriteLogical(logical, bytes);

        using (var pkg = GodPackage.Open(package))
        {
            var fs = new Xdvdfs(pkg);
            using var s = fs.OpenFile(fs.Find("default.xbe")!);
            foreach (var (off, bytes) in resolved)
            {
                var check = new byte[bytes.Length];
                s.Position = off;
                s.ReadExactly(check);
                if (!check.AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException($"Read-back of default.xbe at 0x{off:X} does not match.");
            }
        }
    }

    /// <summary>Applies the mods to the archive's files. Returns the new contents by entry hash and adds
    /// each changed path to <paramref name="expected"/> for read-back checks.</summary>
    internal static Dictionary<uint, byte[]> PlanReplacements(IReadOnlyList<Mod> mods, BecArchive bec,
        ICollection<string> conflicts, Dictionary<string, byte[]> expected, IReadOnlyList<ModListRow>? modListScreen = null)
    {
        byte[]? ReadOriginal(string path) => bec.TryGetEntry(ReplacementHash(path), out var e) ? bec.Read(e) : null;
        var changed = ModBuilder.Apply(mods, ReadOriginal, conflicts);
        foreach (var c in conflicts) Console.WriteLine($"  conflict: {c}");
        // The in-game mod list, in the school's Questions screen (see ModListScreen). Not a mod, so it
        // isn't in the install record.
        if (modListScreen != null && !ModListScreen.Apply(changed, ReadOriginal, modListScreen, conflicts.ToList()))
            Console.WriteLine("  note: no free FAQ slot for the in-game mod list; skipped.");
        var replacements = new Dictionary<uint, byte[]>();
        foreach (var (path, data) in changed.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            uint hash = ReplacementHash(path);
            if (!replacements.TryAdd(hash, data))
                throw new InvalidDataException($"Multiple paths target BEC entry {hash:x8}. Use the same path in each mod.");
            expected[path] = data;
        }
        return replacements;
    }

    // Accept the filenames emitted by bec-extract for entries whose original path is unknown.
    internal static uint ReplacementHash(string path)
    {
        const string prefix = "_unnamed/";
        string normalized = BecHash.Normalize(path);
        string stem = Path.GetFileNameWithoutExtension(normalized);
        if (normalized.StartsWith(prefix, StringComparison.Ordinal)
            && normalized.AsSpan(prefix.Length).IndexOf('/') < 0
            && stem.Length == 8
            && uint.TryParse(stem, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hash))
            return hash;

        return BecHash.ComputeNormalized(normalized);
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
            InstallRecord.Delete(backupDir);
            Console.WriteLine($"No backup in {backupDir}; nothing to restore.");
            return 0;
        }
        EnsureNotRunning();
        RestoreFiles(package, backupDir);
        EmuDigestPatch.Remove(EmuDigestPatch.ContentDir(package)); // no XBE mods left; restore the emulator too
        InstallRecord.Vanilla().Save(backupDir);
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

    internal static void EnsureNotRunning()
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
