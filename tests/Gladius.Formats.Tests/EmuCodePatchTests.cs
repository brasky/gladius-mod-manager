using Gladius.Build;

namespace Gladius.Formats.Tests;

public sealed class EmuCodePatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gmm-emu-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Find = Enumerable.Range(0x40, 20).Select(i => (byte)i).ToArray();
    private static readonly byte[] With = Find.Select((b, i) => i == 4 ? (byte)0x20 : b).ToArray();

    public EmuCodePatchTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Module(params byte[][] parts)
    {
        var path = Path.Combine(_root, $"xefu_{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, [.. new byte[100], .. parts.SelectMany(p => p), .. new byte[100]]);
        return path;
    }

    private string State => Path.Combine(_root, "backup", EmuCodePatch.StateName);
    private static (string, EmuPatch) Wanted(byte[] find, byte[] with) => ("mod", new EmuPatch(find, with, "p.toml"));

    [Fact]
    public void Applies_is_idempotent_and_undoes_when_no_longer_wanted()
    {
        var dll = Module(Find);
        var original = File.ReadAllBytes(dll);
        EmuCodePatch.Sync([dll], State, [Wanted(Find, With)]);
        Assert.Equal(100, File.ReadAllBytes(dll).AsSpan().IndexOf(With));
        Assert.True(File.Exists(State));

        EmuCodePatch.Sync([dll], State, [Wanted(Find, With)]);  // already applied
        Assert.Equal(100, File.ReadAllBytes(dll).AsSpan().IndexOf(With));

        EmuCodePatch.Sync([dll], State, []);
        Assert.Equal(original, File.ReadAllBytes(dll));
        Assert.False(File.Exists(State));
    }

    [Fact]
    public void Mismatched_or_repeated_signature_writes_nothing()
    {
        var other = Find.Select(b => (byte)~b).ToArray();
        var dll = Module(other);
        var before = File.ReadAllBytes(dll);
        Assert.Throws<InvalidDataException>(() => EmuCodePatch.Sync([dll], State, [Wanted(Find, With)]));
        Assert.Equal(before, File.ReadAllBytes(dll));
        Assert.False(File.Exists(State));

        var twice = Module(Find, Find);
        Assert.Throws<InvalidDataException>(() => EmuCodePatch.Sync([twice], State, [Wanted(Find, With)]));
        var split = Module(Find);
        var splitBefore = File.ReadAllBytes(split);
        Assert.Throws<InvalidDataException>(() => EmuCodePatch.Sync([split, Module(Find)], State, [Wanted(Find, With)]));
        Assert.Equal(splitBefore, File.ReadAllBytes(split));
    }

    [Fact]
    public void Replaced_module_needs_no_undo()
    {
        var dll = Module(Find);
        EmuCodePatch.Sync([dll], State, [Wanted(Find, With)]);
        File.WriteAllBytes(dll, [.. new byte[100], .. Find, .. new byte[100]]); // an app repair restores it
        EmuCodePatch.Sync([dll], State, []);
        Assert.Equal(100, File.ReadAllBytes(dll).AsSpan().IndexOf(Find));
        Assert.False(File.Exists(State));
    }

    [Fact]
    public void Mod_declares_its_emulator_patch()
    {
        var dir = Path.Combine(_root, "skip-with-a");
        Directory.CreateDirectory(Path.Combine(dir, "patches"));
        File.WriteAllText(Path.Combine(dir, "mod.toml"), """
            id = "skip-with-a"
            name = "Skip With A"
            version = "0.1.0"
            game = "4C410008"
            """);
        File.WriteAllText(Path.Combine(dir, "patches", "skip-with-a.toml"), """
            [[emu_patch]]
            find = "hex:43 C7 04 3E 00 20 00 00  45 8D 76 FC  43 C7 04 3E 04 00 00 00  B9 58 D6 3A 00  43 C7 44 3E FC 71 1D 10 00"
            with = "hex:43 C7 04 3E 20 20 00 00  45 8D 76 FC  43 C7 04 3E 04 00 00 00  B9 58 D6 3A 00  43 C7 44 3E FC 71 1D 10 00"
            """);
        var mod = Mod.Load(dir);
        var patch = Assert.Single(mod.EmuPatches);
        Assert.Equal(patch.Find.Length, patch.With.Length);
        Assert.Equal([0x00, 0x20], patch.Find[4..6]);
        Assert.Equal([0x20, 0x20], patch.With[4..6]);
        Assert.True(mod.ModifiesEmulator);
    }
}
