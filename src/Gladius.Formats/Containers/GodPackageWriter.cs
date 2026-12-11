namespace Gladius.Formats.Containers;

/// <summary>
/// Writes data blocks of a GOD/SVOD package in place. The header and the SVOD hash blocks are
/// never touched.
/// </summary>
/// <remarks>
/// <para>This is deliberate. The official emulator (Xbox PC backward-compatibility release) checks
/// the header against its RSA signature at startup and exits if they differ, so recomputing the
/// root and header hashes makes a package unbootable. It does not check data blocks against the
/// hash tree, so writing data alone works. See docs/research/platform-and-formats.md, section 7.</para>
/// <para>The result fails <see cref="SvodHashTree.Verify"/> for every written block. Callers must
/// back up <see cref="AffectedFiles"/> before writing.</para>
/// </remarks>
public sealed class GodPackageWriter : IDisposable
{
    private readonly string[] _dataPaths;
    private readonly FileStream?[] _streams;

    private GodPackageWriter(string[] dataPaths)
    {
        _dataPaths = dataPaths;
        _streams = new FileStream?[dataPaths.Length];
    }

    public static GodPackageWriter Open(string headerPath)
    {
        using (GodPackage.Open(headerPath)) { } // validates the header and layout
        var files = Directory.GetFiles(headerPath + ".data", "Data????").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new GodPackageWriter(files);
    }

    /// <summary>
    /// The data files a set of logical writes will modify, relative to the folder holding the header.
    /// </summary>
    public static IReadOnlyList<string> AffectedFiles(string headerPath, IEnumerable<(long LogicalOffset, int Length)> writes)
    {
        var files = new SortedSet<int>();
        foreach (var (offset, length) in writes)
        {
            if (length == 0) continue;
            int first = SvodHashTree.Locate(offset / GodPackage.BlockSize).File;
            int last = SvodHashTree.Locate((offset + length - 1) / GodPackage.BlockSize).File;
            for (int f = first; f <= last; f++) files.Add(f);
        }
        var name = Path.GetFileName(headerPath);
        return files.Select(i => Path.Combine(name + ".data", $"Data{i:D4}")).ToList();
    }

    public void WriteLogical(long offset, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            long block = offset / GodPackage.BlockSize;
            int inner = (int)(offset % GodPackage.BlockSize);
            int n = Math.Min(data.Length, GodPackage.BlockSize - inner);
            var (file, physical) = GodPackage.BlockToPhysical(block);
            var fs = Stream(file);
            fs.Position = physical + inner;
            fs.Write(data[..n]);
            data = data[n..];
            offset += n;
        }
    }

    /// <summary>Flushes everything written to disk.</summary>
    public void Flush()
    {
        foreach (var s in _streams) s?.Flush(flushToDisk: true);
    }

    private FileStream Stream(int file)
    {
        if (file >= _dataPaths.Length) throw new EndOfStreamException("Write past end of SVOD data.");
        return _streams[file] ??= new FileStream(_dataPaths[file], FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
    }

    public void Dispose()
    {
        Flush();
        foreach (var s in _streams) s?.Dispose();
    }
}
