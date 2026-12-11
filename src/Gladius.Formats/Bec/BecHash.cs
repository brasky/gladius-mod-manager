using System.Text;

namespace Gladius.Formats.Bec;

/// <summary>
/// File-name hash used by the BEC archive, recovered from default.xbe (lookup at VA 0x001FA680,
/// hash at VA 0x002251A0).
/// </summary>
/// <remarks>
/// The game normalizes the path (ASCII A-Z lowercased; any run of '/' or '\' becomes one '/')
/// and then runs a reflected CRC-32 (poly 0xEDB88320) with initial value 0 and no final XOR.
/// Note that this is NOT the standard CRC-32 (which uses init/xorout 0xFFFFFFFF), so
/// System.IO.Hashing.Crc32 cannot be used directly.
/// Paths are relative to the archive root, e.g. "data/config/skills.tok".
/// </remarks>
public static class BecHash
{
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(string path) => ComputeNormalized(Normalize(path));

    public static uint ComputeNormalized(string normalized)
    {
        uint crc = 0;
        foreach (char c in normalized)
        {
            crc = Table[(crc ^ (byte)c) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    public static string Normalize(string path)
    {
        var sb = new StringBuilder(path.Length);
        bool lastWasSeparator = false;
        foreach (char ch in path)
        {
            if (ch is '/' or '\\')
            {
                if (!lastWasSeparator) sb.Append('/');
                lastWasSeparator = true;
                continue;
            }
            lastWasSeparator = false;
            sb.Append(ch is >= 'A' and <= 'Z' ? (char)(ch + 0x20) : ch);
        }
        return sb.ToString();
    }

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// <summary>Loads a newline-separated list of known archive paths into a hash-to-path map.</summary>
    public static Dictionary<uint, string> LoadKnownPaths(string file)
    {
        var map = new Dictionary<uint, string>();
        foreach (var raw in File.ReadLines(file, Encoding.Latin1))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            map.TryAdd(Compute(line), Normalize(line));
        }
        return map;
    }
}
