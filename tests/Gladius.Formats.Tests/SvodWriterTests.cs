using System.Buffers.Binary;
using Gladius.Build;
using Gladius.Formats.Containers;

namespace Gladius.Formats.Tests;

public sealed class SvodWriterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gmm-svod-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>A consistent, zero-filled package: one full data file plus one holding a single group.</summary>
    private string BuildPackage()
    {
        var header = new byte[0xB000];
        "PIRS"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x344), 0x5000);
        header[0x391] = 0x40;                                   // enhanced GDF
        header[0x395] = 1;                                      // start data block
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x39D), 2);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x3A9), 1); // SVOD

        var zeroHash = SvodHashTree.Sha1(new byte[GodPackage.BlockSize]);
        var sub = new byte[GodPackage.BlockSize];
        for (int i = 0; i < GodPackage.DataBlocksPerGroup; i++) zeroHash.CopyTo(sub, i * SvodHashTree.HashSize);
        var subHash = SvodHashTree.Sha1(sub);

        var dataDir = Directory.CreateDirectory(Path.Combine(_dir, "DefaultPackage.data")).FullName;
        long[] lengths = [0x1000 + GodPackage.GroupsPerFile * (0x1000L + GodPackage.DataBlocksPerGroup * 0x1000L),
                          0x1000 + 0x1000 + GodPackage.DataBlocksPerGroup * 0x1000L];
        byte[]? nextMaster = null;
        for (int fi = 1; fi >= 0; fi--)
        {
            int groups = fi == 0 ? GodPackage.GroupsPerFile : 1;
            var master = new byte[GodPackage.BlockSize];
            for (int g = 0; g < groups; g++) subHash.CopyTo(master, g * SvodHashTree.HashSize);
            nextMaster?.CopyTo(master, SvodHashTree.NextMasterEntry);
            using var fs = File.Create(Path.Combine(dataDir, $"Data{fi:D4}"));
            fs.SetLength(lengths[fi]);
            fs.Write(master);
            for (int g = 0; g < groups; g++) { fs.Position = SvodHashTree.SubHashOffset(g); fs.Write(sub); }
            nextMaster = SvodHashTree.Sha1(master);
        }
        nextMaster!.CopyTo(header, SvodHashTree.RootHashOffset);
        SvodHashTree.Sha1(header.AsSpan(SvodHashTree.HeaderHashedStart)).CopyTo(header, SvodHashTree.HeaderContentHashOffset);
        var path = Path.Combine(_dir, "DefaultPackage");
        File.WriteAllBytes(path, header);
        return path;
    }

    [Fact]
    public void Compact_suffix_matches_full_staging_and_preserves_directory_references()
    {
        var path = BuildPackage();
        const int sector = Xdvdfs.SectorSize;
        using (var header = File.OpenWrite(path))
        {
            header.Position = 0x392;
            header.WriteByte(64); // enough logical blocks for the tiny test disc
        }
        using (var writer = GodPackageWriter.Open(path))
        {
            byte[] descriptor = new byte[sector];
            Xdvdfs.Magic.CopyTo(descriptor);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(20), 5);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(24), sector);
            writer.WriteLogical(0, descriptor);
            writer.WriteLogical(2 * sector, [1, 2]);
            writer.WriteLogical(3 * sector, [1, 2]); // de-duplicated prefix
            writer.WriteLogical(5 * sector, XdvdfsDirectory.Encode([
                new("a", 2, 2, 0x80), new("b", 3, 2, 0x80), new("gladius.bec", 6, 1, 0x80),
                new("tail", 7, 3, 0x80)]));
            writer.WriteLogical(7 * sector, [7, 8, 9]);
        }
        using var package = GodPackage.Open(path);
        var disc = new Xdvdfs(package);
        var target = disc.Find("gladius.bec")!;
        var first = new XdvdfsRepack(package, disc, target);
        using var old = new MemoryStream();
        first.Stage(old, new MemoryStream([1]));
        var next = new XdvdfsRepack(package, disc, target, first.Layout);
        Assert.True(next.ReusedLayout);
        using var replacement = new MemoryStream(new byte[sector + 1]);
        using var full = new MemoryStream();
        using var tail = new MemoryStream();
        var root = first.Stage(full, replacement);
        Assert.Equal(root, next.Stage(tail, replacement, out long retained, reusePrefix: true));
        Assert.Equal(sector, retained); // root sector points to a file that moved
        Assert.Equal(full.ToArray(), old.ToArray().Take((int)retained).Concat(tail.ToArray()).ToArray());
        Assert.False(new XdvdfsRepack(package, disc, target, first.Layout with { DirectoryKey = "stale" }).ReusedLayout);
        var bad = first.Layout.Sources.ToArray();
        bad[0] = -1;
        Assert.False(new XdvdfsRepack(package, disc, target, first.Layout with { Sources = bad }).ReusedLayout);
    }

    [Fact]
    public void Incremental_writes_skip_equal_blocks_and_restore_old_bytes_across_file_boundaries()
    {
        string pkg = BuildPackage();
        string data1 = Path.Combine(pkg + ".data", "Data0001");
        string original = Path.Combine(_dir, "original");
        File.Copy(data1, original);
        long boundary = GodPackage.DataBlocksPerFile * GodPackage.BlockSize;
        var scratch = new byte[1 << 20];
        var data = new byte[2 * GodPackage.BlockSize + 5];
        data[0] = 42;
        data[^1] = 23;
        using (var writer = GodPackageWriter.Open(pkg))
        {
            Assert.Equal(5, writer.WriteChanged(boundary - 3, data, scratch));
            Assert.Equal(0, writer.WriteChanged(boundary - 3, data, scratch));
        }
        using (var source = GodPackage.Open(pkg, new Dictionary<string, string> { [data1] = original }))
        {
            var bytes = new byte[data.Length];
            source.ReadLogical(boundary - 3, bytes);
            Assert.Equal(42, bytes[0]);
            Assert.Equal(0, bytes[^1]);
        }
        using (var writer = GodPackageWriter.Open(pkg))
            Assert.Equal(5, writer.WriteChanged(boundary - 3, new byte[data.Length], scratch));
        Assert.Empty(SvodHashTree.Verify(pkg));
    }

    [Fact]
    public void Writes_data_blocks_only()
    {
        var pkg = BuildPackage();
        Assert.Empty(SvodHashTree.Verify(pkg));
        var headerBefore = File.ReadAllBytes(pkg);
        var data0 = Path.Combine(_dir, "DefaultPackage.data", "Data0000");
        byte[] HashBlocks() => [.. ReadBlock(data0, SvodHashTree.MasterOffset), .. ReadBlock(data0, SvodHashTree.SubHashOffset(1))];
        var hashesBefore = HashBlocks();

        long inFile1 = GodPackage.DataBlocksPerFile * GodPackage.BlockSize + 5;
        long spanning = 0x1000 * GodPackage.DataBlocksPerGroup - 3; // crosses a block and a group boundary in Data0000
        using (var w = GodPackageWriter.Open(pkg))
        {
            w.WriteLogical(inFile1, "hello"u8);
            w.WriteLogical(spanning, "boundary"u8);
        }

        using (var reader = GodPackage.Open(pkg))
        {
            var buf = new byte[8];
            reader.ReadLogical(inFile1, buf.AsSpan(0, 5));
            Assert.Equal("hello"u8.ToArray(), buf[..5]);
            reader.ReadLogical(spanning, buf);
            Assert.Equal("boundary"u8.ToArray(), buf);
        }
        Assert.Equal(headerBefore, File.ReadAllBytes(pkg));
        Assert.Equal(hashesBefore, HashBlocks());
        var problems = SvodHashTree.Verify(pkg);
        Assert.Equal(3, problems.Count); // the three written blocks, nothing else
        Assert.All(problems, p => Assert.Contains("hash mismatch", p));
    }

    private static byte[] ReadBlock(string path, long offset)
    {
        using var fs = File.OpenRead(path);
        var b = new byte[GodPackage.BlockSize];
        fs.Position = offset;
        fs.ReadExactly(b);
        return b;
    }

    [Fact]
    public void Detects_unhashed_writes()
    {
        var pkg = BuildPackage();
        using (var fs = new FileStream(Path.Combine(_dir, "DefaultPackage.data", "Data0000"), FileMode.Open))
        {
            fs.Position = GodPackage.BlockToPhysical(10).PhysicalOffset;
            fs.WriteByte(1);
        }
        Assert.Contains(SvodHashTree.Verify(pkg), p => p.Contains("group 0 block 10"));
    }

    [Fact]
    public void Affected_files_are_only_the_written_data_files()
    {
        long file1 = GodPackage.DataBlocksPerFile * GodPackage.BlockSize;
        Assert.Equal([Path.Combine("DefaultPackage.data", "Data0001")],
            GodPackageWriter.AffectedFiles(@"C:\x\DefaultPackage", [(file1, 1)]));
        Assert.Equal([Path.Combine("DefaultPackage.data", "Data0000"), Path.Combine("DefaultPackage.data", "Data0001")],
            GodPackageWriter.AffectedFiles(@"C:\x\DefaultPackage", [(file1 - 2, 4)]));
    }
}

