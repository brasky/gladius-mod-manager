using System.Buffers.Binary;
using System.Text;
using Gladius.Formats.Textures;

namespace Gladius.Formats.Tests;

public sealed class PttpTests
{
    // Builds PTTP, NMPT, PFHD and PTDT chunks the way the game lays them out; each pixel offset is
    // relative to its own PFHD record.
    private static byte[] Bundle(params (string Name, int Format, int Width, int Height, byte[] Blocks)[] textures)
    {
        static byte[] Chunk(string tag, byte[] payload, int extra = 0)
        {
            var chunk = new byte[16 + payload.Length];
            Encoding.ASCII.GetBytes(tag).CopyTo(chunk, 0);
            BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), chunk.Length);
            BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(12), extra);
            payload.CopyTo(chunk, 16);
            return chunk;
        }
        var names = new MemoryStream();
        var nameOffsets = textures.Select(t =>
        {
            int at = (int)names.Length;
            names.Write(Encoding.Latin1.GetBytes(t.Name + "\0"));
            return at;
        }).ToArray();
        var header = Chunk("PTTP", []);
        var nmpt = Chunk("NMPT", names.ToArray());
        int pfhdAt = header.Length + nmpt.Length;
        int ptdtPayloadAt = pfhdAt + 16 + 32 * textures.Length + 16;
        var records = new byte[32 * textures.Length];
        int pixelAt = ptdtPayloadAt;
        for (int i = 0; i < textures.Length; i++)
        {
            var r = records.AsSpan(32 * i);
            BinaryPrimitives.WriteUInt16LittleEndian(r, (ushort)textures[i].Format);
            BinaryPrimitives.WriteUInt16LittleEndian(r[8..], (ushort)textures[i].Width);
            BinaryPrimitives.WriteUInt16LittleEndian(r[10..], (ushort)textures[i].Height);
            BinaryPrimitives.WriteInt32LittleEndian(r[12..], textures[i].Blocks.Length);
            BinaryPrimitives.WriteInt32LittleEndian(r[16..], pixelAt - (pfhdAt + 16 + 32 * i));
            BinaryPrimitives.WriteInt32LittleEndian(r[20..], nameOffsets[i]);
            pixelAt += textures[i].Blocks.Length;
        }
        var pfhd = Chunk("PFHD", records, textures.Length);
        var ptdt = Chunk("PTDT", textures.SelectMany(t => t.Blocks).ToArray());
        return [.. header, .. nmpt, .. pfhd, .. ptdt];
    }

    [Fact]
    public void Decodes_dxt1_and_dxt5_at_their_record_offsets()
    {
        // DXT1: c0 = pure red, c1 = pure blue, every texel index 1 (blue).
        byte[] dxt1 = [0x00, 0xF8, 0x1F, 0x00, 0x55, 0x55, 0x55, 0x55];
        // DXT5: alpha0 = 255, alpha1 = 0, texel 0 index 1 (alpha 0), rest index 0; colour all index 0 (white).
        byte[] dxt5 = [0xFF, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        var textures = PttpBundle.Read(Bundle(("blue.tga", PttpBundle.Dxt1, 4, 4, dxt1), ("fade.tga", PttpBundle.Dxt5, 4, 4, dxt5)));

        Assert.Equal(["blue.tga", "fade.tga"], textures.Select(t => t.Name));
        Assert.All(Enumerable.Range(0, 16), i => Assert.Equal<byte>([0, 0, 255, 255], textures[0].Rgba[(i * 4)..(i * 4 + 4)]));
        Assert.Equal<byte>([255, 255, 255, 0], textures[1].Rgba[..4]);
        Assert.Equal<byte>([255, 255, 255, 255], textures[1].Rgba[4..8]);
    }

    [Fact]
    public void Dxt1_punch_through_is_transparent()
    {
        // c0 <= c1 selects the three-colour mode, where index 3 is transparent black.
        byte[] block = [0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        var rgba = PttpBundle.Decode(block, PttpBundle.Dxt1, 4, 4);
        Assert.All(Enumerable.Range(0, 16), i => Assert.Equal(0, rgba[i * 4 + 3]));
    }

    [Fact]
    public void Wordmark_cut_keeps_warm_letters_and_drops_grey_mist()
    {
        const int width = 640, height = 480;
        var picture = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            picture[i * 4] = 110; picture[i * 4 + 1] = 120; picture[i * 4 + 2] = 130; picture[i * 4 + 3] = 255;
        }
        // A gold block where the wordmark sits, and a warm face lower down that must stay outside the cut.
        void Fill(int x0, int y0, int x1, int y1)
        {
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int o = (y * width + x) * 4;
                    picture[o] = 230; picture[o + 1] = 150; picture[o + 2] = 40;
                }
        }
        Fill(100, 70, 500, 140);
        Fill(100, 200, 160, 260);
        var cut = TitleWordmark.Cut((width, height, picture));

        Assert.NotNull(cut);
        Assert.Equal(404, cut.Value.Width);
        Assert.Equal(74, cut.Value.Height);
        Assert.Equal(0, cut.Value.Rgba[3]);
        int centre = (37 * cut.Value.Width + 202) * 4;
        Assert.Equal(255, cut.Value.Rgba[centre + 3]);
    }
}
