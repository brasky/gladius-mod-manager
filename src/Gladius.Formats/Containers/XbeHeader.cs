using System.Buffers.Binary;

namespace Gladius.Formats.Containers;

/// <summary>Reads the title ID from an original-Xbox executable (default.xbe).</summary>
/// <remarks>Image header: magic "XBEH", u32 base address at 0x104, u32 certificate address at 0x118.
/// The certificate's title ID is the u32 at +0x08. Addresses are virtual, and the headers are mapped at
/// the base address, so file offset = address - base.</remarks>
public static class XbeHeader
{
    public static uint ReadTitleId(Stream xbe)
    {
        Span<byte> buf = stackalloc byte[0x11C];
        xbe.Position = 0;
        xbe.ReadExactly(buf);
        if (!buf[..4].SequenceEqual("XBEH"u8)) throw new InvalidDataException("Not an XBE.");
        uint baseAddress = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x104..]);
        uint certAddress = BinaryPrimitives.ReadUInt32LittleEndian(buf[0x118..]);
        long certOffset = (long)certAddress - baseAddress;
        if (certOffset < 0 || certOffset + 12 > xbe.Length) throw new InvalidDataException("XBE certificate address is out of range.");
        Span<byte> id = stackalloc byte[4];
        xbe.Position = certOffset + 8;
        xbe.ReadExactly(id);
        return BinaryPrimitives.ReadUInt32LittleEndian(id);
    }
}
