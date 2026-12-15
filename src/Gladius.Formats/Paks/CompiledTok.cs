using System.Text;

namespace Gladius.Formats.Paks;

/// <summary>
/// The compiled form of a <c>.tok</c> file that the engine reads in place of the text: a string table
/// (<c>skills_strings.bin</c>), a line table (<c>skills_lines.bin</c>) and a line stream
/// (<c>skills.tok.brf</c>), all inside gamestartup.pak. When the string and line tables are loaded, the
/// tokenizer (default.xbe VA 0x1AD900) first looks up <c>&lt;file&gt;.brf</c> and only opens the text
/// file when that lookup fails.
/// </summary>
/// <remarks>
/// Layouts (checked against the shipped skills tables, and the shipped stream re-encodes byte for byte):
/// <list type="bullet">
/// <item>Strings: one u24 offset per string, then the strings. Each string's last byte has bit 7 set. The
/// first offset divided by 3 gives the count.</item>
/// <item>Lines: one record per line, a u24 offset and a u8 token count, then the token lists. Each token
/// is a string index. The first offset divided by 4 gives the count.</item>
/// <item>Stream: one line index per non-blank, non-comment line of the text, in order.</item>
/// </list>
/// An index below 128 takes one byte. Larger ones take two bytes, <c>0x80 | (v &amp; 0x7F)</c> and
/// <c>v &gt;&gt; 7</c>. Tokens are the line's text split on whitespace and commas, so
/// <c>SKILLRANGE: 1, "Plus"</c> is <c>SKILLRANGE:</c> <c>1</c> <c>"Plus"</c>, and the
/// engine rebuilds each line by joining its tokens with spaces.
/// </remarks>
public sealed class CompiledTok
{
    private const int MaxIndex = 0x7FFF;
    private readonly List<string> _strings;
    private readonly List<int[]> _lines;
    private readonly Dictionary<string, int> _stringIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _lineIndex = new(StringComparer.Ordinal);

    private CompiledTok(List<string> strings, List<int[]> lines)
    {
        _strings = strings;
        _lines = lines;
        for (int i = 0; i < strings.Count; i++) _stringIndex.TryAdd(strings[i], i);
        for (int i = 0; i < lines.Count; i++) _lineIndex.TryAdd(Key(Line(i)), i);
    }

    public int StringCount => _strings.Count;
    public int LineCount => _lines.Count;

    /// <summary>The tokens of line-table entry <paramref name="index"/>.</summary>
    public string[] Line(int index) => Array.ConvertAll(_lines[index], s => _strings[s]);

    public static CompiledTok ReadTables(byte[] strings, byte[] lines)
    {
        var s = new List<string>();
        if (strings.Length > 0)
        {
            int count = U24(strings, 0) / 3;
            for (int i = 0; i < count; i++)
            {
                int at = U24(strings, 3 * i);
                var sb = new StringBuilder();
                while (true)
                {
                    if (at >= strings.Length) throw new InvalidDataException($"String {i} runs past the end of the table.");
                    byte b = strings[at++];
                    sb.Append((char)(b & 0x7F));
                    if (b >= 0x80) break;
                }
                s.Add(sb.ToString());
            }
        }
        var l = new List<int[]>();
        if (lines.Length > 0)
        {
            int count = U24(lines, 0) / 4;
            for (int i = 0; i < count; i++)
            {
                int at = U24(lines, 4 * i);
                var tokens = new int[lines[4 * i + 3]];
                for (int t = 0; t < tokens.Length; t++)
                {
                    tokens[t] = ReadIndex(lines, ref at);
                    if (tokens[t] >= s.Count) throw new InvalidDataException($"Line {i} uses string {tokens[t]}, past the table's {s.Count}.");
                }
                l.Add(tokens);
            }
        }
        return new CompiledTok(s, l);
    }

    /// <summary>Line indices in a <c>.brf</c> stream.</summary>
    public List<int> ReadStream(byte[] brf)
    {
        var result = new List<int>();
        int at = 0;
        while (at < brf.Length)
        {
            int v = ReadIndex(brf, ref at);
            if (v >= _lines.Count) throw new InvalidDataException($"Stream uses line {v}, past the table's {_lines.Count}.");
            result.Add(v);
        }
        return result;
    }

