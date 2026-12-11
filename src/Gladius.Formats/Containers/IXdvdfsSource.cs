namespace Gladius.Formats.Containers;

/// <summary>
/// Something that holds an original-Xbox XDVDFS volume: a GOD/SVOD package, a plain XISO, or a full disc image.
/// </summary>
public interface IXdvdfsSource : IDisposable
{
    /// <summary>Reads the 0x800-byte volume descriptor ("MICROSOFT*XBOX*MEDIA" ...).</summary>
    void ReadVolumeDescriptor(Span<byte> buffer);

    /// <summary>Reads bytes at a byte offset measured from XDVDFS sector 0 (sector numbers * 0x800).</summary>
    void Read(long volumeOffset, Span<byte> buffer);
}
