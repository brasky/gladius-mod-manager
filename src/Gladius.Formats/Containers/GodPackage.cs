using System.Buffers.Binary;
using System.Text;

namespace Gladius.Formats.Containers;

/// <summary>
/// Read-only view of an Xbox 360 "Games on Demand" package (STFS-family header + SVOD data files)
/// that wraps an original-Xbox XDVDFS image, as shipped in the PC backward-compatibility release.
/// </summary>
/// <remarks>
/// Each Data#### file is laid out as one master hash block followed by 0xCB groups of
/// [sub-hash block + 0xCC data blocks], all blocks 0x1000 bytes. The logical data stream is the
/// concatenation of the data blocks. Only the "enhanced GDF" layout is supported, which is what
/// Gladius uses: the volume descriptor sits at logical offset 0 and directory/file sector N lives at
/// logical sector N - (2 * StartDataBlock - 2).
/// This class never writes; hash blocks are not verified (see <see cref="SvodHashTree"/>).
/// </remarks>
public sealed class GodPackage : IXdvdfsSource
{
    public const int BlockSize = 0x1000;
    public const int DataBlocksPerGroup = 0xCC;
    public const int GroupsPerFile = 0xCB;
    public const long DataBlocksPerFile = DataBlocksPerGroup * GroupsPerFile;
    public const int SectorSize = 0x800;

    private readonly FileStream[] _dataFiles;
    private readonly long _volumeToLogical;

    public string Magic { get; }
    /// <summary>The stored package signature bytes in file order.</summary>
    public ReadOnlyMemory<byte> Signature { get; }
    public uint ContentType { get; }
    public uint TitleId { get; }
    public string DisplayName { get; }
    public uint DataFileCount { get; }
    public uint VolumeType { get; }
    public byte SvodFeatures { get; }
    public uint DataBlockCount { get; }
    public uint StartDataBlock { get; }
    public bool EnhancedGdfLayout => (SvodFeatures & 0x40) != 0;

    private GodPackage(byte[] header, FileStream[] dataFiles)
    {
        _dataFiles = dataFiles;
        Magic = Encoding.ASCII.GetString(header, 0, 4);
        // CON places a certificate before the package signature. LIVE/PIRS place padding after it.
        Signature = Magic == "CON " ? header.AsMemory(0x1AC, 0x80) : header.AsMemory(0x004, 0x100);
        ContentType = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x344));
        TitleId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x360));
        // SVOD volume descriptor at 0x379.
        SvodFeatures = header[0x391];
        DataBlockCount = (uint)(header[0x392] << 16 | header[0x393] << 8 | header[0x394]);
        StartDataBlock = (uint)(header[0x395] | header[0x396] << 8 | header[0x397] << 16);
        DataFileCount = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x39D));
        VolumeType = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x3A9));
        DisplayName = ReadUtf16BeZ(header.AsSpan(0x411, 0x80));
        _volumeToLogical = (2L * StartDataBlock - 2) * SectorSize;
    }

    /// <param name="headerPath">Path to the package header file (e.g. Content\Game\DefaultPackage).
    /// Data files are expected in "&lt;headerPath&gt;.data\Data####".</param>
    public static GodPackage Open(string headerPath) => Open(headerPath, null);

    /// <summary>Read selected data files from their original backups, leaving the live game intact.</summary>
    public static GodPackage Open(string headerPath, IReadOnlyDictionary<string, string>? originals)
    {
        var header = new byte[0x1000];
        using (var fs = File.OpenRead(headerPath))
        {
            fs.ReadExactly(header);
        }

        var magic = Encoding.ASCII.GetString(header, 0, 4);
        if (magic is not ("PIRS" or "LIVE" or "CON "))
            throw new InvalidDataException($"Not an STFS-family package (magic '{magic}').");

        var dataDir = headerPath + ".data";
        var paths = Directory.GetFiles(dataDir, "Data????").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) throw new FileNotFoundException("No SVOD data files found.", dataDir);
        var files = new FileStream[paths.Length];
        try
        {
            for (int i = 0; i < paths.Length; i++)
                files[i] = File.OpenRead(originals?.GetValueOrDefault(paths[i]) ?? paths[i]);
        }
        catch
        {
            foreach (var file in files) file?.Dispose();
            throw;
        }

        var pkg = new GodPackage(header, files);
        if (pkg.VolumeType != 1)
        {
            pkg.Dispose();
            throw new NotSupportedException($"Volume type {pkg.VolumeType} is not SVOD.");
        }
        if (!pkg.EnhancedGdfLayout)
        {
            pkg.Dispose();
            throw new NotSupportedException("Only the enhanced-GDF SVOD layout is supported so far.");
        }
        return pkg;
    }

    public void ReadVolumeDescriptor(Span<byte> buffer) => ReadLogical(0, buffer[..SectorSize]);

    public void Read(long volumeOffset, Span<byte> buffer) => ReadLogical(VolumeToLogical(volumeOffset), buffer);

    /// <summary>Converts an XDVDFS volume byte offset to an offset in the logical data stream.</summary>
    public long VolumeToLogical(long volumeOffset) => volumeOffset - _volumeToLogical;

    /// <summary>Reads from the logical stream (concatenated data blocks, hash blocks skipped).</summary>
    public void ReadLogical(long offset, Span<byte> buffer)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        while (!buffer.IsEmpty)
        {
            long block = offset / BlockSize;
            int inner = (int)(offset % BlockSize);
            int n = Math.Min(buffer.Length, BlockSize - inner);
            var (fileIndex, physical) = BlockToPhysical(block);
            if (fileIndex >= _dataFiles.Length) throw new EndOfStreamException("Read past end of SVOD data.");
            var fs = _dataFiles[fileIndex];
            fs.Position = physical + inner;
            fs.ReadExactly(buffer[..n]);
            buffer = buffer[n..];
            offset += n;
        }
    }

    public static (int FileIndex, long PhysicalOffset) BlockToPhysical(long logicalBlock)
    {
        long fileIndex = logicalBlock / DataBlocksPerFile;
        long b = logicalBlock % DataBlocksPerFile;
        long group = b / DataBlocksPerGroup;
        long inGroup = b % DataBlocksPerGroup;
        long physical = BlockSize                                   // master hash block
                        + group * (BlockSize + DataBlocksPerGroup * BlockSize)
                        + BlockSize                                 // this group's sub-hash block
                        + inGroup * BlockSize;
        return ((int)fileIndex, physical);
    }

    private static string ReadUtf16BeZ(ReadOnlySpan<byte> span)
    {
        var sb = new StringBuilder();
        for (int i = 0; i + 1 < span.Length; i += 2)
        {
            char c = (char)(span[i] << 8 | span[i + 1]);
            if (c == '\0') break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        foreach (var f in _dataFiles) f.Dispose();
    }
}
