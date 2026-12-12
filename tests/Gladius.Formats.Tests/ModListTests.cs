using System.Text;
using Gladius.Build;

namespace Gladius.Formats.Tests;

public sealed class ModListTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gmm-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string MakeMod(string id, string? patches = null, Dictionary<string, string>? files = null)
    {
        var dir = Path.Combine(_root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mod.toml"), $"id = \"{id}\"\nname = \"{id}\"\nversion = \"1.0.0\"\n");
        if (patches != null)
        {
            Directory.CreateDirectory(Path.Combine(dir, "patches"));
            File.WriteAllText(Path.Combine(dir, "patches", "p.toml"), patches);
        }
        foreach (var (path, text) in files ?? [])
        {
            var dst = Path.Combine(dir, "files", path);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.WriteAllText(dst, text);
        }
        return dir;
    }

    private static readonly Dictionary<string, string> Game = new()
    {
        ["data/config/gametweaks.tok"] = "MOVEORDERLIMIT: 10\r\nFREEMOVEDIST: 2\r\n",
        ["data/config/ui.txt"] = "COLOR Default 190\r\nCOLOR Menu 225\r\n",
    };

    private static byte[]? ReadGame(string path) =>
        Game.TryGetValue(path, out var t) ? Encoding.Latin1.GetBytes(t) : null;

    private static string Text(Dictionary<string, byte[]> result, string path) => Encoding.Latin1.GetString(result[path]);

    [Fact]
    public void Mods_editing_different_parts_of_a_file_combine_without_conflicts()
    {
        var a = Mod.Load(MakeMod("a", "[[set]]\nfile = \"data/config/gametweaks.tok\"\nkey = \"MOVEORDERLIMIT\"\nvalue = \"12\"\n"));
        var b = Mod.Load(MakeMod("b", "[[set]]\nfile = \"data/config/gametweaks.tok\"\nkey = \"FREEMOVEDIST\"\nvalue = \"3\"\n"));
        var conflicts = new List<string>();
        var result = ModBuilder.Apply([a, b], ReadGame, conflicts);
        Assert.Equal("MOVEORDERLIMIT: 12\r\nFREEMOVEDIST: 3\r\n", Text(result, "data/config/gametweaks.tok"));
        Assert.Empty(conflicts);
    }

    [Fact]
    public void Setting_the_same_key_twice_reports_a_conflict_and_the_later_mod_wins()
    {
        var a = Mod.Load(MakeMod("a", "[[set]]\nfile = \"data/config/gametweaks.tok\"\nkey = \"MOVEORDERLIMIT\"\nvalue = \"12\"\n"));
        var b = Mod.Load(MakeMod("b", "[[set]]\nfile = \"data/config/gametweaks.tok\"\nkey = \"moveorderlimit\"\nvalue = \"20\"\n"));
        var conflicts = new List<string>();
        var result = ModBuilder.Apply([a, b], ReadGame, conflicts);
        Assert.StartsWith("MOVEORDERLIMIT: 20", Text(result, "data/config/gametweaks.tok"));
        Assert.Equal(["data/config/gametweaks.tok: b sets moveorderlimit, overriding a."], conflicts);
    }

    [Fact]
    public void Whole_file_replacement_after_another_mods_patch_reports_a_conflict()
    {
        var a = Mod.Load(MakeMod("a", "[[replace]]\nfile = \"data/config/ui.txt\"\nfind = \"190\"\nwith = \"60\"\n"));
        var b = Mod.Load(MakeMod("b", files: new() { ["data/config/ui.txt"] = "replaced" }));
        var conflicts = new List<string>();
        var result = ModBuilder.Apply([a, b], ReadGame, conflicts);
        Assert.Equal("replaced", Text(result, "data/config/ui.txt"));
        Assert.Single(conflicts);
        Assert.Contains("b replaces the whole file, discarding changes from a", conflicts[0]);
    }

    [Fact]
    public void Patches_apply_on_top_of_an_earlier_replacement_even_with_different_path_spelling()
    {
        var a = Mod.Load(MakeMod("a", files: new() { ["data/config/ui.txt"] = "COLOR Default 1\r\n" }));
        var b = Mod.Load(MakeMod("b", "[[replace]]\nfile = 'Data\\Config\\UI.txt'\nfind = \"Default 1\"\nwith = \"Default 2\"\n"));
        var conflicts = new List<string>();
        var result = ModBuilder.Apply([a, b], ReadGame, conflicts);
        Assert.Equal("COLOR Default 2\r\n", Text(result, "data/config/ui.txt"));
        Assert.Single(result);
        Assert.Empty(conflicts);
    }

    [Fact]
    public void The_same_mod_twice_is_rejected()
    {
        var a = Mod.Load(MakeMod("a"));
        Assert.Throws<InvalidDataException>(() => ModBuilder.Apply([a, a], ReadGame));
    }

    [Fact]
    public void Profile_keeps_load_order_and_survives_a_round_trip()
    {
        var p = new ModProfile();
        Assert.True(p.Add("a", MakeMod("a")));
        Assert.True(p.Add("b", MakeMod("b")));
        Assert.True(p.Add("c", MakeMod("c")));
        Assert.False(p.Add("A", MakeMod("a")));       // re-adding keeps the place
        p.MoveRelative("c", "a", after: false);        // c a b
        p.MoveToEnd("a", last: true);                  // c b a
        p.SetEnabled("b", false);
        p.MoveRelative("c", "b", after: true);         // b c a

        var file = Path.Combine(_root, "profile.json");
        p.Save(file);
        var loaded = ModProfile.Load(file);
        Assert.Equal(["b", "c", "a"], loaded.Mods.Select(m => m.Id));
        Assert.Equal(["c", "a"], loaded.Enabled.Select(m => m.Id));
        p.Remove("c");
        Assert.Equal(["b", "a"], p.Mods.Select(m => m.Id));
        Assert.Throws<InvalidOperationException>(() => p.Remove("missing"));
        Assert.Throws<InvalidOperationException>(() => p.MoveRelative("a", "a", after: true));
    }

    [Fact]
    public void Missing_profile_loads_empty()
    {
        Assert.Empty(ModProfile.Load(Path.Combine(_root, "nope.json")).Mods);
    }

    [Fact]
    public void Install_record_fingerprint_changes_when_a_mod_file_changes()
    {
        var dir = MakeMod("a", "[[set]]\nfile = \"x\"\nkey = \"K\"\nvalue = \"1\"\n");
        string before = InstallRecord.Fingerprint(dir);
        Assert.Equal(before, InstallRecord.Fingerprint(dir));
        File.AppendAllText(Path.Combine(dir, "patches", "p.toml"), "\n");
        Assert.NotEqual(before, InstallRecord.Fingerprint(dir));

        var rec = new InstallRecord(DateTime.UtcNow, [InstallRecord.Describe(Mod.Load(dir))], ["c"]);
        rec.Save(_root);
        Assert.Equal("a", InstallRecord.Load(_root)!.Mods.Single().Id);
        InstallRecord.Delete(_root);
        Assert.Null(InstallRecord.Load(_root));
        InstallRecord.Delete(Path.Combine(_root, "does-not-exist"));
    }
}
