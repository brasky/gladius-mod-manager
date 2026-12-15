using System.Text;
using System.Text.RegularExpressions;
using Gladius.Formats.Scripts;
using Tomlyn;
using Tomlyn.Model;

namespace Gladius.Build;

public sealed record ModManifest(string Id, string Name, string Version, string? Game, string? Description);

public abstract record Patch(string File, string Source);

/// <summary><c>[[replace]]</c>: find-and-replace text; <c>find</c> must occur exactly once.</summary>
public sealed record ReplacePatch(string File, string Find, string With, string Source) : Patch(File, Source);

/// <summary><c>[[set]]</c>: change the value of a <c>KEY: value</c> line; the key must occur exactly once.</summary>
public sealed record SetPatch(string File, string Key, string Value, string Source) : Patch(File, Source);

/// <summary><c>[[script_string]]</c>: in a compiled script (<c>.scb</c>), make every instruction that
/// uses the string constant <c>find</c> use <c>with</c> instead (dialogue, console commands, names).
/// <c>find</c> must be one of the script's string constants, exactly.</summary>
public sealed record ScriptStringPatch(string File, string Find, string With, string Source) : Patch(File, Source);

/// <summary><c>[[xbe_patch]]</c>: overwrite raw bytes of the game executable (<c>default.xbe</c>), by
/// file offset (<c>off</c>) or Xbox virtual address (<c>va</c>). Native code/data edit. The target must
/// be inside a section's data, never the header (which holds the RSA signature), so the signature stays
/// valid; the install applies these only when the emulator digest check is bypassed. <c>expect</c>, if
/// given, is the original bytes and is verified before writing.</summary>
public sealed record XbePatch(long? FileOffset, uint? VirtualAddress, byte[] Bytes, byte[]? Expect, string Source);

/// <summary><c>[[emu_patch]]</c>: replace bytes in the official emulator's translated game code
/// (<c>xefu_*.dll</c> beside the package), the code that actually runs. <c>find</c> is a signature that
/// must occur exactly once; <c>with</c> is the same length. See docs/patch-reference.md.</summary>
public sealed record EmuPatch(byte[] Find, byte[] With, string Source);

/// <summary>A mod folder: <c>mod.toml</c>, optional <c>files/</c> and <c>patches/*.toml</c>
/// (see docs/modding-guide.md). Other parts of the format are not supported yet.</summary>
public sealed class Mod
{
    public IReadOnlyList<ModSetting> Settings { get; private init; } = [];

    public required string Directory { get; init; }
    public string? Category { get; private init; }
    public string? Changelog { get; private init; }
    public bool HasThumbnail { get; private init; }
    public string? Authors { get; private init; }
    public required ModManifest Manifest { get; init; }
    /// <summary>Archive path → file on disk, from <c>files/</c>.</summary>
    public required IReadOnlyDictionary<string, string> Files { get; init; }
    public required IReadOnlyList<Patch> Patches { get; init; }
    /// <summary><c>[[xbe_patch]]</c> edits to the game executable.</summary>
    public IReadOnlyList<XbePatch> XbePatches { get; init; } = [];
    /// <summary><c>[[emu_patch]]</c> edits to the emulator's translated game code.</summary>
    public IReadOnlyList<EmuPatch> EmuPatches { get; init; } = [];
    /// <summary>Whether installing this mod changes the emulator, not just the game package.</summary>
    public bool ModifiesEmulator => XbePatches.Count > 0 || EmuPatches.Count > 0;

    public static Mod Load(string directory) => Load(directory, null);

    public static Mod Load(string directory, IReadOnlyDictionary<string, string>? overrides)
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

        var settings = ModSetting.Read(m, overrides, manifestPath);
        var patches = new List<Patch>();
        var xbePatches = new List<XbePatch>();
        var emuPatches = new List<EmuPatch>();
        var patchDir = Path.Combine(directory, "patches");
        if (System.IO.Directory.Exists(patchDir))
            foreach (var p in System.IO.Directory.EnumerateFiles(patchDir, "*.toml").Order(StringComparer.Ordinal))
            {
                patches.AddRange(LoadPatches(p).Select(patch => ModSetting.Expand(patch, settings)));
                xbePatches.AddRange(LoadXbePatches(p));
                emuPatches.AddRange(LoadEmuPatches(p));
            }

