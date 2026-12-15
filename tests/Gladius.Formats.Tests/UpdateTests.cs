using Gladius.Build;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Gladius.Formats.Tests;

public sealed class UpdateTests
{
    private static RegistryMod Listing(string version, string repo = "studio/mods", string id = "speed") =>
        new(id, id, version, "Test", repo, new string('a', 40), id,
            new() { ["mod.toml"] = new string('f', 64) });

    private static InstalledMod Installed(string version) => new("speed", "Speed", version, "dir", "digest");

    [Theory]
    [InlineData("1.9.0", "1.10.0", UpdateState.Available)]
    [InlineData("1.10.0", "1.9.0", UpdateState.NewerLocally)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11", UpdateState.Available)]
    [InlineData("1.0.0-beta.2", "1.0.0", UpdateState.Available)]
    [InlineData("1.0.0", "2.0.0-beta.1", UpdateState.Review)]
    [InlineData("1.0.0", "1.0.0", UpdateState.Current)]
    [InlineData("1.0.0+local", "1.0.0+other", UpdateState.Current)]
    [InlineData("unknown", "1.0.0", UpdateState.Review)]
    public void Compare_versions(string before, string after, UpdateState expected)
    {
        var catalog = new ModCatalog([("curator/index", Listing(after))]);
        Assert.Equal(expected, catalog.Check(Installed(before), Listing(before)).State);
    }

    [Fact]
    public void Stable_installs_take_the_latest_stable_even_if_a_preview_is_newer()
    {
        var catalog = new ModCatalog([("a/list", Listing("3.0.0-beta.1")), ("a/list", Listing("2.0.0"))]);
        var check = catalog.Check(Installed("1.0.0"), Listing("1.0.0"));
        Assert.True(check.CanUpdate);
        Assert.Equal("2.0.0", check.Listing!.Latest.Version);
    }

    [Fact]
    public void Merge_mirrors_and_keep_distinct_authors_separate()
    {
        var first = Listing("1.0.0");
        var second = Listing("2.0.0");
        var other = Listing("9.0.0", "other/mods");
        var catalog = new ModCatalog([("a/list", first), ("b/list", first), ("b/list", second), ("c/list", other)]);
        Assert.Equal(2, catalog.Mods.Length);
        Assert.All(catalog.Mods, m => Assert.True(m.IdConflict));
        Assert.Equal(2, catalog.Mods[0].Releases.Length);
        Assert.Equal(2, catalog.Mods[0].Releases[1].Registries.Length);
        Assert.Throws<InvalidOperationException>(() => catalog.Resolve("speed"));
        Assert.Equal(first, catalog.Resolve("studio/mods:speed@1.0.0"));
        Assert.Equal(second, catalog.Resolve("Studio/Mods:speed"));
        Assert.Equal(second, catalog.Check(Installed("1.0.0"), first).Listing!.Latest);
        Assert.False(catalog.Check(Installed("1.0.0"), null).CanUpdate);
        Assert.Equal(UpdateState.OtherSource, new ModCatalog([("c/list", other)])
            .Check(Installed("1.0.0"), first).State);
        Assert.Equal(UpdateState.Unlisted, new ModCatalog([]).Check(Installed("1.0.0"), first).State);
    }

    [Fact]
    public void Changed_payload_and_disputed_releases_require_review()
    {
        var old = Listing("1.0.0");
        var changed = old with { Files = new() { ["mod.toml"] = new string('b', 64) } };
        var one = new ModCatalog([("a/list", changed)]);
        Assert.Equal(UpdateState.Review, one.Check(Installed(old.Version), old).State);
        var both = new ModCatalog([("a/list", old), ("b/list", changed)]);
        Assert.False(both.Check(Installed("0.8.0"), Listing("0.8.0")).CanUpdate);
        Assert.Throws<InvalidOperationException>(() => both.Resolve("speed"));
    }

    [Fact]
    public void A_rewritten_commit_with_the_same_files_is_the_same_release()
    {
        var original = Listing("1.0.0");
        var rewritten = original with { Commit = new string('b', 40) };
        Assert.NotEqual(original.Key, rewritten.Key);
        Assert.True(Release.SameRelease(original, rewritten));
        Assert.False(Release.SameRelease(original, rewritten with { Files = new() { ["mod.toml"] = new string('e', 64) } }));
        Assert.False(Release.SameRelease(original, Listing("1.0.1")));
        Assert.False(Release.SameRelease(original, Listing("1.0.0", "other/mods")));
    }

    private sealed class Fixture(Dictionary<string, string> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token) =>
            Task.FromResult(files.TryGetValue(message.RequestUri!.AbsolutePath, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task Batch_preserves_order_and_choices_and_handles_an_offline_registry()
    {
        var root = Directory.CreateTempSubdirectory("gmm-update-");
        try
        {
            var files = new Dictionary<string, string>();
            var entries = new List<RegistryMod>();
            var library = new ModProfile();
            var record = new InstallRecord(DateTime.UtcNow, [], []) { Origins = new() };
            foreach (var id in new[] { "speed", "other" })
            {
                string body = $"id = '{id}'\nname = '{id}'\nversion = '2.0.0'\n[settings.mode]\nlabel = 'Mode'\nchoices = ['a','b']\ndefault = 'a'";
                var entry = Listing("2.0.0", id: id) with { Category = "Gameplay", Changelog = "Test change" };
                entry.Files["mod.toml"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
                files[$"/{entry.Repository}/{entry.Commit}/{entry.Folder}/mod.toml"] = body;
                entries.Add(entry);
                library.Mods.Add(new(id, id, true) { Settings = new() { ["mode"] = "b" } });
                record.Mods.Add(new(id, id, "1.0.0", id, id));
                record.Origins[id] = Listing("1.0.0", id: id);
            }
            record.Save(root.FullName);
            files["/a/index/refs/heads/main/index.json"] = JsonSerializer.Serialize(new RegistryIndex(RegistryFiles.Schema, entries.ToArray()), ModRegistry.Json);
            using var http = new HttpClient(new Fixture(files));
            var client = new ModRegistry(http, root.FullName);
            var catalog = await ModCatalog.LoadAsync(client, ["a/index", "offline/index"]);
            Assert.Single(catalog.Errors);
            var checks = catalog.CheckAll(InstallRecord.Load(root.FullName), library);
            Assert.All(checks, c => Assert.True(c.CanUpdate));
            var staged = await ModCatalog.PrepareUpdatesAsync(library, checks, client);
            Assert.Equal(["speed", "other"], staged.Enabled.Select(m => m.Id));
            Assert.All(staged.Enabled, m => Assert.Equal("b", m.Resolve().Settings.Single().Value));
            Assert.Equal("speed", library.Get("speed").Path);
            var stale = checks.Select(c => c with { State = UpdateState.Review }).ToArray();
            await Assert.ThrowsAsync<InvalidOperationException>(() => ModCatalog.PrepareUpdatesAsync(library, stale, client));
            Assert.Equal("speed", library.Get("speed").Path);
        }
        finally { root.Delete(true); }
    }
}
