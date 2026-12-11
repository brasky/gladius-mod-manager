using System.Buffers.Binary;
using System.IO.Compression;

namespace Gladius.Formats.Bec;

/// <summary>One record of the BEC file table (16 bytes, little-endian).</summary>
/// <param name="Hash">BecHash of the normalized path. The table is sorted by this value.</param>
/// <param name="Offset">Absolute byte offset of the payload in the archive (aligned to <see cref="BecArchive.Alignment"/>).</param>
/// <param name="StoredSize">Low 24 bits of the third field: zlib stream size, or 0 when stored uncompressed.</param>
/// <param name="Flags">High byte of the third field. 0x02 appears on ~10% of entries; meaning unknown in v3
/// (the engine treats it as an alias marker only when version &gt;= 4). Preserve on repack.</param>
/// <param name="Size">Uncompressed size.</param>
public readonly record struct BecEntry(uint Hash, uint Offset, uint StoredSize, byte Flags, uint Size)
{
    public bool IsCompressed => StoredSize != 0;
}

/// <summary>
/// Reader for the Gladius "BEC" archive (magic " ceb", version 3 on Xbox).
/// </summary>
/// <remarks>
/// Header (0x10 bytes): magic " ceb", u16 version, u16 alignment, u32 entry count, u32 unknown.
/// Followed by <c>count</c> <see cref="BecEntry"/> records sorted by hash. Payloads are zlib
/// streams (78 01) or raw when StoredSize is 0. Identical payloads share an offset.
/// </remarks>
public sealed class BecArchive : IDisposable
{
    public const uint MagicValue = 0x62656320; // " ceb" read as little-endian u32
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly BecEntry[] _entries;

    public ushort Version { get; }
    public ushort Alignment { get; }
    public uint HeaderUnknown { get; }
    public IReadOnlyList<BecEntry> Entries => _entries;

    private BecArchive(Stream stream, bool ownsStream, ushort version, ushort alignment, uint unknown, BecEntry[] entries)
    {
        _stream = stream;
        _ownsStream = ownsStream;
        Version = version;
        Alignment = alignment;
        HeaderUnknown = unknown;
        _entries = entries;
    }

    public static BecArchive Open(string path) => Open(File.OpenRead(path), ownsStream: true);

    public static BecArchive Open(Stream stream, bool ownsStream = false)
    {
        Span<byte> hdr = stackalloc byte[0x10];
        stream.Position = 0;
        stream.ReadExactly(hdr);
        if (BinaryPrimitives.ReadUInt32LittleEndian(hdr) != MagicValue)
            throw new InvalidDataException("Not a BEC archive.");
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..]);
        ushort alignment = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..]);
        uint unknown = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..]);
        if (count > 1_000_000) throw new InvalidDataException($"Implausible entry count {count}.");

        var table = new byte[count * 16];
        stream.ReadExactly(table);
        var entries = new BecEntry[count];
        for (int i = 0; i < count; i++)
        {
            var e = table.AsSpan(i * 16, 16);
            uint sizeAndFlags = BinaryPrimitives.ReadUInt32LittleEndian(e[8..]);
            entries[i] = new BecEntry(
                BinaryPrimitives.ReadUInt32LittleEndian(e),
                BinaryPrimitives.ReadUInt32LittleEndian(e[4..]),
                sizeAndFlags & 0x00FFFFFF,
                (byte)(sizeAndFlags >> 24),
                BinaryPrimitives.ReadUInt32LittleEndian(e[12..]));
        }
        return new BecArchive(stream, ownsStream, version, alignment, unknown, entries);
    }

    /// <summary>Binary search by hash, mirroring the engine's lookup.</summary>
    public bool TryGetEntry(uint hash, out BecEntry entry)
    {
        int lo = 0, hi = _entries.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            uint h = _entries[mid].Hash;
            if (h == hash) { entry = _entries[mid]; return true; }
            if (h < hash) lo = mid + 1; else hi = mid - 1;
        }
        entry = default;
        return false;
    }

    public bool TryGetEntry(string path, out BecEntry entry) => TryGetEntry(BecHash.Compute(path), out entry);

    public byte[] Read(BecEntry entry)
    {
        var result = new byte[entry.Size];
        if (entry.Size == 0) return result;
        lock (_stream)
        {
            _stream.Position = entry.Offset;
            if (!entry.IsCompressed)
            {
                _stream.ReadExactly(result);
                return result;
            }
            var compressed = new byte[entry.StoredSize];
            _stream.ReadExactly(compressed);
            using var z = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
            z.ReadExactly(result);
            return result;
        }
    }

    /// <summary>
    /// Plans replacing an entry's contents without moving anything: the new payload goes in the
    /// entry's existing slot (up to the next entry's offset) and only its table record changes.
    /// Compressed entries stay compressed, raw entries stay raw. Flags are preserved.
    /// </summary>
    /// <exception cref="NotSupportedException">The payload is shared with another entry, or the new
    /// payload does not fit in the slot (relocation is not implemented yet).</exception>
    public BecReplacement PlanReplace(BecEntry entry, byte[] newData)
    {
        int index = Array.IndexOf(_entries, entry);
        if (index < 0) throw new ArgumentException("Entry is not part of this archive.", nameof(entry));
        if (_entries.Count(e => e.Offset == entry.Offset && e.Size != 0) > 1)
            throw new NotSupportedException($"Entry {entry.Hash:x8} shares its payload with another entry.");

        long slotEnd = _stream.Length;
        foreach (var e in _entries)
            if (e.Offset > entry.Offset && e.Offset < slotEnd) slotEnd = e.Offset;
        long slot = slotEnd - entry.Offset;

        byte[] payload = newData;
        uint stored = 0;
        if (entry.IsCompressed)
        {
            var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(newData);
            payload = ms.ToArray();
            stored = (uint)payload.Length;
            if (stored > 0x00FFFFFF) throw new NotSupportedException("Compressed payload exceeds 16 MiB.");
        }
        if (payload.Length > slot)
            throw new NotSupportedException(
                $"New payload for {entry.Hash:x8} is {payload.Length} bytes; its slot holds {slot}. Relocation is not supported yet.");

        // Zero whatever is left of the old payload so the slot holds no stale data.
        long oldLength = entry.IsCompressed ? entry.StoredSize : entry.Size;
        var padded = new byte[Math.Max(payload.Length, Math.Min(oldLength, slot))];
        payload.CopyTo(padded, 0);

        var newEntry = entry with { StoredSize = stored, Size = (uint)newData.Length };
        var record = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(record, newEntry.Hash);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), newEntry.Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), newEntry.StoredSize | (uint)newEntry.Flags << 24);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(12), newEntry.Size);
        return new BecReplacement(newEntry, entry.Offset, padded, 0x10 + index * 16L, record);
    }

    public void Dispose()
    {
        if (_ownsStream) _stream.Dispose();
    }
}

/// <summary>Bytes to write (offsets relative to the start of the archive) to replace one entry.</summary>
public sealed record BecReplacement(BecEntry Entry, long PayloadOffset, byte[] Payload, long TableOffset, byte[] TableRecord);
