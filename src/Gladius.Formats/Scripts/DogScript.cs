using System.Buffers.Binary;
using System.Text;

namespace Gladius.Formats.Scripts;

/// <summary>
/// Compiled DogScript files (<c>data/script/bin/*.scb</c>, magic <c>SGOD</c>), the engine's bytecode
/// scripts. See docs/research/platform-and-formats.md.
/// </summary>
/// <remarks>
/// Layout (verified on all 1,944 scripts in the archive): <c>"SGOD"</c>, u16 version 0x86, u16 1, then a
/// table of (tag, i32 file offset) pairs ending with <c>INFO</c>. Tags are stored byte-reversed
/// (<c>"RTSN"</c> = NSTR). Offset -1 means the chunk is absent; the loader (default.xbe VA 0x1C6190)
/// finds chunks only through this table. Each chunk starts with its tag and a u32 data size; NSTR and
/// SSTR follow that with a u32 string count, then NUL-terminated Latin-1 strings. Chunks start on
/// 4-byte boundaries.
/// <para>NSTR holds the script's string constants (dialogue, console commands, names). Instruction
/// 0x2C pushes one of them; its u32 operand is the string's byte offset within the NSTR data. Every
/// other instruction encoding is still unknown, so edits here never move existing code or strings.</para>
/// </remarks>
public static class DogScript
{
    public const byte PushStringConstant = 0x2C;
    private static readonly Encoding Text = Encoding.Latin1;

    public sealed record Chunk(string Tag, int Offset, int TableEntry);

    public static bool IsScript(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..4].SequenceEqual("SGOD"u8);

    public static List<Chunk> ReadChunkTable(ReadOnlySpan<byte> data)
    {
        if (!IsScript(data)) throw new InvalidDataException("Not a compiled DogScript (missing SGOD magic).");
        var chunks = new List<Chunk>();
        Span<byte> tag = stackalloc byte[4];
        for (int pos = 8; ; pos += 8)
        {
            if (pos + 8 > data.Length || chunks.Count > 32) throw new InvalidDataException("DogScript chunk table is truncated.");
            data.Slice(pos, 4).CopyTo(tag);
            tag.Reverse();
            var chunk = new Chunk(Text.GetString(tag), BinaryPrimitives.ReadInt32LittleEndian(data[(pos + 4)..]), pos);
            if (chunk.Offset >= data.Length) throw new InvalidDataException($"DogScript chunk {chunk.Tag} lies past the end of the file.");
            chunks.Add(chunk);
            if (chunk.Tag == "INFO") return chunks;
        }
    }

    /// <summary>The string constants (NSTR) with their byte offsets.</summary>
    public static List<(int Offset, string Text)> ReadStringConstants(ReadOnlySpan<byte> data)
    {
        var (dataStart, size, count) = StringTable(data, ReadChunkTable(data));
        var result = new List<(int, string)>(count);
        var raw = data.Slice(dataStart, size);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            int end = raw[p..].IndexOf((byte)0);
            if (end < 0) throw new InvalidDataException("DogScript string table is truncated.");
            result.Add((p, Text.GetString(raw.Slice(p, end))));
            p += end + 1;
        }
        return result;
    }

    /// <summary>
    /// Makes every instruction that pushes the string constant <paramref name="find"/> push
    /// <paramref name="with"/> instead. The new string is appended to the string table, so existing
    /// string offsets and all code stay where they are; chunks after the table move and the chunk
    /// table is updated.
    /// </summary>
    /// <param name="references">How many instructions were repointed.</param>
    public static byte[] ReplaceStringConstant(byte[] data, string find, string with, out int references)
    {
        if (with.Contains('\0')) throw new ArgumentException("Script strings can't contain NUL.", nameof(with));
        var chunks = ReadChunkTable(data);
        var strings = ReadStringConstants(data);
        var matches = strings.Where(s => s.Text == find).ToList();
        if (matches.Count != 1)
            throw new InvalidDataException($"Script string constant \"{find}\" found {matches.Count} times (expected once).");
        int oldOffset = matches[0].Offset;

        var nstr = chunks.Single(c => c.Tag == "NSTR");
        var (dataStart, size, count) = StringTable(data, chunks);
        int oldNext = Align4(dataStart + size);
        if (oldNext != data.Length && !chunks.Any(c => c.Offset == oldNext))
            throw new InvalidDataException("Unexpected DogScript layout: no chunk follows the string table.");

        // Find the push instructions before anything moves.
        var code = chunks.Single(c => c.Tag == "CODE");
        if (code.Offset <= nstr.Offset) throw new InvalidDataException("Unexpected DogScript layout: CODE precedes NSTR.");
        int codeStart = code.Offset + 8;
        int codeSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(code.Offset + 4));
        Span<byte> pattern = stackalloc byte[5];
        pattern[0] = PushStringConstant;
        BinaryPrimitives.WriteInt32LittleEndian(pattern[1..], oldOffset);
        var sites = new List<int>();
        var codeSpan = data.AsSpan(codeStart, codeSize);
        for (int i = codeSpan.IndexOf(pattern); i >= 0; )
        {
            sites.Add(codeStart + i);
            int next = codeSpan[(i + 1)..].IndexOf(pattern);
            i = next < 0 ? -1 : i + 1 + next;
        }
        if (sites.Count == 0)
            throw new InvalidDataException($"No instruction loads the script string \"{find}\".");
        references = sites.Count;

        byte[] added = [.. Text.GetBytes(with), 0];
        int newSize = size + added.Length;
        int newNext = Align4(dataStart + newSize);
        int delta = newNext - oldNext;

        var output = new byte[data.Length + delta];
        data.AsSpan(0, dataStart + size).CopyTo(output);
        added.CopyTo(output, dataStart + size);
        data.AsSpan(oldNext).CopyTo(output.AsSpan(newNext));
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(nstr.Offset + 4), newSize);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(nstr.Offset + 8), count + 1);
        foreach (var c in chunks)
            if (c.Offset > nstr.Offset)
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(c.TableEntry + 4), c.Offset + delta);
        foreach (int site in sites)
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(site + delta + 1), size);
        return output;
    }

    private static (int DataStart, int Size, int Count) StringTable(ReadOnlySpan<byte> data, List<Chunk> chunks)
    {
        var nstr = chunks.SingleOrDefault(c => c.Tag == "NSTR") ?? throw new InvalidDataException("DogScript has no NSTR chunk.");
        if (nstr.Offset < 0 || nstr.Offset + 12 > data.Length || !data.Slice(nstr.Offset, 4).SequenceEqual("RTSN"u8))
            throw new InvalidDataException("DogScript NSTR chunk is damaged.");
        int size = BinaryPrimitives.ReadInt32LittleEndian(data[(nstr.Offset + 4)..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(data[(nstr.Offset + 8)..]);
        if (size < 0 || count < 0 || nstr.Offset + 12 + size > data.Length)
            throw new InvalidDataException("DogScript NSTR chunk is damaged.");
        return (nstr.Offset + 12, size, count);
    }

    private static int Align4(int value) => (value + 3) & ~3;
}
