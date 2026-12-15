using System.Buffers.Binary;
using System.Text;

namespace Gladius.Formats.Paks;

/// <summary>One file inside a <see cref="PakArchive"/>.</summary>
/// <param name="Tag">The fourth header field. It's the same for every entry of a pak (0x1352F0 in
/// gamestartup.pak) and its meaning is unknown, so it's carried over unchanged.</param>
public sealed record PakEntry(string Name, byte[] Data, uint Tag);

/// <summary>
/// The engine's preload packs (<c>data/buildpaks/*.pak</c>, magic <c>PAK1</c>). Boot code loads
/// <c>gamestartup.pak</c> before items, classes and skills (default.xbe VA 0x6DA85), and the engine
/// uses what it holds in place of the archive's loose copies. Most importantly, the compiled
/// <c>skills.tok.brf</c> it holds takes priority over <c>data/config/skills.tok</c>.
/// </summary>
/// <remarks>
/// Layout (verified by byte-exact round trips of gamestartup.pak, sysinit.pak and fx_files.pak):
/// <c>"PAK1"</c>, u32 entry count, then one 16-byte record per entry (u32 name offset, u32 data
/// offset, u32 size, u32 tag), then the NUL-terminated ASCII names, then the data. Each entry's
/// data, and the end of the file, are aligned to 4 bytes with 0xAF filler.
/// </remarks>
public static class PakArchive
{
    private const byte Filler = 0xAF;

    public static bool IsPak(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[..4].SequenceEqual("PAK1"u8);

    public static List<PakEntry> Read(byte[] pak)
    {
        if (!IsPak(pak)) throw new InvalidDataException("Not a PAK1 file.");
        int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(pak.AsSpan(4)));
        if (count < 0 || 8L + 16L * count > pak.Length) throw new InvalidDataException("PAK1 entry table is truncated.");
        var entries = new List<PakEntry>(count);
        for (int i = 0; i < count; i++)
        {
            var rec = pak.AsSpan(8 + 16 * i, 16);
            uint nameAt = BinaryPrimitives.ReadUInt32LittleEndian(rec);
            uint dataAt = BinaryPrimitives.ReadUInt32LittleEndian(rec[4..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(rec[8..]);
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(rec[12..]);
            if (nameAt >= pak.Length || (ulong)dataAt + size > (ulong)pak.Length)
                throw new InvalidDataException($"PAK1 entry {i} points outside the file.");
            int end = Array.IndexOf(pak, (byte)0, (int)nameAt);
            if (end < 0) throw new InvalidDataException($"PAK1 entry {i} has an unterminated name.");
            string name = Encoding.ASCII.GetString(pak, (int)nameAt, end - (int)nameAt);
            entries.Add(new PakEntry(name, pak.AsSpan((int)dataAt, (int)size).ToArray(), tag));
        }
        return entries;
    }

    public static byte[] Write(IReadOnlyList<PakEntry> entries)
    {
        using var ms = new MemoryStream();
        var u32 = new byte[4];
        void U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(u32, v); ms.Write(u32); }
        void Align() { while (ms.Length % 4 != 0) ms.WriteByte(Filler); }

        ms.Write("PAK1"u8);
        U32((uint)entries.Count);
        ms.Write(new byte[16 * entries.Count]);
        var nameAt = new uint[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            nameAt[i] = (uint)ms.Length;
            ms.Write(Encoding.ASCII.GetBytes(entries[i].Name));
            ms.WriteByte(0);
        }
        var dataAt = new uint[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            Align();
            dataAt[i] = checked((uint)ms.Length);
            ms.Write(entries[i].Data);
        }
        Align();
        for (int i = 0; i < entries.Count; i++)
        {
            ms.Position = 8 + 16 * i;
            U32(nameAt[i]);
            U32(dataAt[i]);
            U32((uint)entries[i].Data.Length);
            U32(entries[i].Tag);
        }
        return ms.ToArray();
    }
}