        string? authors = m.TryGetValue("authors", out var names) && names is TomlArray list
            ? string.Join(", ", list.OfType<string>()) : null;
        return new Mod { Category = m.TryGetValue("category", out var category) ? category as string : null,
            Changelog = m.TryGetValue("changelog", out var changelog) ? changelog as string : null,
            HasThumbnail = File.Exists(Path.Combine(directory, "thumbnail.png")), Settings = settings, Directory = directory, Manifest = manifest, Authors = authors,
            Files = files, Patches = patches, XbePatches = xbePatches, EmuPatches = emuPatches };
    }

    private static IEnumerable<Patch> LoadPatches(string path)
    {
        var t = Parse(path);
        foreach (var key in t.Keys)
        {
            if (key is not ("replace" or "set" or "script_string" or "xbe_patch" or "emu_patch"))
                throw new NotSupportedException($"{path}: [[{key}]] patches are not supported yet.");
        }
        if (t.TryGetValue("replace", out var r))
            foreach (var p in (TomlTableArray)r)
                yield return new ReplacePatch(Str(p, "file", path), Str(p, "find", path), Str(p, "with", path), path);
        if (t.TryGetValue("set", out var s))
            foreach (var p in (TomlTableArray)s)
                yield return new SetPatch(Str(p, "file", path), Str(p, "key", path), Str(p, "value", path), path);
        if (t.TryGetValue("script_string", out var ss))
            foreach (var p in (TomlTableArray)ss)
                yield return new ScriptStringPatch(Str(p, "file", path), Str(p, "find", path), Str(p, "with", path), path);
    }

    private static IEnumerable<XbePatch> LoadXbePatches(string path)
    {
        var t = Parse(path);
        if (!t.TryGetValue("xbe_patch", out var x)) yield break;
        foreach (var p in (TomlTableArray)x)
        {
            bool hasOff = p.TryGetValue("off", out var offV);
            bool hasVa = p.TryGetValue("va", out var vaV);
            if (hasOff == hasVa) throw new InvalidDataException($"{path}: each [[xbe_patch]] needs exactly one of 'off' or 'va'.");
            long? off = hasOff ? ParseNumber(offV, "off", path) : null;
            uint? va = hasVa ? (uint)ParseNumber(vaV, "va", path) : null;
            byte[] bytes = ParseBytes(Str(p, "bytes", path), "bytes", path);
            byte[]? expect = p.TryGetValue("expect", out var e) && e is string es ? ParseBytes(es, "expect", path) : null;
            if (expect != null && expect.Length != bytes.Length)
                throw new InvalidDataException($"{path}: [[xbe_patch]] 'expect' ({expect.Length}) and 'bytes' ({bytes.Length}) must be the same length.");
            yield return new XbePatch(off, va, bytes, expect, path);
        }
    }

    private static IEnumerable<EmuPatch> LoadEmuPatches(string path)
    {
        var t = Parse(path);
        if (!t.TryGetValue("emu_patch", out var x)) yield break;
        foreach (var p in (TomlTableArray)x)
        {
            byte[] find = ParseBytes(Str(p, "find", path), "find", path);
            byte[] with = ParseBytes(Str(p, "with", path), "with", path);
            if (find.Length != with.Length)
                throw new InvalidDataException($"{path}: [[emu_patch]] 'find' ({find.Length}) and 'with' ({with.Length}) must be the same length.");
            if (find.Length < 16)
                throw new InvalidDataException($"{path}: [[emu_patch]] 'find' needs at least 16 bytes so it identifies one place.");
            if (find.AsSpan().SequenceEqual(with))
                throw new InvalidDataException($"{path}: [[emu_patch]] 'find' and 'with' are identical.");
            yield return new EmuPatch(find, with, path);
        }
    }

    private static long ParseNumber(object? v, string key, string path)
    {
        string s = v as string ?? throw new InvalidDataException($"{path}: '{key}' must be a string like \"0x1234\".");
        s = s.Trim();
        var style = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? System.Globalization.NumberStyles.HexNumber : System.Globalization.NumberStyles.Integer;
        if (style == System.Globalization.NumberStyles.HexNumber) s = s[2..];
        if (!long.TryParse(s, style, System.Globalization.CultureInfo.InvariantCulture, out long n))
            throw new InvalidDataException($"{path}: '{key}' is not a number: \"{v}\".");
        return n;
    }

    /// <summary>Parses <c>hex:&lt;bytes&gt;</c> (spaces allowed) or <c>str:&lt;text&gt;</c> (Latin-1).</summary>
    public static byte[] ParseBytes(string value, string key, string path)
    {
        if (value.StartsWith("str:", StringComparison.Ordinal)) return Encoding.Latin1.GetBytes(value[4..]);
        if (value.StartsWith("hex:", StringComparison.Ordinal))
        {
            try { return Convert.FromHexString(value[4..].Replace(" ", "").Replace("\t", "")); }
            catch (FormatException) { throw new InvalidDataException($"{path}: '{key}' has invalid hex."); }
        }
        throw new InvalidDataException($"{path}: '{key}' must start with 'hex:' or 'str:'.");
    }

    private static TomlTable Parse(string path)
    {
        try { return TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path))!; }
        catch (TomlException ex) { throw new InvalidDataException($"{path}: {ex.Message}"); }
    }

    internal static string Str(TomlTable t, string key, string path) =>
        t.TryGetValue(key, out var v) && v is string s ? s
            : throw new InvalidDataException($"{path}: missing string '{key}'.");
}

