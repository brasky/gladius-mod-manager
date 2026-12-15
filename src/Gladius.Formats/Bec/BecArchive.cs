using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;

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
        int index = IndexOf(hash);
        entry = index >= 0 ? _entries[index] : default;
        return index >= 0;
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

    /// <summary>Rebuilds a v3 archive within a caller-supplied disc budget, allowing entries to move.</summary>
    public void Repack(Stream destination, IReadOnlyDictionary<uint, byte[]> replacements, long capacity,
                       BecRepackCache? cache = null)
    {
        if (Version != 3 || Alignment == 0)
            throw new NotSupportedException("Repacking requires a version 3 BEC with a valid alignment.");

        var uniquePayloads = new Dictionary<uint, (uint Offset, uint StoredSize)>();
        var payloadGroups = _entries.Where(e => e.Size != 0).ToLookup(e => e.Offset);
        var rebuilt = new BecEntry[_entries.Length];
        long tableEnd = 0x10 + 16L * _entries.Length;
        destination.SetLength(0);
        destination.Position = Align(tableEnd);
        uint maxStored = HeaderUnknown & 0x00FFFFFF;

        // Keep stock aliases together only when their new bytes and storage mode agree.
        // The first owner is always written before its aliases, even across batches.
        var order = Enumerable.Range(0, _entries.Length).OrderBy(i => _entries[i].Offset).ToArray();
        var owners = new Dictionary<uint, int>();
        var aliases = new Dictionary<int, int>();
        var changedOwners = new List<int>();
        uint? lastOffset = null;
        foreach (int i in order)
        {
            var e = _entries[i];
            if (e.Size == 0) continue;
            if (!replacements.TryGetValue(e.Hash, out var data))
            {
                owners.TryAdd(e.Offset, i);
                continue;
            }
            if (lastOffset != e.Offset) changedOwners.Clear();
            lastOffset = e.Offset;
            int owner = changedOwners.FindIndex(j => _entries[j].IsCompressed == e.IsCompressed &&
                data.AsSpan().SequenceEqual(replacements[_entries[j].Hash]));
            if (owner < 0) changedOwners.Add(i);
            else aliases.Add(i, changedOwners[owner]);
        }

        cache?.Begin(_entries.Length, Alignment);
        byte[]? Prepare(int i)
        {
            if (aliases.ContainsKey(i)) return null;
            var entry = _entries[i];
            if (replacements.TryGetValue(entry.Hash, out var data))
            {
                if (!entry.IsCompressed) return data;
                return cache?.TryReuse(i, entry.Hash, data, replacement: true)
                    ?? CompressAndRemember(i, data, replacement: true);
            }
            if (entry.Size == 0 || owners[entry.Offset] != i) return null;

            var group = payloadGroups[entry.Offset];
            uint length = group.Max(e => e.IsCompressed ? e.StoredSize : e.Size);
            var bytes = ReadStored(entry.Offset, length);
            // A one-sector stream cannot shrink enough to save space. Mixed groups
            // must keep their original bytes and each member's original metadata.
            if (!entry.IsCompressed || length <= Alignment || group.Any(e => e.StoredSize != entry.StoredSize))
                return bytes;
            return cache?.TryReuse(i, entry.Hash, bytes, replacement: false)
                ?? CompressAndRemember(i, bytes, replacement: false);
        }

        byte[] CompressAndRemember(int index, byte[] source, bool replacement)
        {
            byte[] result;
            if (replacement)
                result = Compress(source, CompressionLevel.SmallestSize);
            else
            {
                using var input = new ZLibStream(new MemoryStream(source), CompressionMode.Decompress);
                using var plain = new MemoryStream();
                input.CopyTo(plain);
                var smaller = Compress(plain.GetBuffer().AsSpan(0, (int)plain.Length), CompressionLevel.Optimal);
                result = Align(smaller.Length) < Align(source.Length) ? smaller : source;
            }
            cache?.Remember(index, source, result, replacement);
            return result;
        }

        // Bound outstanding buffers by batching on input size. Only compression runs
        // in parallel. Reads lock the source stream, and writes retain physical order.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) };
        for (int start = 0, end = 0; start < order.Length; start = end)
        {
            long volume = 0;
            do
            {
                var e = _entries[order[end++]];
                volume += replacements.TryGetValue(e.Hash, out var data) ? data.Length : (long)e.Size;
            } while (end < order.Length && volume < (64L << 20));

            var batch = new byte[]?[end - start];
            try
            {
                Parallel.For(start, end, options, j => batch[j - start] = Prepare(order[j]));
            }
            catch (AggregateException error)
            {
                // Preserve the caller's I/O and format error handling.
                ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
                throw;
            }

            for (int j = start; j < end; j++)
            {
                int i = order[j];
                var entry = _entries[i];
                var bytes = batch[j - start];
                if (aliases.TryGetValue(i, out int owner))
                {
                    var shared = rebuilt[owner];
                    rebuilt[i] = entry with { Offset = shared.Offset, StoredSize = shared.StoredSize, Size = shared.Size };
                }
                else if (replacements.TryGetValue(entry.Hash, out var replacement))
                {
                    uint stored = entry.IsCompressed ? (uint)bytes!.Length : 0;
                    if (stored > 0x00FFFFFF)
                        throw new NotSupportedException($"Compressed entry {entry.Hash:x8} exceeds the 24-bit BEC size field.");
                    maxStored = Math.Max(maxStored, stored);
                    rebuilt[i] = entry with { Offset = Append(bytes!), StoredSize = stored, Size = (uint)replacement.Length };
                }
                else if (entry.Size == 0)
                    rebuilt[i] = entry;
                else
                {
                    if (bytes != null)
                    {
                        uint stored = entry.IsCompressed ? (uint)bytes.Length : 0;
                        uniquePayloads.Add(entry.Offset, (Append(bytes), stored));
                    }
                    var payload = uniquePayloads[entry.Offset];
                    uint size = payloadGroups[entry.Offset].All(e => e.StoredSize == entry.StoredSize)
                        ? payload.StoredSize : entry.StoredSize;
                    rebuilt[i] = entry with { Offset = payload.Offset, StoredSize = size };
                }
            }
        }

        destination.Position = 0;
        using var header = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
        header.Write(MagicValue);
        header.Write(Version);
        header.Write(Alignment);
        header.Write(_entries.Length);
        header.Write((HeaderUnknown & 0xFF000000) | maxStored);
        foreach (var entry in rebuilt)
        {
            header.Write(entry.Hash);
            header.Write(entry.Offset);
            header.Write(entry.StoredSize | (uint)entry.Flags << 24);
            header.Write(entry.Size);
        }

        long Align(long position) => (position + Alignment - 1) / Alignment * Alignment;

        uint Append(byte[] bytes)
        {
            long offset = Align(destination.Position);
            if (offset + bytes.Length > capacity)
                throw new NotSupportedException($"Repacked BEC exceeds the {capacity:N0}-byte budget.");
            destination.Position = offset;
            destination.Write(bytes);
            return checked((uint)offset);
        }
    }

    /// <summary>
    /// Copies the archive to <paramref name="destination"/> and appends each replacement after the old
    /// end, for targets without a size budget (an XISO). Every other payload keeps its offset and bytes,
    /// and the replaced payloads stay behind unreferenced. Compressed entries stay compressed and raw
    /// entries stay raw; flags are preserved. Header field 0x0C (largest stored size) is raised if needed,
    /// as <see cref="Repack"/> does. The result ends on an alignment boundary, as the original does.
    /// </summary>
    public void WriteAppended(Stream destination, IReadOnlyDictionary<uint, byte[]> replacements)
    {
        if (Alignment == 0) throw new NotSupportedException("The archive has no alignment.");
        destination.SetLength(0);
        lock (_stream)
        {
            _stream.Position = 0;
            _stream.CopyTo(destination, 1 << 20);
        }

        uint maxStored = HeaderUnknown & 0x00FFFFFF;
        long end = destination.Length;
        Span<byte> record = stackalloc byte[16];
        foreach (var (hash, data) in replacements.OrderBy(r => r.Key))
        {
            int index = IndexOf(hash);
            if (index < 0) throw new InvalidDataException($"Entry {hash:x8} is not in the archive.");
            var entry = _entries[index];
            byte[] payload = entry.IsCompressed ? Compress(data, CompressionLevel.SmallestSize) : data;
            uint stored = entry.IsCompressed ? (uint)payload.Length : 0;
            if (stored > 0x00FFFFFF)
                throw new NotSupportedException($"Compressed entry {hash:x8} exceeds the 24-bit BEC size field.");
            long offset = AlignUp(end);
            if (offset + payload.Length > uint.MaxValue)
                throw new NotSupportedException("The archive would exceed the 4 GiB reach of its u32 offsets.");
            destination.Position = offset;
            destination.Write(payload);
            end = offset + payload.Length;
            maxStored = Math.Max(maxStored, stored);

            BinaryPrimitives.WriteUInt32LittleEndian(record, hash);
            BinaryPrimitives.WriteUInt32LittleEndian(record[4..], (uint)offset);
            BinaryPrimitives.WriteUInt32LittleEndian(record[8..], stored | (uint)entry.Flags << 24);
            BinaryPrimitives.WriteUInt32LittleEndian(record[12..], (uint)data.Length);
            destination.Position = 0x10 + index * 16L;
            destination.Write(record);
        }
        destination.SetLength(AlignUp(end));
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(field, (HeaderUnknown & 0xFF000000) | maxStored);
        destination.Position = 0x0C;
        destination.Write(field);

        long AlignUp(long position) => (position + Alignment - 1) / Alignment * Alignment;
    }

    private int IndexOf(uint hash)
    {
        int lo = 0, hi = _entries.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            uint h = _entries[mid].Hash;
            if (h == hash) return mid;
            if (h < hash) lo = mid + 1; else hi = mid - 1;
        }
        return -1;
    }

    internal byte[] ReadStored(uint offset, uint size)
    {
        var bytes = new byte[size];
        lock (_stream)
        {
            _stream.Position = offset;
            _stream.ReadExactly(bytes);
        }
        return bytes;
    }

    private static byte[] Compress(ReadOnlySpan<byte> data, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, level, leaveOpen: true))
            z.Write(data);
        return output.ToArray();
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
            payload = Compress(newData, CompressionLevel.SmallestSize);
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
