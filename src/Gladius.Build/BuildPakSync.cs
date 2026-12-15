using System.Text;
using Gladius.Formats.Paks;

namespace Gladius.Build;

/// <summary>
/// Carries mod changes into the engine's preload packs. The engine reads some data/config files from
/// <c>data/buildpaks/gamestartup.pak</c> (and fonts from <c>sysinit.pak</c>), not from their loose
/// archive copies, so a mod that edits only the loose file has no effect in game. Skills are the clearest
/// case: the pak holds them compiled (<c>skills.tok.brf</c>), and the engine never opens
/// <c>data/config/skills.tok</c> while that exists.
/// </summary>
/// <remarks>
/// For each changed archive file, a pak entry with the same file name is updated when it held the same
/// bytes as the original loose file. For a <c>.tok</c> file that a pak holds compiled, the stream and its
/// tables are rebuilt. Lines that no mod changed keep the pak's version, so the seven skills where the
/// shipped loose text differs from the shipped compiled data stay as shipped.
/// </remarks>
public static class BuildPakSync
{
    /// <summary>The packs that hold copies of loose archive files, in load order.</summary>
    public static readonly string[] Paks = ["data/buildpaks/gamestartup.pak", "data/buildpaks/sysinit.pak"];

    private static readonly Encoding Text = Encoding.Latin1;

    /// <summary>Adds the updated paks to <paramref name="changed"/>.</summary>
    /// <param name="readOriginal">Returns an archive file's original contents, or null when it does not exist.</param>
    public static void Apply(Dictionary<string, byte[]> changed, Func<string, byte[]?> readOriginal)
    {
        var loose = changed.Keys.Where(k => !Paks.Contains(k)).ToList();
        if (loose.Count == 0) return;
        foreach (var pakPath in Paks)
        {
            byte[]? basePak = changed.TryGetValue(pakPath, out var p) ? p : readOriginal(pakPath);
            if (basePak == null || !PakArchive.IsPak(basePak)) continue;
            var entries = PakArchive.Read(basePak);
            bool dirty = false;
            foreach (var file in loose)
            {
                string name = file[(file.LastIndexOf('/') + 1)..];
                dirty |= Mirror(entries, name, file, changed[file], readOriginal)
                         | Compile(entries, name, file, changed[file], readOriginal, pakPath);
            }
            if (dirty) changed[pakPath] = PakArchive.Write(entries);
        }
    }

    private static int Find(List<PakEntry> entries, string name) =>
        entries.FindIndex(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool Mirror(List<PakEntry> entries, string name, string file, byte[] data, Func<string, byte[]?> readOriginal)
    {
        int i = Find(entries, name);
        if (i < 0 || entries[i].Data.AsSpan().SequenceEqual(data)) return false;
        // Only a copy that matched the original loose file. A same-named entry with other contents isn't one.
        var original = readOriginal(file);
        if (original == null || !entries[i].Data.AsSpan().SequenceEqual(original)) return false;
        entries[i] = entries[i] with { Data = data };
        return true;
    }

    private static bool Compile(List<PakEntry> entries, string name, string file, byte[] data,
                                Func<string, byte[]?> readOriginal, string pakPath)
    {
        if (!name.EndsWith(".tok", StringComparison.OrdinalIgnoreCase)) return false;
        string stem = name[..^4];
        int brf = Find(entries, name + ".brf"), lines = Find(entries, stem + "_lines.bin"), strings = Find(entries, stem + "_strings.bin");
        if (brf < 0 || lines < 0 || strings < 0) return false;
        try
        {
            var table = CompiledTok.ReadTables(entries[strings].Data, entries[lines].Data);
            var shipped = table.ReadStream(entries[brf].Data);
            var modded = CompiledTok.Tokenize(Text.GetString(data));
            var original = readOriginal(file) is { } o ? CompiledTok.Tokenize(Text.GetString(o)) : null;

            var stream = new List<int>(modded.Count);
            int[]? fromOriginal = original != null && original.Count == shipped.Count
                ? LineDiff.Match(original.Select(CompiledTok.Key).ToArray(), modded.Select(CompiledTok.Key).ToArray())
                : null;
            for (int i = 0; i < modded.Count; i++)
                stream.Add(fromOriginal != null && fromOriginal[i] >= 0 ? shipped[fromOriginal[i]] : table.Intern(modded[i]));
            if (stream.SequenceEqual(shipped)) return false;

            var (s, l) = table.WriteTables();
            entries[brf] = entries[brf] with { Data = CompiledTok.WriteStream(stream) };
            entries[lines] = entries[lines] with { Data = l };
            entries[strings] = entries[strings] with { Data = s };
            return true;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{file}: can't compile it into {pakPath} ({name}.brf): {ex.Message}", ex);
        }
    }
}

/// <summary>Line matching for <see cref="BuildPakSync"/>: a Myers diff over whole lines.</summary>
public static class LineDiff
{
    public const int MaxEdits = 4000;

    /// <summary>For each line of <paramref name="b"/>, the index of the line of <paramref name="a"/> it's
    /// kept from in a shortest edit script, or -1 for an inserted or changed line.</summary>
    public static int[] Match(string[] a, string[] b)
    {
        var map = new int[b.Length];
        Array.Fill(map, -1);
        int pre = 0;
        while (pre < a.Length && pre < b.Length && a[pre] == b[pre]) { map[pre] = pre; pre++; }
        int suf = 0;
        while (suf < a.Length - pre && suf < b.Length - pre && a[^(suf + 1)] == b[^(suf + 1)])
        {
            map[b.Length - 1 - suf] = a.Length - 1 - suf;
            suf++;
        }
        int n = a.Length - pre - suf, m = b.Length - pre - suf;
        if (n == 0 || m == 0) return map;

        // The trace costs O(D²). Past MaxEdits, keep only the common prefix and suffix; every other line
        // then compiles from the mod's text, which is still correct, just without the pak's variants.
        int max = Math.Min(n + m, MaxEdits), off = n + m + 1;
        var v = new int[2 * (n + m) + 3];
        var trace = new List<int[]>(); // trace[d] = v[-d..d] before step d
        int dEnd = -1;
        for (int d = 0; d <= max && dEnd < 0; d++)
        {
            var snap = new int[2 * d + 3];
            Array.Copy(v, off - d - 1, snap, 0, snap.Length);
            trace.Add(snap);
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[off + k - 1] < v[off + k + 1]) ? v[off + k + 1] : v[off + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[pre + x] == b[pre + y]) { x++; y++; }
                v[off + k] = x;
                if (x >= n && y >= m) { dEnd = d; break; }
            }
        }

        if (dEnd < 0) return map;
        int cx = n, cy = m;
        for (int d = dEnd; d > 0; d--)
        {
            var pv = trace[d];
            int V(int k) => pv[k + d + 1];
            int kk = cx - cy;
            int pk = kk == -d || (kk != d && V(kk - 1) < V(kk + 1)) ? kk + 1 : kk - 1;
            int px = V(pk), py = px - pk;
            while (cx > px && cy > py) { cx--; cy--; map[pre + cy] = pre + cx; }
            cx = px; cy = py;
        }
        while (cx > 0 && cy > 0) { cx--; cy--; map[pre + cy] = pre + cx; }
        return map;
    }
}
