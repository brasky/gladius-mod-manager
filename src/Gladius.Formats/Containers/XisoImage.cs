namespace Gladius.Formats.Containers;

/// <summary>
/// A plain XDVDFS image file: either a trimmed "XISO" (descriptor at 0x10000) or a full
/// redump-style disc image (game partition at 0x18300000). This is the format xemu loads.
/// </summary>
public sealed class XisoImage : IXdvdfsSource
{
    private static readonly long[] CandidateBases = [0, 0x18300000, 0x0FD90000, 0x02080000];
    private readonly FileStream _fs;
    public long PartitionBase { get; }

    private XisoImage(FileStream fs, long partitionBase)
    {
        _fs = fs;
        PartitionBase = partitionBase;
    }

    public static XisoImage Open(string path)
    {
        var fs = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[20];
        foreach (var b in CandidateBases)
        {
            if (b + 0x10000 + 20 > fs.Length) continue;
            fs.Position = b + 0x10000;
            fs.ReadExactly(magic);
            if (magic.SequenceEqual(Xdvdfs.Magic)) return new XisoImage(fs, b);
        }
        fs.Dispose();
        throw new InvalidDataException("No XDVDFS volume descriptor found.");
    }

    public void ReadVolumeDescriptor(Span<byte> buffer) => Read(32L * Xdvdfs.SectorSize, buffer[..Xdvdfs.SectorSize]);

    public void Read(long volumeOffset, Span<byte> buffer)
    {
        _fs.Position = PartitionBase + volumeOffset;
        _fs.ReadExactly(buffer);
    }

    public void Dispose() => _fs.Dispose();
}
