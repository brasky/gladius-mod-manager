using System.Text.Json;

namespace Gladius.Build;

/// <summary>
/// Applies and undoes <c>[[emu_patch]]</c> edits to the official emulator's translated game code
/// (<c>xefu_*.dll</c>). That image, not default.xbe, is what runs, so it is the only place a code
/// change takes effect (docs/research/platform-and-formats.md, Test N).
/// </summary>
/// <remarks>
/// Every patch is a same-length find/replace whose <c>find</c> and <c>with</c> each occur at most once
/// across the modules, so the state of a site can be read from the bytes alone: <c>with</c> present
/// means applied, <c>find</c> present means not. The patches in force are recorded in a state file so
/// uninstall and restore can undo them after the mod folder is gone. An Xbox-app update or repair
/// replaces the modules; the next install re-applies, or reports that the signature no longer matches.
/// </remarks>
public static class EmuCodePatch
{
    public const string StateName = "emu-code.json";

    private sealed record Entry(string Find, string With);

    /// <summary>Brings the modules in line with <paramref name="wanted"/>: undoes recorded patches that
    /// are no longer wanted, applies the rest, and records the result. Nothing is written if a wanted
    /// patch can't be placed.</summary>
    public static void Sync(IReadOnlyList<string> modules, string stateFile, IEnumerable<(string Id, EmuPatch Patch)> wanted)
    {
        var want = wanted.GroupBy(w => (Hex(w.Patch.Find), Hex(w.Patch.With))).Select(g => g.First()).ToList();
        var recorded = Load(stateFile);
        var drop = recorded.Where(r => !want.Any(w => Hex(w.Patch.Find) == r.Find && Hex(w.Patch.With) == r.With)).ToList();
        if (want.Count == 0 && drop.Count == 0) return;

        var images = modules.ToDictionary(m => m, File.ReadAllBytes);
        var writes = new List<(string Module, int Offset, byte[] Bytes)>();
        foreach (var (id, patch) in want)
        {
            if (Locate(images, patch.With) != null)
            {
                if (Locate(images, patch.Find) != null) throw Ambiguous(id, patch);
                continue; // already applied
            }
            var site = Locate(images, patch.Find) ?? throw new InvalidDataException(
                $"{id}: [[emu_patch]] from {Path.GetFileName(patch.Source)} doesn't match this emulator version. " +
                "An Xbox app update may have changed Gladius; the mod needs an update.");
            if (writes.Any(w => w.Module == site.Module && w.Offset < site.Offset + patch.With.Length && site.Offset < w.Offset + w.Bytes.Length))
                throw new InvalidDataException($"{id}: [[emu_patch]] overlaps another mod's emulator patch.");
            writes.Add((site.Module, site.Offset, patch.With));
        }
        foreach (var r in drop)
        {
            byte[] find = FromHex(r.Find), with = FromHex(r.With);
            if (Locate(images, with) is { } site) writes.Add((site.Module, site.Offset, find));
            // Otherwise the module was replaced or repaired, which already undid it.
        }

        // Record everything that may be applied before writing, so an interruption can still be undone.
        Save(stateFile, recorded.Concat(want.Select(w => new Entry(Hex(w.Patch.Find), Hex(w.Patch.With)))).Distinct());
        foreach (var group in writes.GroupBy(w => w.Module))
        {
            using var fs = new FileStream(group.Key, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            foreach (var (_, offset, bytes) in group)
            {
                fs.Position = offset;
                fs.Write(bytes);
            }
        }
        Save(stateFile, want.Select(w => new Entry(Hex(w.Patch.Find), Hex(w.Patch.With))));
        if (writes.Count > 0)
            Console.WriteLine($"Emulator code: {want.Count} patch(es) in force, {writes.Count} site(s) written.");
    }

    private sealed record Site(string Module, int Offset);

    /// <summary>The one place <paramref name="pattern"/> occurs, or null if nowhere. Throws if it occurs more than once.</summary>
    private static Site? Locate(Dictionary<string, byte[]> images, byte[] pattern)
    {
        Site? found = null;
        foreach (var (module, bytes) in images)
        {
            int at = bytes.AsSpan().IndexOf(pattern);
            if (at < 0) continue;
            if (found != null || bytes.AsSpan(at + 1).IndexOf(pattern) >= 0)
                throw new InvalidDataException($"An [[emu_patch]] signature occurs more than once ({Hex(pattern)[..32]}...); refusing to guess.");
            found = new Site(module, at);
        }
        return found;
    }

    private static InvalidDataException Ambiguous(string id, EmuPatch patch) =>
        new($"{id}: [[emu_patch]] from {Path.GetFileName(patch.Source)} finds both its original and patched bytes; refusing to guess.");

    private static List<Entry> Load(string stateFile) =>
        File.Exists(stateFile) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(stateFile)) ?? [] : [];

    private static void Save(string stateFile, IEnumerable<Entry> entries)
    {
        var list = entries.ToList();
        if (list.Count == 0)
        {
            File.Delete(stateFile);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(stateFile))!);
        File.WriteAllText(stateFile, JsonSerializer.Serialize(list));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes);
    private static byte[] FromHex(string hex) => Convert.FromHexString(hex);
}