    public static byte[] WriteStream(IEnumerable<int> lineIndices)
    {
        var ms = new MemoryStream();
        foreach (int v in lineIndices) WriteIndex(ms, v);
        return ms.ToArray();
    }

    /// <summary>The line-table index for <paramref name="tokens"/>. A line or string that isn't in the
    /// tables yet is appended, so existing indices never move.</summary>
    public int Intern(string[] tokens)
    {
        if (tokens.Length is 0 or > 255) throw new InvalidDataException($"A compiled line holds 1 to 255 tokens, not {tokens.Length}.");
        string key = Key(tokens);
        if (_lineIndex.TryGetValue(key, out int existing)) return existing;
        var ids = new int[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            string t = tokens[i];
            if (!_stringIndex.TryGetValue(t, out ids[i]))
            {
                if (t.Length == 0 || t.Any(c => c is < (char)1 or > (char)0x7F))
                    throw new InvalidDataException($"Token \"{t}\" can't be compiled. The format stores only ASCII.");
                ids[i] = Add(_strings, _stringIndex, t);
            }
        }
        int index = _lines.Count;
        if (index > MaxIndex) throw new InvalidDataException("The compiled line table is full.");
        _lines.Add(ids);
        _lineIndex[key] = index;
        return index;
    }

    public (byte[] Strings, byte[] Lines) WriteTables()
    {
        var strings = new MemoryStream();
        int at = 3 * _strings.Count;
        foreach (var s in _strings) { WriteU24(strings, at); at += s.Length; }
        foreach (var s in _strings)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            bytes[^1] |= 0x80;
            strings.Write(bytes);
        }

        var body = new MemoryStream();
        var lines = new MemoryStream();
        int bodyAt = 4 * _lines.Count;
        foreach (var line in _lines)
        {
            WriteU24(lines, bodyAt + (int)body.Length);
            lines.WriteByte((byte)line.Length);
            foreach (int s in line) WriteIndex(body, s);
        }
        body.Position = 0;
        body.CopyTo(lines);
        return (strings.ToArray(), lines.ToArray());
    }

    /// <summary>The token lists of a <c>.tok</c> text, one per non-blank line that isn't a <c>//</c> comment.
    /// The tokens of the shipped skills.tok match the compiled stream for every one of its 30,401 lines.</summary>
    public static List<string[]> Tokenize(string text)
    {
        var result = new List<string[]>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;
            var tokens = line.Split([' ', '\t', '\r', '\f', '\v', ','], StringSplitOptions.RemoveEmptyEntries);
            // The shipped text has no trailing comments; drop one a mod adds, as the text parser would.
            int comment = Array.FindIndex(tokens, t => t.StartsWith("//", StringComparison.Ordinal));
            if (comment >= 0) tokens = tokens[..comment];
            if (tokens.Length > 0) result.Add(tokens);
        }
        return result;
    }

    /// <summary>A line's tokens as one string, for comparing lines.</summary>
    public static string Key(string[] tokens) => string.Join('\u0001', tokens);

    private static int Add(List<string> list, Dictionary<string, int> index, string value)
    {
        int i = list.Count;
        if (i > MaxIndex) throw new InvalidDataException("The compiled string table is full.");
        list.Add(value);
        index[value] = i;
        return i;
    }

    private static int ReadIndex(byte[] data, ref int at)
    {
        int v = data[at++];
        if (v < 0x80) return v;
        if (at >= data.Length) throw new InvalidDataException("A two-byte index is cut off.");
        return (v & 0x7F) | (data[at++] << 7);
    }

    private static void WriteIndex(Stream s, int v)
    {
        if (v is < 0 or > MaxIndex) throw new InvalidDataException($"Index {v} is out of range.");
        if (v < 0x80) s.WriteByte((byte)v);
        else { s.WriteByte((byte)(0x80 | (v & 0x7F))); s.WriteByte((byte)(v >> 7)); }
    }

    private static int U24(byte[] d, int at)
    {
        if (at + 3 > d.Length) throw new InvalidDataException("A table offset is cut off.");
        return d[at] | d[at + 1] << 8 | d[at + 2] << 16;
    }

    private static void WriteU24(Stream s, int v)
    {
        if (v is < 0 or > 0xFFFFFF) throw new InvalidDataException("A compiled table is larger than 16 MiB.");
        s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)(v >> 16));
    }
}
