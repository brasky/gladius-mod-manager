using System.Buffers.Binary;
using System.Text;

namespace Gladius.Formats.Containers;

/// <summary>One record of an XDVDFS directory.</summary>
public readonly record struct XdvdfsRecord(string Name, uint Sector, uint Size, byte Attributes);

/// <summary>Encodes XDVDFS directory sectors.</summary>
/// <remarks>
/// Every rule here reproduces all 252 directories of the original Gladius disc byte for byte
/// (docs/research/platform-and-formats.md §10, checked by <c>RealDiscTests</c>):
/// <list type="bullet">
/// <item>Records form a binary search tree ordered by name, comparing bytes with ASCII a-z uppercased.</item>
/// <item>The root of each subtree is the lower middle of its sorted range, and records are laid out in
/// pre-order (subtree root, left subtree, right subtree). Child links are u16 counts of 4-byte units
/// from the start of the directory; 0 means no child.</item>
/// <item>A record is 14 bytes plus the name, padded with 0xFF to 4 bytes. A record that would cross
/// a 0x800 sector starts the next sector instead, and the rest of the sector is 0xFF, as is the tail
/// of the last sector.</item>
/// </list>
/// The original disc has no empty directories, so encoding one is refused rather than guessed.
/// </remarks>
public static class XdvdfsDirectory
{
    public const byte DirectoryAttribute = 0x10;
    /// <summary>FILE_ATTRIBUTE_NORMAL. Every file on the original disc has exactly this value.</summary>
    public const byte FileAttribute = 0x80;
    /// <summary>Child links count 4-byte units in a u16, so a directory can't exceed 256 KiB.</summary>
    public const int MaxSize = 0x10000 * 4;
    private const int RecordHeader = 14;

    /// <summary>Name order of the tree: byte order with ASCII a-z treated as A-Z.</summary>
    public static int CompareNames(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int d = Upper(a[i]) - Upper(b[i]);
            if (d != 0) return d;
        }
        return a.Length - b.Length;

        static int Upper(char c) => c is >= 'a' and <= 'z' ? c - 0x20 : c;
    }

    /// <summary>Throws unless <paramref name="name"/> is 1-255 printable ASCII characters other than
    /// path separators. The original disc uses only such names.</summary>
    public static void ValidateName(string name)
    {
        if (name.Length is 0 or > 255)
            throw new ArgumentException($"Disc names must be 1-255 characters: '{name}'.", nameof(name));
        if (name is "." or ".." || name.Any(c => c is < (char)0x20 or > (char)0x7E or '/' or '\\'))
            throw new ArgumentException($"Disc names must be printable ASCII without '/' or '\\': '{name}'.", nameof(name));
    }

    public static byte[] Encode(IReadOnlyCollection<XdvdfsRecord> records)
    {
        if (records.Count == 0)
            throw new NotSupportedException("Empty directories are not supported: the original disc has none, so their encoding is unverified.");
        var items = records.ToArray();
        foreach (var r in items) ValidateName(r.Name);
        Array.Sort(items, (x, y) => CompareNames(x.Name, y.Name));
        for (int i = 1; i < items.Length; i++)
        {
            if (CompareNames(items[i - 1].Name, items[i].Name) == 0)
                throw new ArgumentException($"Duplicate disc names (case is ignored): '{items[i - 1].Name}', '{items[i].Name}'.");
        }

        var output = new MemoryStream();
        Emit(0, items.Length);
        Pad(output, -output.Length & (Xdvdfs.SectorSize - 1));
        if (output.Length > MaxSize)
            throw new NotSupportedException($"Directory is {output.Length:N0} bytes; XDVDFS allows at most {MaxSize:N0}.");
        return output.ToArray();

        // Returns the record's offset, or 0 for an empty range (no record but the root sits at 0).
        int Emit(int lo, int hi)
        {
            if (lo >= hi) return 0;
            int mid = (lo + hi - 1) / 2;
            var r = items[mid];
            int length = RecordHeader + r.Name.Length;
            int padded = (length + 3) & ~3;
            long sectorLeft = Xdvdfs.SectorSize - output.Length % Xdvdfs.SectorSize;
            if (padded > sectorLeft) Pad(output, sectorLeft);

            int at = checked((int)output.Length);
            if (at / 4 > ushort.MaxValue)
                throw new NotSupportedException($"Directory exceeds the {MaxSize:N0}-byte XDVDFS limit.");
            var record = new byte[padded];
            record.AsSpan(length).Fill(0xFF);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), r.Sector);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), r.Size);
            record[12] = r.Attributes;
            record[13] = (byte)r.Name.Length;
            Encoding.ASCII.GetBytes(r.Name, record.AsSpan(RecordHeader));
            output.Write(record);

            int left = Emit(lo, mid);
            int right = Emit(mid + 1, hi);
            long end = output.Position;
            output.Position = at;
            Span<byte> links = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(links, checked((ushort)(left / 4)));
            BinaryPrimitives.WriteUInt16LittleEndian(links[2..], checked((ushort)(right / 4)));
            output.Write(links);
            output.Position = end;
            return at;
        }
    }

    private static void Pad(Stream s, long count)
    {
        for (long i = 0; i < count; i++) s.WriteByte(0xFF);
    }
}
