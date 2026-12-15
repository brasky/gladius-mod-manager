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
    internal const string ManifestName = "backup.json";

    private sealed record BackupFile(string Path, long Size, string Sha256);
    private sealed record BackupManifest(string Package, DateTime Created, List<BackupFile> Files);

    public static string DefaultBackupDir(uint titleId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GladiusModManager", "backup", titleId.ToString("X8"));

    public static int Run(string package, IReadOnlyList<Mod> mods, string? backupDir,
                          IReadOnlyList<ModListRow>? disabledMods = null)
    {
        package = Path.GetFullPath(package);
        uint titleId;
        using (var g = GodPackage.Open(package)) titleId = g.TitleId;
        foreach (var m in mods)
            if (m.Manifest.Game != null && !m.Manifest.Game.Equals(titleId.ToString("X8"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{m.Manifest.Id} is for title {m.Manifest.Game}, not {titleId:X8}.");
        backupDir ??= DefaultBackupDir(titleId);
        EnsureNotRunning();

        foreach (var mod in mods) ModRegistry.CheckDownloadedMod(mod);
        // Emulator code patches live outside the package. Sync them first, so a version mismatch stops
        // the install before any game file changes and every exit below leaves them in step.
        SyncEmulatorCode(package, backupDir, mods);
        var previous = InstallRecord.Load(backupDir);
        var record = new InstallRecord(DateTime.UtcNow, mods.Select(InstallRecord.Describe).ToList(), [])
        {
            Origins = mods.Select(m => ModRegistry.Origin(m.Directory)).OfType<RegistryMod>()
                .ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase),
            Choices = mods.Where(m => m.Settings.Count > 0).ToDictionary(m => m.Manifest.Id,
                m => m.Settings.ToDictionary(s => s.Key, s => s.Value))
        };
        bool hasXbe = mods.Any(m => m.XbePatches.Count > 0);
        string inputs = InstallSnapshot.InputKey(record.Mods, disabledMods);
        string manifestPath = Path.Combine(backupDir, ManifestName);
        var manifest = File.Exists(manifestPath) ? ReadManifest(package, backupDir) : null;
        if (manifest == null && previous?.Snapshot != null)
            throw new InvalidDataException("Missing original backup manifest. Restore the backup or repair the game first.");

        var baseline = hasXbe ? null : previous?.Snapshot;
        if (baseline != null && manifest != null)
        {
            if (baseline.Ranges == null || baseline.Files != InstallSnapshot.FileKey(
                    package, manifestPath, manifest.Files.Select(f => f.Path), baseline.Ranges, baseline.Layout))
                baseline = null;
            else if (baseline.Inputs == inputs)
            {
                Console.WriteLine("Already installed. No game files changed.");
                return 0;
            }
        }

        var dropped = (previous?.Mods ?? [])
            .Where(old => !mods.Any(m => m.Manifest.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (dropped.Count > 0)
            Console.WriteLine($"Removing previously installed mods not in this install: {string.Join(", ", dropped.Select(d => d.Id))}");

        // Older records, external edits and native installs use the verified full restore.
        Dictionary<string, string>? originals = null;
        if (manifest != null)
        {
            if (baseline == null)
            {
                Console.WriteLine("Checking and restoring originals for a full install...");
                InstallRecord.Delete(backupDir);
                RestoreFiles(package, backupDir);
                InstallRecord.Vanilla().Save(backupDir);
            }
            else
            {
                Console.WriteLine("Planning incremental install from originals...");
                originals = OriginalFiles(package, backupDir, manifest);
            }
        }

        Console.WriteLine("Preparing mod patches and the in-game mod list...");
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
        byte[]? repackDigests = null;
        CompactLayout? compactLayout = null;
        long retainedBytes = 0;
        using (var pkg = GodPackage.Open(package, originals))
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
            catch (NotSupportedException)
            {
                Console.WriteLine("Repacking game archive...");
                using var live = baseline?.RepackDigests == null ? null : GodPackage.Open(package);
                using var previousArchive = live == null ? null : OpenCachedArchive(live);
                var cache = hasXbe ? null : new BecRepackCache(previousArchive, baseline?.RepackDigests);
                bec.Repack(repacked, replacements, (long)pkg.DataBlockCount * GodPackage.BlockSize, cache);
                repackDigests = cache?.Digests;
                if (cache is { Reused: > 0 })
                    Console.WriteLine($"Reused {cache.Reused:N0} verified archive streams.");
                writes.Clear();
                Console.WriteLine($"Repacked archive uses {repacked.Length:N0} bytes (original extent {becFile.Size:N0}).");
                if (repacked.Length > becFile.Size)
                {
                    var layout = new XdvdfsRepack(pkg, fs, becFile, baseline?.Layout);
                    compactLayout = layout.Layout;
                    Console.WriteLine($"Staging a compacted disc with {layout.Capacity:N0} bytes available for the archive...");
                    byte[] rootSector = layout.Stage(stagedDisc, repacked, out retainedBytes, reusePrefix: true);
                    if (retainedBytes > 0)
                        Console.WriteLine($"Kept {retainedBytes:N0} bytes of the compacted disc in place.");
                    writes.Add((20, rootSector));
                    archiveLogical = layout.LogicalOffset;
                    stagedData = stagedDisc;
                }
            }
        }
        var ranges = writes.Select(w => (w.Logical, w.Data.Length));
        // Retained bytes stay modded. Include them in the snapshot even though the
        // staging file now starts after them, or the gap restore would undo them.
        long extent = retainedBytes + stagedData.Length;
        for (long offset = 0; offset < extent; offset += 1L << 30)
            ranges = ranges.Append((archiveLogical + offset, (int)Math.Min(1L << 30, extent - offset)));
        var next = InstallRange.Merge(ranges.Select(r => new InstallRange(r.Logical, r.Logical + r.Length)));
        var removed = InstallRange.Removed(baseline?.Ranges ?? [], next).ToList();
        if (next.Count == 0 && removed.Count == 0 && !hasXbe)
        {
            Console.WriteLine("Mods change nothing; the package is vanilla.");
            record.Save(backupDir);
            return 0;
        }

        var affected = GodPackageWriter.AffectedFiles(package, ranges);
        if (affected.Count > 0) Backup(package, backupDir, affected);

        // Invalidate before the first write. An interruption must force a verified restore.
        InstallRecord.Delete(backupDir);
        Console.WriteLine(baseline == null ? $"Writing mod data ({affected.Count} package files)..."
            : "Comparing and writing changed blocks...");
        try
        {
            using (var writer = GodPackageWriter.Open(package))
            {
                var buffer = new byte[1 << 20];
                var scratch = new byte[buffer.Length];
                long written = 0;
                void Apply(long offset, ReadOnlySpan<byte> data)
                {
                    if (baseline != null) written += writer.WriteChanged(offset, data, scratch);
                    else writer.WriteLogical(offset, data);
                }

                // New writes cover any overlap. Only the gaps need their original bytes back.
                if (removed.Count > 0)
                {
                    using var source = GodPackage.Open(package, OriginalFiles(package, backupDir, ReadManifest(package, backupDir)));
                    foreach (var gap in removed)
                    {
                        for (long pos = gap.Start; pos < gap.End; pos += buffer.Length)
                        {
                            var bytes = buffer.AsSpan(0, (int)Math.Min(buffer.Length, gap.End - pos));
                            source.ReadLogical(pos, bytes);
                            Apply(pos, bytes);
                        }
                    }
                }

                archiveLogical += retainedBytes;
                stagedData.Position = 0;
                int read;
                while ((read = stagedData.Read(buffer)) > 0)
                {
                    Apply(archiveLogical, buffer.AsSpan(0, read));
                    archiveLogical += read;
                }
                foreach (var (logical, data) in writes) Apply(logical, data);
                if (baseline != null) Console.WriteLine($"Incremental install wrote {written:N0} bytes.");
            }

            Console.WriteLine("Checking installed files...");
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

        if (!hasXbe)
        {
            var files = ReadManifest(package, backupDir).Files.Select(f => f.Path);
            record = record with
            {
                Snapshot = new(inputs, InstallSnapshot.FileKey(package, manifestPath, files, next, compactLayout), next)
                {
                    RepackDigests = repackDigests, Layout = compactLayout
                }
            };
        }
        record.Save(backupDir);
        Console.WriteLine($"Installed {string.Join(", ", mods.Select(m => $"{m.Manifest.Name} {m.Manifest.Version}"))}. " +
                          $"Read-back OK. Originals are in {backupDir}");
        return 0;
    }

    private static BecArchive? OpenCachedArchive(GodPackage package)
    {
        try
        {
            var fs = new Xdvdfs(package);
            var archive = fs.Find("gladius.bec");
            return archive == null ? null : BecArchive.Open(fs.OpenFile(archive), ownsStream: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
            // Cached streams are optional. Rebuild from the original archive instead.
            return null;
        }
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
            Console.WriteLine("  warning: could not find the emulator's digest-check site; XBE code mods will not run on this installation.");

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
            if (File.Exists(Path.Combine(backupDir, EmuCodePatch.StateName)))
            {
                EnsureNotRunning();
                SyncEmulatorCode(package, backupDir, []); // a code-only mod leaves no file backup
            }
            Console.WriteLine($"No backup in {backupDir}; nothing to restore.");
            return 0;
        }
        EnsureNotRunning();
        RestoreFiles(package, backupDir);
        EmuDigestPatch.Remove(EmuDigestPatch.ContentDir(package)); // no XBE mods left; restore the emulator too
        SyncEmulatorCode(package, backupDir, []);
        InstallRecord.Vanilla().Save(backupDir);
        Console.WriteLine("Restored the original files.");
        return 0;
    }

    /// <summary>Applies the mods' <c>[[emu_patch]]</c> edits and undoes ones no longer installed.</summary>
    internal static void SyncEmulatorCode(string package, string backupDir, IReadOnlyList<Mod> mods)
    {
        string content = EmuDigestPatch.ContentDir(package);
        var modules = Directory.Exists(content) ? Directory.GetFiles(content, "xefu_*.dll") : [];
        EmuCodePatch.Sync(modules, Path.Combine(backupDir, EmuCodePatch.StateName),
            mods.SelectMany(m => m.EmuPatches.Select(p => (m.Manifest.Id, p))));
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
            ? ReadManifest(package, backupDir)
            : new BackupManifest(package, DateTime.UtcNow, []);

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
            File.WriteAllText(manifestPath + ".tmp", JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(manifestPath + ".tmp", manifestPath, overwrite: true);
            Console.WriteLine($"  backed up {rel}");
        }
    }

    private static BackupManifest ReadManifest(string package, string backupDir)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(backupDir, ManifestName)));
            if (manifest?.Files == null || !string.Equals(manifest.Package, package, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Backup in {backupDir} does not match {package}.");
            return manifest;
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid backup manifest.", ex); }
    }

    private static Dictionary<string, string> OriginalFiles(string package, string backupDir, BackupManifest manifest) =>
        manifest.Files.ToDictionary(f => Path.Combine(Path.GetDirectoryName(package)!, f.Path),
            f => Path.Combine(backupDir, f.Path), StringComparer.OrdinalIgnoreCase);

    private static void RestoreFiles(string package, string backupDir)
    {
        var root = Path.GetDirectoryName(package)!;
        var manifest = ReadManifest(package, backupDir);
        int index = 0;
        foreach (var f in manifest.Files)
        {
            Console.WriteLine($"Checking originals {++index}/{manifest.Files.Count}: {f.Path}");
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
