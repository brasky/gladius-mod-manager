using Gladius.Formats.Bec;

namespace Gladius.Formats.Textures;

/// <summary>
/// Cuts the carved "GLADIUS" wordmark out of the title-screen background. The title screen is six
/// DXT1 tiles, <c>gametitlescreen_01.tga</c> to <c>_06.tga</c>, laid out 3 over 3 as a 640x480 picture,
/// and the wordmark is painted into it without an alpha channel. Its letters are warm gold and the
/// mist behind them is grey-blue, so red minus blue makes a clean matte.
/// </summary>
public static class TitleWordmark
{
    // Two identical copies of the tile set ship in gladius.bec; their paths are unknown, so look up the
    // hashes and confirm by texture name.
    private static readonly uint[][] TileSets =
    [
        [0x75c071af, 0x32600b7f, 0x0f0022cf, 0x23ee001c, 0x1e8e29ac, 0x592e537c],
        [0xeb0e8f6c, 0xacaef5bc, 0x91cedc0c, 0xbd20fedf, 0x8040d76f, 0xc7e0adbf],
    ];

    /// <summary>The wordmark as straight RGBA, or null when the tiles are missing or unexpected.</summary>
    public static (int Width, int Height, byte[] Rgba)? Extract(BecArchive archive)
    {
        foreach (var set in TileSets)
        {
            var tiles = new List<PttpTexture>();
            for (int i = 0; i < set.Length; i++)
            {
                if (!archive.TryGetEntry(set[i], out var entry)) break;
                var data = archive.Read(entry);
                if (!PttpBundle.IsBundle(data)) break;
                var tile = PttpBundle.Read(data).FirstOrDefault(t =>
                    t.Name.Equals($"gametitlescreen_0{i + 1}.tga", StringComparison.OrdinalIgnoreCase));
                if (tile == null) break;
                tiles.Add(tile);
            }
            if (tiles.Count == set.Length && Compose(tiles) is { } picture) return Cut(picture);
        }
        return null;
    }

    private static (int Width, int Height, byte[] Rgba)? Compose(List<PttpTexture> tiles)
    {
        int width = tiles[0].Width + tiles[1].Width + tiles[2].Width;
        int top = tiles[0].Height;
        int height = top + tiles[3].Height;
        if (tiles[3].Width + tiles[4].Width + tiles[5].Width != width) return null;
        if (tiles.Take(3).Any(t => t.Height != top) || tiles.Skip(3).Any(t => t.Height != tiles[3].Height)) return null;
        var rgba = new byte[width * height * 4];
        int x = 0, y = 0;
        for (int i = 0; i < tiles.Count; i++)
        {
            if (i == 3) { x = 0; y = top; }
            var tile = tiles[i];
            for (int row = 0; row < tile.Height; row++)
                Buffer.BlockCopy(tile.Rgba, row * tile.Width * 4, rgba, ((y + row) * width + x) * 4, tile.Width * 4);
            x += tile.Width;
        }
        return (width, height, rgba);
    }

    /// <summary>Mattes the warm letters in the band above the characters and crops to them.</summary>
    public static (int Width, int Height, byte[] Rgba)? Cut((int Width, int Height, byte[] Rgba) picture)
    {
        var (width, height, source) = picture;
        double scale = width / 640.0;
        int bandTop = (int)(40 * scale), bandBottom = Math.Min(height, (int)(160 * scale));
        var alpha = new byte[width * (bandBottom - bandTop)];
        for (int y = bandTop; y < bandBottom; y++)
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                int warmth = source[o] - source[o + 2];
                alpha[(y - bandTop) * width + x] = (byte)Math.Clamp((warmth - 18) * 255 / 45, 0, 255);
            }

        // Bounds of the rows and columns with solid letter pixels; stray warm specks don't count.
        int minX = width, maxX = -1, minY = int.MaxValue, maxY = -1;
        int rows = bandBottom - bandTop;
        for (int y = 0; y < rows; y++)
        {
            int solid = 0;
            for (int x = 0; x < width; x++) if (alpha[y * width + x] > 128) solid++;
            if (solid < 3) continue;
            minY = Math.Min(minY, y);
            maxY = y;
        }
        for (int x = 0; x < width; x++)
        {
            int solid = 0;
            for (int y = 0; y < rows; y++) if (alpha[y * width + x] > 128) solid++;
            if (solid < 3) continue;
            minX = Math.Min(minX, x);
            maxX = x;
        }
        if (maxX < 0 || maxY < 0) return null;
        minX = Math.Max(0, minX - 2);
        maxX = Math.Min(width - 1, maxX + 2);
        minY = Math.Max(0, minY - 2);
        maxY = Math.Min(rows - 1, maxY + 2);
        int w = maxX - minX + 1, h = maxY - minY + 1;
        var result = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int from = ((bandTop + minY + y) * width + minX + x) * 4, to = (y * w + x) * 4;
                result[to] = source[from];
                result[to + 1] = source[from + 1];
                result[to + 2] = source[from + 2];
                result[to + 3] = alpha[(minY + y) * width + minX + x];
            }
        return (w, h, result);
    }
}
