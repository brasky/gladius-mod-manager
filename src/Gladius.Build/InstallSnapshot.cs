using System.Security.Cryptography;
using System.Text.Json;
using Gladius.Formats.Containers;

namespace Gladius.Build;

/// <summary>Half-open byte interval in the logical package, excluding SVOD hash blocks.</summary>
public sealed record InstallRange(long Start, long End)
{
    public static List<InstallRange> Merge(IEnumerable<InstallRange> ranges)
    {
        var result = new List<InstallRange>();
        foreach (var r in ranges.OrderBy(r => r.Start))
        {
            if (r.Start < 0 || r.Start > r.End) throw new InvalidDataException("Invalid install range.");
            if (r.Start == r.End) continue;
            if (result.Count == 0 || result[^1].End < r.Start) result.Add(r);
            else if (r.End > result[^1].End) result[^1] = new(result[^1].Start, r.End);
        }
        return result;
    }

    /// <summary>Previously written bytes that the new plan will not overwrite.</summary>
    public static IEnumerable<InstallRange> Removed(IEnumerable<InstallRange> previous, IReadOnlyList<InstallRange> next)
    {
        int i = 0;
        foreach (var old in previous)
        {
            long start = old.Start;
            while (i < next.Count && next[i].End <= start) i++;
            for (int j = i; j < next.Count && next[j].Start < old.End; j++)
            {
                if (next[j].Start > start) yield return new(start, next[j].Start);
                start = Math.Max(start, next[j].End);
            }
            if (start < old.End) yield return new(start, old.End);
        }
    }
}

/// <summary>Cache for successful archive-only installs. The backup manifest remains authoritative.</summary>
public sealed record InstallSnapshot(string Inputs, string Files, List<InstallRange> Ranges)
{
    // Missing on older records and in-place edits that did not repack the archive.
    public byte[]? RepackDigests { get; init; }
    public CompactLayout? Layout { get; init; }

    public static string InputKey(IEnumerable<InstalledMod> mods, IReadOnlyList<ModListRow>? disabled)
        => Digest(new { Mods = mods, Disabled = disabled ?? [],
            Builder = typeof(ModBuilder).Module.ModuleVersionId,
            Formats = typeof(GodPackage).Module.ModuleVersionId,
            Installer = System.Reflection.Assembly.GetEntryAssembly()?.ManifestModule.ModuleVersionId });

    // Detect ordinary repairs, updates, missing files and backup changes without rehashing the disc.
    public static string FileKey(string package, string manifest, IEnumerable<string> backedUp,
        IReadOnlyList<InstallRange> ranges, CompactLayout? layout = null)
    {
        var paths = Directory.GetFiles(package + ".data", "Data????").Append(package)
            .Concat(backedUp.Select(p => Path.Combine(Path.GetDirectoryName(manifest)!, p)));
        var stamps = paths.Order(StringComparer.Ordinal).Select(path =>
        {
            var f = new FileInfo(path);
            return new { f.FullName, f.Length, f.LastWriteTimeUtc, f.CreationTimeUtc };
        });
        var files = Digest(new { Manifest = File.ReadAllBytes(manifest), Files = stamps, Ranges = ranges });
        return layout == null ? files : Digest(new { files, layout });
    }

    private static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
