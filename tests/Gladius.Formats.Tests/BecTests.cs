using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;

namespace Gladius.Formats.Tests;

public class BecHashTests
{
    // Values taken from the shipping Xbox gladius.bec table.
    [Theory]
    [InlineData("data/config/skills.tok", 0x521b1014u)]
    [InlineData("data/config/classdefs.tok", 0x18434e0fu)]
    [InlineData("data/config/gametweaks.tok", 0x1a91fcffu)]
    [InlineData("data/config/world.tok", 0x09ea8d41u)]
    public void Matches_shipping_table(string path, uint expected) =>
        Assert.Equal(expected, BecHash.Compute(path));

    [Theory]
    [InlineData(@"DATA\Config\Skills.TOK")]
    [InlineData(@"data//config\\skills.tok")]
    [InlineData(@"data\config/skills.tok")]
    public void Normalization_matches_engine(string variant) =>
        Assert.Equal(BecHash.Compute("data/config/skills.tok"), BecHash.Compute(variant));

    [Fact]
    public void Only_ascii_letters_are_lowercased() =>
        Assert.Equal("data/Été.tok", BecHash.Normalize("DATA\\ÉTé.TOK"));
}

public class BecArchiveTests
{
    private static byte[] BuildArchive(params (string Path, byte[] Data, bool Compress, byte Flags)[] files)
    {
        const int align = 0x800;
        var sorted = files.Select(f => (Hash: BecHash.Compute(f.Path), f.Data, f.Compress, f.Flags))
            .OrderBy(f => f.Hash).ToArray();
        var ms = new MemoryStream();
        var header = new byte[0x10 + sorted.Length * 16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, BecArchive.MagicValue);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), align);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)sorted.Length);
        ms.Write(header);
        for (int i = 0; i < sorted.Length; i++)
        {
            ms.Position = (ms.Length + align - 1) / align * align;
            uint offset = (uint)ms.Position;
            byte[] payload = sorted[i].Data;
            uint stored = 0;
            if (sorted[i].Compress)
            {
                var c = new MemoryStream();
                using (var z = new ZLibStream(c, CompressionLevel.Optimal, leaveOpen: true)) z.Write(payload);
                payload = c.ToArray();
                stored = (uint)payload.Length;
            }
            ms.Write(payload);
            var e = header.AsSpan(0x10 + i * 16, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(e, sorted[i].Hash);
            BinaryPrimitives.WriteUInt32LittleEndian(e[4..], offset);
            BinaryPrimitives.WriteUInt32LittleEndian(e[8..], stored | (uint)sorted[i].Flags << 24);
            BinaryPrimitives.WriteUInt32LittleEndian(e[12..], (uint)sorted[i].Data.Length);
        }
        ms.Position = 0;
        ms.Write(header);
        return ms.ToArray();
    }

    [Fact]
    public void Reads_compressed_raw_and_empty_entries()
    {
        var tok = Encoding.ASCII.GetBytes("SKILLNAME: \"Test\"\r\n" + new string('x', 5000));
        var raw = Encoding.ASCII.GetBytes("TINTING: 0\r\nEND:\r\n");
        var bytes = BuildArchive(
            ("data/config/skills.tok", tok, true, 0x02),
            ("data/levels/raw.tint", raw, false, 0),
            ("data/empty.txt", [], false, 0));

        using var bec = BecArchive.Open(new MemoryStream(bytes), ownsStream: true);
        Assert.Equal(3, bec.Entries.Count);
        Assert.True(bec.Entries.Select(e => e.Hash).SequenceEqual(bec.Entries.Select(e => e.Hash).Order()));

        Assert.True(bec.TryGetEntry(@"DATA\CONFIG\SKILLS.TOK", out var e1));
        Assert.True(e1.IsCompressed);
        Assert.Equal(0x02, e1.Flags);
        Assert.Equal(tok, bec.Read(e1));

        Assert.True(bec.TryGetEntry("data/levels/raw.tint", out var e2));
        Assert.False(e2.IsCompressed);
        Assert.Equal(raw, bec.Read(e2));

        Assert.True(bec.TryGetEntry("data/empty.txt", out var e3));
        Assert.Empty(bec.Read(e3));

        Assert.False(bec.TryGetEntry("data/missing.tok", out _));
    }

    private static void ApplyReplacement(byte[] archive, BecReplacement r)
    {
        r.Payload.CopyTo(archive, r.PayloadOffset);
        r.TableRecord.CopyTo(archive, r.TableOffset);
    }

    [Fact]
    public void Replaces_entries_in_place()
    {
        var tok = Encoding.ASCII.GetBytes("COLOR Default   190 190 190\n" + new string('x', 3000));
        var raw = Encoding.ASCII.GetBytes("TINTING: 0\r\nEND:\r\n");
        var bytes = BuildArchive(
            ("data/config/ui.txt", tok, true, 0x02),
            ("data/levels/raw.tint", raw, false, 0));
        var newTok = Encoding.ASCII.GetBytes("COLOR Default    60 255  60\n" + new string('x', 3100));
        var newRaw = Encoding.ASCII.GetBytes("TINTING: 1\r\nEND:\r\n");

        using (var bec = BecArchive.Open(new MemoryStream(bytes)))
        {
            bec.TryGetEntry("data/config/ui.txt", out var e1);
            bec.TryGetEntry("data/levels/raw.tint", out var e2);
            ApplyReplacement(bytes, bec.PlanReplace(e1, newTok));
            ApplyReplacement(bytes, bec.PlanReplace(e2, newRaw));
        }

        using var after = BecArchive.Open(new MemoryStream(bytes));
        Assert.True(after.TryGetEntry("data/config/ui.txt", out var n1));
        Assert.True(n1.IsCompressed);
        Assert.Equal(0x02, n1.Flags);
        Assert.Equal(newTok, after.Read(n1));
        Assert.True(after.TryGetEntry("data/levels/raw.tint", out var n2));
        Assert.False(n2.IsCompressed);
        Assert.Equal(newRaw, after.Read(n2));
    }

    [Fact]
    public void Refuses_payload_that_does_not_fit()
    {
        var bytes = BuildArchive(("a.txt", [1, 2, 3], false, 0), ("b.txt", [4], false, 0));
        using var bec = BecArchive.Open(new MemoryStream(bytes));
        var first = bec.Entries.MinBy(e => e.Offset);
        Assert.Throws<NotSupportedException>(() => bec.PlanReplace(first, new byte[0x801]));
    }

    [Fact]
    public void Appending_replacements_leaves_every_other_payload_in_place()
    {
        var shared = new byte[] { 9, 9, 9 };
        var stock = BuildArchive(("a.txt", [1, 2, 3], false, 2), ("b.txt", new byte[5000], true, 0), ("c.txt", shared, true, 0));
        // Make c.txt share b.txt's payload, as duplicates do in the shipped archive.
        using (var original = BecArchive.Open(new MemoryStream(stock)))
        {
            original.TryGetEntry("b.txt", out var b);
            int c = original.Entries.ToList().FindIndex(e => e.Hash == BecHash.Compute("c.txt"));
            BinaryPrimitives.WriteUInt32LittleEndian(stock.AsSpan(0x10 + c * 16 + 4), b.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(stock.AsSpan(0x10 + c * 16 + 8), b.StoredSize);
            BinaryPrimitives.WriteUInt32LittleEndian(stock.AsSpan(0x10 + c * 16 + 12), b.Size);
        }
        using var archive = BecArchive.Open(new MemoryStream(stock));
        var bigger = new byte[0x3000];
        new Random(1).NextBytes(bigger);
        using var output = new MemoryStream();
        archive.WriteAppended(output, new Dictionary<uint, byte[]>
        {
            [BecHash.Compute("b.txt")] = bigger,
            [BecHash.Compute("a.txt")] = [7],
        });

        var bytes = output.ToArray();
        Assert.Equal(0, bytes.Length % archive.Alignment);
        int payloads = (int)archive.Entries.Min(e => e.Offset);
        Assert.Equal(stock[payloads..], bytes[payloads..stock.Length]); // old payload bytes are untouched
        using var rebuilt = BecArchive.Open(new MemoryStream(bytes));
        Assert.True(rebuilt.TryGetEntry("a.txt", out var a));
        Assert.Equal(new byte[] { 7 }, rebuilt.Read(a));
        Assert.Equal(2, a.Flags);
        Assert.False(a.IsCompressed);
        Assert.True(rebuilt.TryGetEntry("b.txt", out var b2));
        Assert.True(b2.IsCompressed);
        Assert.True(b2.Offset >= stock.Length);
        Assert.Equal(bigger, rebuilt.Read(b2));
        Assert.True(rebuilt.TryGetEntry("c.txt", out var c2));
        archive.TryGetEntry("c.txt", out var c1);
        Assert.Equal(c1, c2);                                    // the entry that shared b's payload is untouched
        Assert.Equal(new byte[5000], rebuilt.Read(c2));
        Assert.Equal(b2.StoredSize, rebuilt.HeaderUnknown & 0x00FFFFFF); // largest stored size, as Repack keeps it
        Assert.All(rebuilt.Entries, e => Assert.Equal(0u, e.Offset % rebuilt.Alignment));
    }

    [Fact]
    public void Appending_rejects_entries_not_in_the_archive()
    {
        using var archive = BecArchive.Open(new MemoryStream(BuildArchive(("a.txt", [1], false, 0))));
        Assert.Throws<InvalidDataException>(() =>
            archive.WriteAppended(new MemoryStream(), new Dictionary<uint, byte[]> { [BecHash.Compute("zzz")] = [1] }));
    }

    [Fact]
    public void Repack_moves_large_entries_and_preserves_other_data()
    {
        var stock = BuildArchive(("a.txt", [1, 2, 3], false, 2), ("b.txt", [4], true, 0));
        using var archive = BecArchive.Open(new MemoryStream(stock));
        using var output = new MemoryStream();
        var replacement = new byte[0x1001];
        var changes = new Dictionary<uint, byte[]> { [BecHash.Compute("a.txt")] = replacement };

        Assert.Throws<NotSupportedException>(() => archive.Repack(output, changes, stock.Length));
        archive.Repack(output, changes, 0x4000);

        using var rebuilt = BecArchive.Open(output);
        Assert.True(rebuilt.TryGetEntry("a.txt", out var first));
        Assert.Equal(2, first.Flags);
        Assert.Equal(replacement, rebuilt.Read(first));
        Assert.True(rebuilt.TryGetEntry("b.txt", out var second));
        Assert.Equal(new byte[] { 4 }, rebuilt.Read(second));
        Assert.All(rebuilt.Entries, entry => Assert.Equal(0u, entry.Offset % rebuilt.Alignment));
    }

    [Fact]
    public void Rejects_wrong_magic() =>
        Assert.Throws<InvalidDataException>(() => BecArchive.Open(new MemoryStream(new byte[64])));
}

public class GodLayoutTests
{
    [Theory]
    [InlineData(0L, 0, 0x2000L)]                        // master + first sub-hash block
    [InlineData(0xCBL, 0, 0x2000L + 0xCB * 0x1000L)]     // last block of group 0
    [InlineData(0xCCL, 0, 0x2000L + 0xCD000L)]           // group 1 skips one more hash block
    [InlineData(GodPackage.DataBlocksPerFile, 1, 0x2000L)]
    public void Maps_logical_blocks_to_data_files(long block, int file, long physical) =>
        Assert.Equal((file, physical), GodPackage.BlockToPhysical(block));

    [Fact]
    public void Data_file_size_matches_layout() =>
        Assert.Equal(170_459_136L, 0x1000 + GodPackage.GroupsPerFile * (0x1000L + GodPackage.DataBlocksPerGroup * 0x1000L));
}
