using System.Buffers.Binary;
using Gladius.Build;
using Gladius.Formats.Containers;
using Xunit;

namespace Gladius.Formats.Tests;

public sealed class XbePatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gmm-xbe-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    /// <summary>A minimal XBE: base 0x10000, headers end at 0x400, one section ".text" whose raw data
    /// is file [0x400, 0x480) and virtual [0x11000, 0x11080).</summary>
    private static byte[] SyntheticXbe()
    {
        var b = new byte[0x480];
        "XBEH"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x104), 0x10000);  // base
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x108), 0x400);    // size of headers
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x11C), 1);        // section count
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x120), 0x10200);  // section headers addr -> file 0x200
        var h = b.AsSpan(0x200, 0x38);
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x04..], 0x11000);        // virtual addr
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x08..], 0x100);          // virtual size
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x0C..], 0x400);          // raw addr (file offset)
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x10..], 0x80);           // raw size
        BinaryPrimitives.WriteUInt32LittleEndian(h[0x14..], 0x10240);        // name addr -> file 0x240
        ".text\0"u8.CopyTo(b.AsSpan(0x240));
        return b;
    }

    [Fact]
    public void ParsesHeaderAndSection()
    {
        var img = new XbeImage(SyntheticXbe());
        Assert.Equal(0x10000u, img.BaseAddress);
        Assert.Equal(0x400u, img.SizeOfHeaders);
        var s = Assert.Single(img.Sections);
        Assert.Equal(".text", s.Name);
        Assert.Equal(0x11000u, s.VirtualAddress);
        Assert.Equal(0x400u, s.RawAddress);
        Assert.Equal(0x80u, s.RawSize);
    }

    [Fact]
    public void VirtualToFileOffset_MapsInsideSectionOnly()
    {
        var img = new XbeImage(SyntheticXbe());
        Assert.Equal(0x410, img.VirtualToFileOffset(0x11010));
        Assert.Null(img.VirtualToFileOffset(0x10000)); // header, not in a section
        Assert.Null(img.VirtualToFileOffset(0x12000)); // past the section
    }

    [Fact]
    public void SectionForFileRange_RejectsHeaderPaddingAndSpanning()
    {
        var img = new XbeImage(SyntheticXbe());
        Assert.True(img.IsHeaderOffset(0x100));
        Assert.False(img.IsHeaderOffset(0x400));
        Assert.NotNull(img.SectionForFileRange(0x410, 4)); // inside section data
        Assert.Null(img.SectionForFileRange(0x100, 4));    // header
        Assert.Null(img.SectionForFileRange(0x47E, 4));    // spills past raw size (0x400..0x480)
    }

    private string MakeMod(string id, string patchToml)
    {
        var dir = Path.Combine(_root, id);
        Directory.CreateDirectory(Path.Combine(dir, "patches"));
        File.WriteAllText(Path.Combine(dir, "mod.toml"), $"id = \"{id}\"\nname = \"{id}\"\nversion = \"1.0.0\"\n");
        File.WriteAllText(Path.Combine(dir, "patches", "p.toml"), patchToml);
        return dir;
    }

    [Fact]
    public void LoadsXbePatch_OffsetHexBytes()
    {
        var mod = Mod.Load(MakeMod("a", "[[xbe_patch]]\noff = \"0x342434\"\nbytes = \"hex:47 4d 4d\"\n"));
        var p = Assert.Single(mod.XbePatches);
        Assert.Equal(0x342434L, p.FileOffset);
        Assert.Null(p.VirtualAddress);
        Assert.Equal(new byte[] { 0x47, 0x4d, 0x4d }, p.Bytes);
    }

    [Fact]
    public void LoadsXbePatch_VaStringBytesAndExpect()
    {
        var mod = Mod.Load(MakeMod("a",
            "[[xbe_patch]]\nva = \"0x180360a9\"\nbytes = \"str:GMM\"\nexpect = \"hex:414243\"\n"));
        var p = Assert.Single(mod.XbePatches);
        Assert.Equal(0x180360a9u, p.VirtualAddress);
        Assert.Null(p.FileOffset);
        Assert.Equal("GMM"u8.ToArray(), p.Bytes);
        Assert.Equal(new byte[] { 0x41, 0x42, 0x43 }, p.Expect);
    }

    [Fact]
    public void Rejects_BothOffAndVa()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Mod.Load(MakeMod("a", "[[xbe_patch]]\noff = \"0x10\"\nva = \"0x11000\"\nbytes = \"str:x\"\n")));
        Assert.Contains("exactly one of 'off' or 'va'", ex.Message);
    }

    [Fact]
    public void Rejects_ExpectLengthMismatch()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            Mod.Load(MakeMod("a", "[[xbe_patch]]\noff = \"0x10\"\nbytes = \"hex:4141\"\nexpect = \"hex:41\"\n")));
        Assert.Contains("same length", ex.Message);
    }

    [Fact]
    public void Rejects_BytesWithoutPrefix()
    {
        Assert.Throws<InvalidDataException>(() =>
            Mod.Load(MakeMod("a", "[[xbe_patch]]\noff = \"0x10\"\nbytes = \"4141\"\n")));
    }
}
