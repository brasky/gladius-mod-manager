using System.Buffers.Binary;

namespace Gladius.Formats.Containers;

/// <summary>A section of an original-Xbox executable: its virtual address and its raw bytes in the file.</summary>
public readonly record struct XbeSection(string Name, uint VirtualAddress, uint VirtualSize, uint RawAddress, uint RawSize)
{
    public bool ContainsFileRange(long offset, int length) =>
        offset >= RawAddress && offset + length <= (long)RawAddress + RawSize;

    public bool ContainsVirtual(uint va) => va >= VirtualAddress && va < VirtualAddress + RawSize;
}

/// <summary>
/// Parses an original-Xbox executable (<c>default.xbe</c>) enough to map virtual addresses to file
/// offsets and to tell header bytes from section bytes.
/// </summary>
/// <remarks>
/// Image header: magic "XBEH" (0x00), RSA signature (0x04, 256 bytes), base address (0x104),
/// size of headers (0x108), certificate address (0x118), section count (0x11C), section-headers
/// address (0x120). Each section header is 0x38 bytes: flags (0x00), virtual addr (0x04), virtual
/// size (0x08), raw addr = file offset (0x0C), raw size (0x10), name address (0x14), SHA-1 digest
/// (0x24). Addresses are virtual; the headers map at the base address, so file offset = addr - base.
///
/// The RSA signature covers the header (which holds every section's digest). Editing section bytes
/// without touching the header therefore keeps the signature valid; see <see cref="IsHeaderOffset"/>.
/// </remarks>
public sealed class XbeImage
{
    public uint BaseAddress { get; }
    public uint SizeOfHeaders { get; }
    public IReadOnlyList<XbeSection> Sections { get; }

    public XbeImage(ReadOnlySpan<byte> xbe)
    {
        if (xbe.Length < 0x178 || !xbe[..4].SequenceEqual("XBEH"u8)) throw new InvalidDataException("Not an XBE.");
        BaseAddress = BinaryPrimitives.ReadUInt32LittleEndian(xbe[0x104..]);
        SizeOfHeaders = BinaryPrimitives.ReadUInt32LittleEndian(xbe[0x108..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(xbe[0x11C..]);
        uint headersAddr = BinaryPrimitives.ReadUInt32LittleEndian(xbe[0x120..]);
        long table = (long)headersAddr - BaseAddress;
        if (count > 4096 || table < 0 || table + (long)count * 0x38 > xbe.Length)
            throw new InvalidDataException("XBE section headers are out of range.");

        var sections = new List<XbeSection>((int)count);
        for (int i = 0; i < count; i++)
        {
            var h = xbe.Slice((int)(table + i * 0x38), 0x38);
            uint va = BinaryPrimitives.ReadUInt32LittleEndian(h[0x04..]);
            uint vsize = BinaryPrimitives.ReadUInt32LittleEndian(h[0x08..]);
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(h[0x0C..]);
            uint rsize = BinaryPrimitives.ReadUInt32LittleEndian(h[0x10..]);
            uint nameAddr = BinaryPrimitives.ReadUInt32LittleEndian(h[0x14..]);
            sections.Add(new XbeSection(ReadName(xbe, (long)nameAddr - BaseAddress), va, vsize, raw, rsize));
        }
        Sections = sections;
    }

    /// <summary>True when the file offset is in the signed header (before any section's raw data).</summary>
    public bool IsHeaderOffset(long offset) => offset < SizeOfHeaders;

    /// <summary>The section whose raw data fully contains the file range, or null (header, padding, or spanning).</summary>
    public XbeSection? SectionForFileRange(long offset, int length) =>
        Sections.FirstOrDefault(s => s.ContainsFileRange(offset, length)) is { RawSize: > 0 } s ? s : null;

    /// <summary>Converts a virtual address to a file offset, or null when it is not inside a section's raw data.</summary>
    public long? VirtualToFileOffset(uint va)
    {
        foreach (var s in Sections)
            if (s.ContainsVirtual(va)) return s.RawAddress + (va - s.VirtualAddress);
        return null;
    }

    private static string ReadName(ReadOnlySpan<byte> xbe, long offset)
    {
        if (offset < 0 || offset >= xbe.Length) return "";
        int end = offset < xbe.Length ? xbe[(int)offset..].IndexOf((byte)0) : -1;
        return end <= 0 ? "" : System.Text.Encoding.ASCII.GetString(xbe.Slice((int)offset, end));
    }
}
