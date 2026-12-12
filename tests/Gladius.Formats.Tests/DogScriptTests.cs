using System.Buffers.Binary;
using System.Text;
using Gladius.Build;
using Gladius.Formats.Scripts;

namespace Gladius.Formats.Tests;

public class DogScriptTests
{
    // A minimal compiled script: chunk table NSTR, CODE, FILE (absent), INFO (absent).
    // Strings "aa" (offset 0) and "bbb" (offset 3). Code pushes "bbb", runs 0x11, pushes "aa", then 0x00.
    private static byte[] Sample()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write("SGOD"u8); w.Write((ushort)0x86); w.Write((ushort)1);
        void Entry(string tag, int offset) { w.Write(Encoding.ASCII.GetBytes(new string(tag.Reverse().ToArray()))); w.Write(offset); }
        Entry("NSTR", 40); Entry("CODE", 60); Entry("FILE", -1); Entry("INFO", -1);
        w.Write("RTSN"u8); w.Write(7); w.Write(2); w.Write("aa\0bbb\0"u8); w.Write((byte)0);   // padded to 60
        w.Write("EDOC"u8); w.Write(12);
        w.Write([0x2C, 3, 0, 0, 0, 0x11, 0x2C, 0, 0, 0, 0, 0x00]);
        return ms.ToArray();
    }

    [Fact]
    public void Reads_chunk_table_and_string_constants()
    {
        var data = Sample();
        Assert.True(DogScript.IsScript(data));
        Assert.Equal(["NSTR", "CODE", "FILE", "INFO"], DogScript.ReadChunkTable(data).Select(c => c.Tag));
        Assert.Equal([(0, "aa"), (3, "bbb")], DogScript.ReadStringConstants(data));
    }

    [Fact]
    public void Replacing_a_string_appends_it_and_repoints_only_its_pushes()
    {
        var output = DogScript.ReplaceStringConstant(Sample(), "bbb", "hello world", out int refs);
        Assert.Equal(1, refs);
        Assert.Equal([(0, "aa"), (3, "bbb"), (7, "hello world")], DogScript.ReadStringConstants(output));

        var chunks = DogScript.ReadChunkTable(output);
        var code = chunks.Single(c => c.Tag == "CODE");
        Assert.Equal(72, code.Offset);                       // 40 + 12 + 19 bytes of strings, aligned to 4
        Assert.Equal(-1, chunks.Single(c => c.Tag == "FILE").Offset);
        Assert.Equal("RTSN"u8.ToArray(), output[40..44]);
        Assert.Equal("EDOC"u8.ToArray(), output[72..76]);
        Assert.Equal(12, BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(76)));
        Assert.Equal(new byte[] { 0x2C, 7, 0, 0, 0, 0x11, 0x2C, 0, 0, 0, 0, 0x00 }, output[80..92]);
        Assert.Equal(92, output.Length);
    }

    [Fact]
    public void Missing_or_unreferenced_strings_are_errors()
    {
        Assert.Throws<InvalidDataException>(() => DogScript.ReplaceStringConstant(Sample(), "nope", "x", out _));
        var data = Sample();
        data[68] = 0x2D; // the "bbb" push is no longer a push
        Assert.Throws<InvalidDataException>(() => DogScript.ReplaceStringConstant(data, "bbb", "x", out _));
        Assert.Throws<InvalidDataException>(() => DogScript.ReadChunkTable("NOPE1234"u8));
    }

    [Fact]
    public void Script_string_patch_applies_through_the_mod_builder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gmm-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "patches"));
            File.WriteAllText(Path.Combine(dir, "mod.toml"), "id = \"s\"\nname = \"s\"\nversion = \"1.0.0\"\n");
            File.WriteAllText(Path.Combine(dir, "patches", "p.toml"),
                "[[script_string]]\nfile = \"data/script/bin/x.scb\"\nfind = \"bbb\"\nwith = \"ccc;ddd\"\n");
            var mod = Mod.Load(dir);
            var result = ModBuilder.Apply([mod], p => p == "data/script/bin/x.scb" ? Sample() : null);
            Assert.Contains((7, "ccc;ddd"), DogScript.ReadStringConstants(result["data/script/bin/x.scb"]));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