public class PatchTests
{
    [Fact]
    public void Replace_requires_exactly_one_match()
    {
        var p = new ReplacePatch("f", "COLOR Menu\t225", "COLOR Menu\t 60", "test");
        Assert.Equal("a\nCOLOR Menu\t 60 1\n", ModBuilder.ApplyPatch(p, "a\nCOLOR Menu\t225 1\n"));
        Assert.Throws<InvalidDataException>(() => ModBuilder.ApplyPatch(p, "nothing"));
        Assert.Throws<InvalidDataException>(() => ModBuilder.ApplyPatch(p, "COLOR Menu\t225\nCOLOR Menu\t225"));
    }

    [Fact]
    public void Set_changes_only_the_value()
    {
        var p = new SetPatch("f", "MOVEORDERLIMIT", "12", "test");
        Assert.Equal("// x\r\nMOVEORDERLIMIT: 12\t// note\r\nOTHER: 1\r\n",
            ModBuilder.ApplyPatch(p, "// x\r\nMOVEORDERLIMIT: 10\t// note\r\nOTHER: 1\r\n"));
        Assert.Equal("FREEMOVEDIST: \t3\n", ModBuilder.ApplyPatch(new SetPatch("f", "FREEMOVEDIST", "3", "t"), "FREEMOVEDIST: \t2\n"));
    }
}
