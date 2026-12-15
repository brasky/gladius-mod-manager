using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Gladius.Formats.Bec;

/// <summary>
/// One repack's optional acceleration data. Payloads stay in the previous installed BEC.
/// Only one SHA-256 per table row is persisted. The caller owns the previous archive.
/// </summary>
public sealed class BecRepackCache(BecArchive? previous = null, byte[]? previousDigests = null)
{
    private const int Width = SHA256.HashSizeInBytes;
    private int _reused;
    private ushort _alignment;
    public int Reused => _reused;
    public byte[] Digests { get; private set; } = [];

    internal void Begin(int count, ushort alignment)
    {
        _alignment = alignment;
        _reused = 0;
        Digests = new byte[checked(count * Width)];
    }

    // Workers write disjoint slots. Include the codec, storage policy, input length
    // and both byte sequences so a changed source or damaged result is a cache miss.
    private void Digest(byte[] source, byte[] result, bool replacement, Span<byte> output)
    {
        Span<byte> prefix = stackalloc byte[24];
        typeof(ZLibStream).Module.ModuleVersionId.TryWriteBytes(prefix);
        prefix[16] = 1; // Repack policy version
        prefix[17] = replacement ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(prefix[18..], source.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[22..], _alignment);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        hash.AppendData(source);
        hash.AppendData(result);
        hash.GetHashAndReset(output);
    }

    internal void Remember(int index, byte[] source, byte[] result, bool replacement) =>
        Digest(source, result, replacement, Digests.AsSpan(index * Width, Width));

    internal byte[]? TryReuse(int index, uint key, byte[] source, bool replacement)
    {
        if (previous == null || previousDigests?.Length != Digests.Length ||
            !previous.TryGetEntry(key, out var entry) || !entry.IsCompressed ||
            (replacement && entry.Size != source.Length)) return null;

        byte[] candidate;
        try
        {
            // An original stream is only changed if the new stream saves whole sectors.
            candidate = !replacement && entry.StoredSize == source.Length
                ? source : previous.ReadStored(entry.Offset, entry.StoredSize);
        }
        catch (IOException) { return null; }

        Span<byte> digest = stackalloc byte[Width];
        Digest(source, candidate, replacement, digest);
        if (!digest.SequenceEqual(previousDigests.AsSpan(index * Width, Width))) return null;
        digest.CopyTo(Digests.AsSpan(index * Width, Width));
        Interlocked.Increment(ref _reused);
        return candidate;
    }
}
