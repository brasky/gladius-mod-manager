using System.Buffers.Binary;
using System.Text;
using Gladius.Formats.Bec;
using Gladius.Formats.Containers;

namespace Gladius.Formats.Tests;

/// <summary>Read-only probe for the Xbox PC edition. No extracted assets or emulator required.</summary>
public sealed class LocalMenuAssetTests
{
    [RealDiscFact]
    public void Title_menu_resources_can_be_read_directly_from_the_package()
    {
        using var package = GodPackage.Open(RealDiscFactAttribute.Package!);
        Assert.Equal(0x4C410008u, package.TitleId);
        var fs = new Xdvdfs(package);
        using var stream = fs.OpenFile(fs.Find("gladius.bec")!);
        using var archive = BecArchive.Open(stream, ownsStream: false);

        byte[] Read(uint hash)
        {
            Assert.True(archive.TryGetEntry(hash, out var e), $"Missing BEC entry {hash:x8}");
            return archive.Read(e);
        }

        string menu = Encoding.Latin1.GetString(Read(BecHash.Compute("data/menu/main.mnu")));
        foreach (var key in new[] { "NewGame", "LoadGame", "Options" })
            Assert.Contains($"\"{key}\"", menu);
        Assert.NotEmpty(Read(BecHash.Compute("data/config/ui.txt")));
        var fonts = Read(BecHash.Compute("data/font/font.ptx"));
        Assert.True(fonts.AsSpan().StartsWith("PTTP"u8));

        // The texture bundle path is unknown. Look up each tile by name, regardless of tile order or scale.
        var bundle = Read(0xcd3033c7);
        Assert.True(bundle.AsSpan().StartsWith("PTTP"u8));
        var names = Chunk(bundle, "NMPT"u8);
        var headers = Chunk(bundle, "PFHD"u8);
        var pixels = Chunk(bundle, "PTDT"u8);
        int count = BinaryPrimitives.ReadInt32LittleEndian(headers[12..]);
        Assert.InRange(count, 6, (headers.Length - 16) / 32);
        var tiles = Enumerable.Range(1, 6).Select(i => $"main{i}.tga").ToHashSet();
        for (int i = 0; i < count; i++)
        {
            var record = headers.Slice(16 + 32 * i, 32);
            int name = BinaryPrimitives.ReadInt32LittleEndian(record[20..]);
            var suffix = names[(16 + name)..];
            string filename = Encoding.Latin1.GetString(suffix[..suffix.IndexOf((byte)0)]);
            if (!tiles.Remove(filename)) continue;
            int width = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
            int height = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(record[16..]);
            Assert.Equal(0x4100, BinaryPrimitives.ReadUInt16LittleEndian(record));
            Assert.True(width > 0 && height > 0);
            long topLevelBytes = ((width + 3) / 4) * ((height + 3) / 4) * 8L;
            Assert.True(offset >= 0 && offset + topLevelBytes <= pixels.Length - 16, filename);
        }
        Assert.Empty(tiles);
    }

    [RealDiscFact]
    public void Title_wordmark_is_cut_from_the_title_screen()
    {
        using var package = GodPackage.Open(RealDiscFactAttribute.Package!);
        var fs = new Xdvdfs(package);
        using var stream = fs.OpenFile(fs.Find("gladius.bec")!);
        using var archive = BecArchive.Open(stream, ownsStream: false);
        var art = Gladius.Formats.Textures.TitleWordmark.Extract(archive);
        Assert.NotNull(art);
        // About 480x90 on the original 640x480 screen: wide, short, and mostly transparent around the letters.
        Assert.InRange(art.Value.Width / (double)art.Value.Height, 4, 7);
        Assert.Equal(0, art.Value.Rgba[3]);
    }

    static ReadOnlySpan<byte> Chunk(ReadOnlySpan<byte> data, ReadOnlySpan<byte> tag)
    {
        while (data.Length >= 16)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
            if (length < 16 || length > data.Length) break;
            if (data[..4].SequenceEqual(tag)) return data[..length];
            data = data[length..];
        }
        throw new InvalidDataException($"Missing texture chunk {Encoding.ASCII.GetString(tag)}.");
    }
}