public static class ModBuilder
{
    // Game text files are 8-bit; Latin-1 maps every byte to one char and back unchanged.
    private static readonly Encoding Text = Encoding.Latin1;

    /// <summary>Applies mods in order to the original files and returns the archive files that changed.</summary>
    /// <remarks>Later mods win. Each mod's patches apply to the result of the mods before it, so mods
    /// that change different parts of a file combine. When a later mod overrides an earlier mod's change
    /// (a whole-file replacement, or a <c>[[set]]</c> of the same key), a message is added to
    /// <paramref name="conflicts"/>. A <c>[[replace]]</c> whose text an earlier mod already changed
    /// fails with an error, because it no longer finds its text.</remarks>
    /// <param name="readOriginal">Returns an archive file's original contents, or null when it does not exist.</param>
    /// <param name="conflicts">Receives one message per override between different mods.</param>
    public static Dictionary<string, byte[]> Apply(IEnumerable<Mod> mods, Func<string, byte[]?> readOriginal,
                                                   ICollection<string>? conflicts = null)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var touchedBy = new Dictionary<string, List<string>>(StringComparer.Ordinal); // file -> mod ids, in order
        var keySetBy = new Dictionary<(string File, string Key), string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] Current(string file) =>
            result.TryGetValue(file, out var b) ? b
                : readOriginal(file) ?? throw new InvalidDataException($"'{file}' is not in the game archive.");
        void Touch(string file, string id)
        {
            if (!touchedBy.TryGetValue(file, out var ids)) touchedBy[file] = ids = [];
            if (!ids.Contains(id)) ids.Add(id);
        }

        foreach (var mod in mods)
        {
            string id = mod.Manifest.Id;
            if (!seen.Add(id)) throw new InvalidDataException($"Mod '{id}' is in the list twice.");
            foreach (var (rawFile, disk) in mod.Files)
            {
                string file = NormalizePath(rawFile);
                _ = Current(file); // must replace an existing file for now
                if (touchedBy.TryGetValue(file, out var earlier) && earlier.Any(e => e != id))
                {
                    conflicts?.Add($"{file}: {id} replaces the whole file, discarding changes from " +
                                   string.Join(", ", earlier.Where(e => e != id)) + ".");
                    earlier.Clear();
                }
                foreach (var k in keySetBy.Keys.Where(k => k.File == file).ToList()) keySetBy.Remove(k);
                result[file] = File.ReadAllBytes(disk);
                Touch(file, id);
            }
            foreach (var patch in mod.Patches)
            {
                string file = NormalizePath(patch.File);
                if (patch is SetPatch s)
                {
                    var key = (file, s.Key.ToUpperInvariant());
                    if (keySetBy.TryGetValue(key, out var previous) && previous != id)
                        conflicts?.Add($"{file}: {id} sets {s.Key}, overriding {previous}.");
                    keySetBy[key] = id;
                }
                result[file] = patch is ScriptStringPatch sp
                    ? ApplyScriptString(sp, Current(file))
                    : Text.GetBytes(ApplyPatch(patch, Text.GetString(Current(file))));
                Touch(file, id);
            }
        }
        // The engine reads some of these files from its preload packs, not the loose copies.
        BuildPakSync.Apply(result, readOriginal);
        return result;
    }

    /// <summary>Archive path in the form the engine hashes: ASCII letters lowercased, '\' and runs of
    /// separators turned into a single '/', no leading separator.</summary>
    public static string NormalizePath(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (char ch in path.Trim())
        {
            if (ch is '/' or '\\')
            {
                if (sb.Length > 0 && sb[^1] != '/') sb.Append('/');
                continue;
            }
            sb.Append(ch is >= 'A' and <= 'Z' ? (char)(ch + 0x20) : ch);
        }
        return sb.ToString();
    }

    public static byte[] ApplyScriptString(ScriptStringPatch patch, byte[] script)
    {
        try { return DogScript.ReplaceStringConstant(script, patch.Find, patch.With, out _); }
        catch (InvalidDataException ex) { throw new InvalidDataException($"{patch.Source}: {patch.File}: {ex.Message}", ex); }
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
