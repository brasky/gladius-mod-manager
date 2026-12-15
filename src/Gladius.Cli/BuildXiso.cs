using System.Diagnostics;
using Gladius.Build;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;

namespace Gladius.Cli;

/// <summary>
/// Builds an expanded XISO for xemu: the source disc with mods applied, where the archive may grow
/// without the GOD package's fixed size. The source is only read.
/// </summary>
internal static class BuildXiso
{
    // Inferred, not measured: the emulated drive's cache image (RawPartition, §8 of the research notes)
    // is ~2.2 GB for the three cache partitions X:, Y:, Z:. The game copies gladius.bec to a file of the
    // same size on Z: whenever it opens the archive (§8), and what it does when that fails is unknown.
    private const long ZCacheWarning = 700L * 1000 * 1000;

    /// <param name="compact">Rebuild the archive with <see cref="BecArchive.Repack"/> (smaller, slower, moves
    /// payloads) instead of appending replacements after the original payloads.</param>
    public static int Run(string source, string output, IReadOnlyList<Mod> mods, bool compact = false)
    {
        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output);
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The output must not be the source.");
        foreach (var mod in mods) ModRegistry.CheckDownloadedMod(mod);
        var sw = Stopwatch.StartNew();

        using var disc = Program.OpenDisc(source);
        if (disc is GodPackage)
        {
            // An installed package with mods in place would apply them twice (and patches would fail).
            Console.WriteLine("Checking that the package is unmodified...");
            var problems = SvodHashTree.Verify(source);
            if (problems.Count > 0)
                throw new InvalidOperationException(
                    "The package has changed data blocks (mods installed in place?). Run 'gmm restore' first, " +
                    "or build from the original package in the backup folder.");
        }
        var fs = new Xdvdfs(disc);

        var xbe = fs.Find("default.xbe") ?? throw new FileNotFoundException("default.xbe not found on disc.");
        uint titleId;
        using (var xbeStream = fs.OpenFile(xbe)) titleId = XbeHeader.ReadTitleId(xbeStream);
        foreach (var m in mods)
            if (m.Manifest.Game != null && !m.Manifest.Game.Equals(titleId.ToString("X8"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{m.Manifest.Id} is for title {m.Manifest.Game}, not {titleId:X8}.");

        var builder = XisoBuilder.FromDisc(fs);
        var expected = new Dictionary<string, byte[]>();
        string? archiveTemp = null;
        try
        {
            if (mods.Count > 0)
            {
                var becFile = fs.Find("gladius.bec") ?? throw new FileNotFoundException("gladius.bec not found on disc.");
                using var bec = BecArchive.Open(fs.OpenFile(becFile), ownsStream: true);
                var replacements = Install.PlanReplacements(mods, bec, [], expected);
                if (replacements.Count > 0)
                {
                    archiveTemp = Path.Combine(Path.GetTempPath(), "gmm-" + Path.GetRandomFileName());
                    long length;
                    using (var archive = File.Create(archiveTemp))
                    {
                        if (compact) bec.Repack(archive, replacements, uint.MaxValue);
                        else bec.WriteAppended(archive, replacements);
                        length = archive.Length;
                    }
                    Console.WriteLine($"gladius.bec: {becFile.Size:N0} -> {length:N0} bytes ({replacements.Count} entries replaced).");
                    if (length > ZCacheWarning)
                        Console.WriteLine($"Warning: gladius.bec is over {ZCacheWarning / 1_000_000} MB. The game copies it to a same-size " +
                                          "z:\\gladius.bec cache, and Z: is about 750 MB. Behaviour past that is untested.");
                    string path = archiveTemp;
                    builder.SetFile("gladius.bec", length, () => File.OpenRead(path));
                }
            }

            string partial = output + ".partial";
            Console.WriteLine($"Writing {output}...");
            long total;
            using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                long reported = 0;
                total = builder.Write(stream, new ConsoleProgress(written =>
                {
                    if (written - reported < 512L << 20) return;
                    reported = written;
                    Console.WriteLine($"  {written / (1 << 20):N0} MiB");
                }));
            }
            File.Move(partial, output, overwrite: true);
            Console.WriteLine($"Wrote {total:N0} bytes in {sw.Elapsed.TotalSeconds:F0}s.");
        }
        finally
        {
            if (archiveTemp != null) File.Delete(archiveTemp);
        }

        VerifyOutput(output, builder, expected);
        return 0;
    }

    /// <summary>Reads the image back through the normal reader: every file present with its size, and
    /// every modded archive entry equal to what the mods produced.</summary>
    private static void VerifyOutput(string output, XisoBuilder builder, Dictionary<string, byte[]> expected)
    {
        using var image = XisoImage.Open(output);
        var fs = new Xdvdfs(image);
        var actual = fs.Enumerate().Where(e => !e.IsDirectory).ToDictionary(e => e.Path, e => (long)e.Size, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, length) in builder.Files())
        {
            if (!actual.TryGetValue(path, out var size) || size != length)
                throw new InvalidDataException($"Read-back: {path} is missing or has the wrong size.");
        }
        if (actual.Count != builder.Files().Count) throw new InvalidDataException("Read-back: unexpected extra files.");
        if (expected.Count > 0)
        {
            using var bec = BecArchive.Open(fs.OpenFile(fs.Find("gladius.bec")!), ownsStream: true);
            foreach (var (path, data) in expected)
            {
                if (!bec.TryGetEntry(Install.ReplacementHash(path), out var e) || !bec.Read(e).AsSpan().SequenceEqual(data))
                    throw new InvalidDataException($"Read-back of {path} does not match.");
            }
        }
        Console.WriteLine($"Read-back OK: {actual.Count} files{(expected.Count > 0 ? $", {expected.Count} modded archive entries" : "")}.");
    }

    private sealed class ConsoleProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
