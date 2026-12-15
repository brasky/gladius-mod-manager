using System.Buffers.Binary;
using System.Text;

namespace Gladius.Formats.Textures;

/// <summary>One texture of a <c>PTTP</c> bundle, decoded to straight (unpremultiplied) RGBA, top row first.</summary>
public sealed record PttpTexture(string Name, int Format, int Width, int Height, byte[] Rgba);

/// <summary>
/// Reads <c>PTTP</c> texture bundles (<c>.ptx</c>). The bundle is a run of chunks, each a 4-byte tag and a
/// little-endian u32 length that includes its 16-byte header. <c>NMPT</c> holds the NUL-terminated .tga
/// names; <c>PFHD</c> holds a u32 count at +12, then one 32-byte record per texture:
/// <list type="bullet">
/// <item>+0 u16 format: <c>0x4100</c> DXT1, <c>0x4300</c> DXT5</item>
/// <item>+8 u16 width, +10 u16 height, +12 u32 top-level byte count</item>
/// <item>+16 i32 pixel offset, relative to the start of this record</item>
/// <item>+20 i32 name offset into the <c>NMPT</c> payload</item>
/// </list>
/// Only the top mip level is decoded. Xbox DXT data is block-linear, so no unswizzle is needed.
/// </summary>
public static class PttpBundle
{
    public const int Dxt1 = 0x4100;
    public const int Dxt5 = 0x4300;

    public static bool IsBundle(ReadOnlySpan<byte> data) => data.Length >= 16 && data.StartsWith("PTTP"u8);

    /// <summary>Decodes the textures in a supported format; others are skipped.</summary>
    public static List<PttpTexture> Read(byte[] data)
    {
        if (!IsBundle(data)) throw new InvalidDataException("Not a PTTP texture bundle.");
        var (namesAt, namesLength) = Find(data, "NMPT"u8);
        var (headersAt, headersLength) = Find(data, "PFHD"u8);
        var headers = data.AsSpan(headersAt, headersLength);
        int count = BinaryPrimitives.ReadInt32LittleEndian(headers[12..]);
        if (count < 0 || 16 + 32L * count > headersLength) throw new InvalidDataException("Bad PTTP texture count.");
        var names = data.AsSpan(namesAt + 16, namesLength - 16);
        var result = new List<PttpTexture>(count);
        for (int i = 0; i < count; i++)
        {
            int recordAt = headersAt + 16 + 32 * i;
            var record = data.AsSpan(recordAt, 32);
            int format = BinaryPrimitives.ReadUInt16LittleEndian(record);
            int width = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
            int height = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            int pixels = recordAt + BinaryPrimitives.ReadInt32LittleEndian(record[16..]);
            int nameAt = BinaryPrimitives.ReadInt32LittleEndian(record[20..]);
            if (nameAt < 0 || nameAt >= names.Length) throw new InvalidDataException("Bad PTTP texture name.");
            var rest = names[nameAt..];
            int end = rest.IndexOf((byte)0);
            string name = Encoding.Latin1.GetString(end < 0 ? rest : rest[..end]);
            if (format is not (Dxt1 or Dxt5) || width == 0 || height == 0) continue;
            long size = (long)((width + 3) / 4) * ((height + 3) / 4) * (format == Dxt5 ? 16 : 8);
            if (pixels < 0 || pixels + size > data.Length) throw new InvalidDataException($"{name}: pixel data out of range.");
            result.Add(new(name, format, width, height, Decode(data.AsSpan(pixels, (int)size), format, width, height)));
        }
        return result;
    }

    private static (int At, int Length) Find(byte[] data, ReadOnlySpan<byte> tag)
    {
        int at = 0;
        while (at + 16 <= data.Length)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 4));
            if (length < 16 || length > data.Length - at) break;
            if (data.AsSpan(at, 4).SequenceEqual(tag)) return (at, length);
            at += length;
        }
        throw new InvalidDataException($"Missing texture chunk {Encoding.ASCII.GetString(tag)}.");
    }

    public static byte[] Decode(ReadOnlySpan<byte> blocks, int format, int width, int height)
    {
        bool dxt5 = format == Dxt5;
        int stride = dxt5 ? 16 : 8;
        var rgba = new byte[width * height * 4];
        Span<byte> alpha = stackalloc byte[16];
        Span<uint> colors = stackalloc uint[4];
        int p = 0;
        for (int by = 0; by < (height + 3) / 4; by++)
            for (int bx = 0; bx < (width + 3) / 4; bx++, p += stride)
            {
                var block = blocks.Slice(p, stride);
                if (dxt5) Alpha(block, alpha); else alpha.Fill(255);
                var color = dxt5 ? block[8..] : block;
                Palette(color, opaqueOnly: dxt5, colors);
                uint indices = BinaryPrimitives.ReadUInt32LittleEndian(color[4..]);
                for (int k = 0; k < 16; k++)
                {
                    int x = bx * 4 + (k & 3), y = by * 4 + (k >> 2);
                    if (x >= width || y >= height) continue;
                    uint c = colors[(int)(indices >> (2 * k)) & 3];
                    int o = (y * width + x) * 4;
                    rgba[o] = (byte)c;
                    rgba[o + 1] = (byte)(c >> 8);
                    rgba[o + 2] = (byte)(c >> 16);
                    rgba[o + 3] = dxt5 ? alpha[k] : (byte)(c >> 24);
                }
            }
        return rgba;
    }

    private static void Palette(ReadOnlySpan<byte> block, bool opaqueOnly, Span<uint> colors)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block), c1 = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]);
        static (int R, int G, int B) Expand(ushort v) =>
            (((v >> 11) & 31) * 255 / 31, ((v >> 5) & 63) * 255 / 63, (v & 31) * 255 / 31);
        static uint Pack(int r, int g, int b, int a = 255) => (uint)(r | g << 8 | b << 16 | a << 24);
        var (r0, g0, b0) = Expand(c0);
        var (r1, g1, b1) = Expand(c1);
        colors[0] = Pack(r0, g0, b0);
        colors[1] = Pack(r1, g1, b1);
        if (opaqueOnly || c0 > c1)
        {
            colors[2] = Pack((2 * r0 + r1) / 3, (2 * g0 + g1) / 3, (2 * b0 + b1) / 3);
            colors[3] = Pack((r0 + 2 * r1) / 3, (g0 + 2 * g1) / 3, (b0 + 2 * b1) / 3);
        }
        else
        {
            colors[2] = Pack((r0 + r1) / 2, (g0 + g1) / 2, (b0 + b1) / 2);
            colors[3] = 0;
        }
    }

    private static void Alpha(ReadOnlySpan<byte> block, Span<byte> alpha)
    {
        int a0 = block[0], a1 = block[1];
        Span<int> table = stackalloc int[8];
        table[0] = a0;
        table[1] = a1;
        if (a0 > a1) for (int i = 1; i < 7; i++) table[i + 1] = ((7 - i) * a0 + i * a1) / 7;
        else
        {
            for (int i = 1; i < 5; i++) table[i + 1] = ((5 - i) * a0 + i * a1) / 5;
            table[6] = 0;
            table[7] = 255;
        }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)block[2 + i] << (8 * i);
        for (int k = 0; k < 16; k++) alpha[k] = (byte)table[(int)(bits >> (3 * k)) & 7];
    }
}
