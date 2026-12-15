using Gladius.Build;
using Gladius.Formats.Containers;

namespace Gladius.Formats.Tests;

public sealed class IncrementalTests
{
    [Fact]
    public void Removed_ranges_exclude_overlaps_and_include_old_tails()
    {
        var old = InstallRange.Merge([new(40, 60), new(5, 10), new(10, 30), new(0, 8)]);
        var next = InstallRange.Merge([new(3, 6), new(20, 50), new(80, 90)]);
        Assert.Equal([new InstallRange(0, 3), new(6, 20), new(50, 60)], InstallRange.Removed(old, next));
        Assert.Empty(InstallRange.Removed(old, old));
        Assert.Equal(old, InstallRange.Removed(old, []));
    }

    [Fact]
    public void Input_key_tracks_order_fingerprints_and_disabled_screen_rows()
    {
        InstalledMod a = new("a", "A", "1", "a", "123");
        InstalledMod b = new("b", "B", "1", "b", "456");
        string key = InstallSnapshot.InputKey([a, b], null);
        Assert.Equal(key, InstallSnapshot.InputKey([a, b], []));
        Assert.NotEqual(key, InstallSnapshot.InputKey([b, a], []));
        Assert.NotEqual(key, InstallSnapshot.InputKey([a with { Fingerprint = "789" }, b], []));
        Assert.NotEqual(key, InstallSnapshot.InputKey([a, b], [new("C", "1", false)]));
    }

    [Fact]
    public void File_key_detects_external_edits_to_game_and_backups()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string package = Path.Combine(root.FullName, "package");
            string data = Path.Combine(Directory.CreateDirectory(package + ".data").FullName, "Data0000");
            string manifest = Path.Combine(root.FullName, "backup.json");
            string original = Path.Combine(root.FullName, "original");
            foreach (var path in new[] { package, data, manifest, original }) File.WriteAllText(path, "abc");
            string Key() => InstallSnapshot.FileKey(package, manifest, ["original"], []);
            var layout = new CompactLayout("disc", [0, 0, 2]);
            string layoutKey = InstallSnapshot.FileKey(package, manifest, ["original"], [], layout);
            Assert.NotEqual(Key(), layoutKey);
            Assert.NotEqual(layoutKey, InstallSnapshot.FileKey(package, manifest, ["original"], [],
                layout with { Sources = [0, 1, 2] }));
            string prior = Key();
            Assert.Equal(prior, Key());
            Assert.NotEqual(prior, InstallSnapshot.FileKey(package, manifest, ["original"], [new(1, 3)]));
            foreach (string path in new[] { data, original, package, manifest })
            {
                File.AppendAllText(path, "d");
                string key = Key();
                Assert.NotEqual(prior, key);
                prior = key;
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
