using System.Text;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace Gladius.Build;

public sealed record ModManifest(string Id, string Name, string Version, string? Game, string? Description);

public abstract record Patch(string File, string Source);

/// <summary><c>[[replace]]</c>: find-and-replace text; <c>find</c> must occur exactly once.</summary>
public sealed record ReplacePatch(string File, string Find, string With, string Source) : Patch(File, Source);

/// <summary><c>[[set]]</c>: change the value of a <c>KEY: value</c> line; the key must occur exactly once.</summary>
public sealed record SetPatch(string File, string Key, string Value, string Source) : Patch(File, Source);

/// <summary>A mod folder: <c>mod.toml</c>, optional <c>files/</c> and <c>patches/*.toml</c>
/// (see docs/modding-guide.md). Other parts of the format are not supported yet.</summary>
public sealed class Mod
{
    public required string Directory { get; init; }
    public required ModManifest Manifest { get; init; }
    /// <summary>Archive path → file on disk, from <c>files/</c>.</summary>
    public required IReadOnlyDictionary<string, string> Files { get; init; }
    public required IReadOnlyList<Patch> Patches { get; init; }

    public static Mod Load(string directory)
    {
        var manifestPath = Path.Combine(directory, "mod.toml");
        if (!File.Exists(manifestPath)) throw new InvalidDataException($"{directory}: mod.toml not found.");
        var m = Parse(manifestPath);
        var manifest = new ModManifest(
            Str(m, "id", manifestPath), Str(m, "name", manifestPath), Str(m, "version", manifestPath),
            m.TryGetValue("game", out var g) ? g as string : null,
            m.TryGetValue("description", out var d) ? d as string : null);

        foreach (var unsupported in new[] { "scripts", "code", "textures" })
            if (System.IO.Directory.Exists(Path.Combine(directory, unsupported)))
                throw new NotSupportedException($"{manifest.Id}: '{unsupported}/' is not supported yet.");

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var filesDir = Path.Combine(directory, "files");
        if (System.IO.Directory.Exists(filesDir))
            foreach (var f in System.IO.Directory.EnumerateFiles(filesDir, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(filesDir, f).Replace('\\', '/')] = f;

        var patches = new List<Patch>();
        var patchDir = Path.Combine(directory, "patches");
        if (System.IO.Directory.Exists(patchDir))
            foreach (var p in System.IO.Directory.EnumerateFiles(patchDir, "*.toml").Order(StringComparer.Ordinal))
                patches.AddRange(LoadPatches(p));

        return new Mod { Directory = directory, Manifest = manifest, Files = files, Patches = patches };
    }

    private static IEnumerable<Patch> LoadPatches(string path)
    {
        var t = Parse(path);
        foreach (var key in t.Keys)
        {
            if (key is not ("replace" or "set"))
                throw new NotSupportedException($"{path}: [[{key}]] patches are not supported yet.");
        }
        if (t.TryGetValue("replace", out var r))
            foreach (var p in (TomlTableArray)r)
                yield return new ReplacePatch(Str(p, "file", path), Str(p, "find", path), Str(p, "with", path), path);
        if (t.TryGetValue("set", out var s))
            foreach (var p in (TomlTableArray)s)
                yield return new SetPatch(Str(p, "file", path), Str(p, "key", path), Str(p, "value", path), path);
    }

    private static TomlTable Parse(string path)
    {
        try { return TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path))!; }
        catch (TomlException ex) { throw new InvalidDataException($"{path}: {ex.Message}"); }
    }

    private static string Str(TomlTable t, string key, string path) =>
        t.TryGetValue(key, out var v) && v is string s ? s
            : throw new InvalidDataException($"{path}: missing string '{key}'.");
}

public static class ModBuilder
{
    // Game text files are 8-bit; Latin-1 maps every byte to one char and back unchanged.
    private static readonly Encoding Text = Encoding.Latin1;

    /// <summary>Applies mods in order to the original files and returns the archive files that changed.</summary>
    /// <param name="readOriginal">Returns an archive file's original contents, or null when it does not exist.</param>
    public static Dictionary<string, byte[]> Apply(IEnumerable<Mod> mods, Func<string, byte[]?> readOriginal)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[] Current(string file) =>
            result.TryGetValue(file, out var b) ? b
                : readOriginal(file) ?? throw new InvalidDataException($"'{file}' is not in the game archive.");

        foreach (var mod in mods)
        {
            foreach (var (file, disk) in mod.Files)
            {
                _ = Current(file); // must replace an existing file for now
                result[file] = File.ReadAllBytes(disk);
            }
            foreach (var patch in mod.Patches)
                result[patch.File] = Text.GetBytes(ApplyPatch(patch, Text.GetString(Current(patch.File))));
        }
        return result;
    }

    public static string ApplyPatch(Patch patch, string text)
    {
        switch (patch)
        {
            case ReplacePatch r:
            {
                int count = Regex.Matches(text, Regex.Escape(r.Find)).Count;
                if (count != 1)
                    throw new InvalidDataException($"{r.Source}: [[replace]] text for {r.File} found {count} times (expected once): \"{r.Find}\"");
                return text.Replace(r.Find, r.With, StringComparison.Ordinal);
            }
            case SetPatch s:
            {
                var re = new Regex($@"^([ \t]*{Regex.Escape(s.Key)}:[ \t]*)([^\r\n]*?)([ \t]*(?://[^\r\n]*)?)(?=\r?$)",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var matches = re.Matches(text);
                if (matches.Count != 1)
                    throw new InvalidDataException($"{s.Source}: [[set]] key {s.Key} found {matches.Count} times in {s.File} (expected once).");
                var m = matches[0];
                return string.Concat(text.AsSpan(0, m.Groups[2].Index), s.Value, text.AsSpan(m.Groups[2].Index + m.Groups[2].Length));
            }
            default:
                throw new NotSupportedException(patch.GetType().Name);
        }
    }
}
