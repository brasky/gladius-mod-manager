using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gladius.Build;

namespace Gladius.Formats.Tests;

public sealed class RegistryTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("gmm-registry-");
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Repo = "author/mods";
    private const string Manifest = "id=\"sample\"\nname=\"Sample\"\nversion=\"1\"\ngame=\"4C410008\"";
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static RegistryMod Sample => new("sample", "Sample", "1", "Example", Repo, Commit, "mods/example",
        new() { ["mod.toml"] = Hash(Manifest) });

    public void Dispose() => temp.Delete(true);

    private sealed class GitHub(Dictionary<string, string> files) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("raw.githubusercontent.com", request.RequestUri.Host);
            string path = request.RequestUri.AbsolutePath;
            Requests.Add(path);
            return Task.FromResult(files.TryGetValue(path, out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string Listing(params RegistryMod[] mods) =>
        JsonSerializer.Serialize(new RegistryIndex(RegistryFiles.Schema, mods), ModRegistry.Json);

    [Fact]
    public async Task Thumbnail_download_requires_the_listed_hash()
    {
        var entry = Sample;
        entry.Files.Add("thumbnail.png", Hash("bytes"));
        using var http = new HttpClient(new GitHub(new() { [$"/{Repo}/{Commit}/{entry.Folder}/thumbnail.png"] = "bytes" }));
        var client = new ModRegistry(http, temp.FullName);
        Assert.Equal(Encoding.UTF8.GetBytes("bytes"), await client.ThumbnailAsync(entry, default));
        entry.Files["thumbnail.png"] = Hash("changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ThumbnailAsync(entry, default));
    }

    [Fact]
    public void Registry_settings_keep_the_builtin_source_and_migrate_the_old_selection()
    {
        string file = Path.Combine(temp.FullName, "registry.txt");
        var settings = new RegistrySettings(file);
        Assert.Equal(ModRegistry.DefaultRepository, Assert.Single(settings.Read()));
        File.WriteAllText(file, "old/catalog");
        Assert.Equal(["old/catalog", ModRegistry.DefaultRepository], settings.Read());
        settings.Select("https://github.com/Other/Index.git");
        settings.Select("other/index");
        Assert.Equal(["other/index", "old/catalog", ModRegistry.DefaultRepository], new RegistrySettings(file).Read());
        Assert.Throws<InvalidDataException>(() => settings.Select("invalid"));
        Assert.Throws<InvalidOperationException>(() => settings.Remove(ModRegistry.DefaultRepository.ToUpperInvariant()));
        settings.Remove("OTHER/index");
        Assert.Equal(["old/catalog"], settings.Enabled);
        settings.Toggle(ModRegistry.DefaultRepository, true);
        Assert.Equal(2, settings.Enabled.Count());
        settings.Toggle("old/catalog", false);
        Assert.Equal([ModRegistry.DefaultRepository], new RegistrySettings(file).Enabled);
        settings.Remove("old/catalog");
        Assert.Equal(ModRegistry.DefaultRepository, Assert.Single(settings.Read()));
    }

    [Fact]
    public async Task Browse_download_verify_then_reuse_mod_offline()
    {
        var entry = Sample;
        entry.Files.Add("files/data/test.txt", Hash("test"));
        string source = $"/{Repo}/{Commit}/{entry.Folder}";
        var server = new GitHub(new()
        {
            ["/curator/index/refs/heads/main/index.json"] = Listing(entry),
            [$"{source}/mod.toml"] = Manifest,
            [$"{source}/files/data/test.txt"] = "test"
        });
        using var http = new HttpClient(server);
        var registry = new ModRegistry(http, temp.FullName);
        var index = await registry.BrowseAsync("https://github.com/curator/index.git");
        Assert.Single(server.Requests);
        var selected = Assert.Single(index.Mods);
        string folder = await registry.FetchAsync(selected);
        var profile = new ModProfile();
        profile.Include(folder);
        var mod = Assert.Single(profile.Enabled).Resolve();
        Assert.Equal("test", File.ReadAllText(mod.Files["data/test.txt"]));
        Assert.Equal(folder, await registry.FetchAsync(selected));
        Assert.Equal(3, server.Requests.Count);
        File.AppendAllText(Path.Combine(folder, "mod.toml"), "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.FetchAsync(selected));
    }

    [Fact]
    public void Reject_invalid_listings_before_download()
    {
        static void Invalid(params RegistryMod[] items) =>
            Assert.Throws<InvalidDataException>(() => ModRegistry.Parse(Encoding.UTF8.GetBytes(Listing(items))));
        Invalid(Sample, Sample);
        Invalid(Sample with { Commit = "main" });
        Invalid(Sample with { Commit = "abc123" });
        Invalid(Sample with { Repository = "https://example.com" });
        Invalid(Sample with { Folder = "../other" });
        Invalid(Sample with { Files = new() { ["mod.toml"] = "abc" } });
        foreach (string path in new[] { "../mod.toml", "files/../other", "code/main.c", "files\\bad", "/file", "files/NUL" })
        {
            var entry = Sample;
            entry.Files.Add(path, Hash("test"));
            Invalid(entry);
        }
    }

    private const string Author = "author/mods";

    private static RegistryMod Release(string version, char hash = 'a') =>
        new("sample", "Sample", version, "Example", Author, new string(hash, 40), "", new() { ["mod.toml"] = new string(hash, 64) });

    [Fact]
    public void Publish_keeps_every_version_newest_first_and_the_index_lists_the_latest()
    {
        string registry = temp.FullName;
        RegistryFiles.Publish(registry, Release("1.0.0"));
        RegistryFiles.Publish(registry, Release("1.2.0", 'c'));
        var file = RegistryFiles.Publish(registry, Release("1.1.0", 'b'));
        Assert.Equal(["1.2.0", "1.1.0", "1.0.0"], file.Versions.Select(v => v.Version));
        Assert.Empty(RegistryFiles.Check(registry));
        Assert.False(RegistryFiles.IndexIsCurrent(registry));
        RegistryFiles.WriteIndex(registry);
        Assert.True(RegistryFiles.IndexIsCurrent(registry));
        var index = ModRegistry.Parse(File.ReadAllBytes(Path.Combine(registry, "index.json")));
        Assert.Equal("1.2.0", Assert.Single(index.Mods).Version);

        Assert.Throws<InvalidDataException>(() => RegistryFiles.Publish(registry, Release("1.1.0", 'd')));
        Assert.Throws<InvalidDataException>(() => RegistryFiles.Publish(registry, Release("2") ));
        Assert.Throws<InvalidDataException>(() => RegistryFiles.Publish(registry, Release("2.0.0") with { Repository = "someone/else" }));
        Assert.Throws<InvalidDataException>(() => RegistryFiles.Publish(registry, Release("2.0.0") with { Id = "SAMPLE" }));
    }

    [Fact]
    public void A_newer_pre_release_keeps_the_stable_update_in_the_index()
    {
        string registry = temp.FullName;
        RegistryFiles.Publish(registry, Release("1.0.0"));
        RegistryFiles.Publish(registry, Release("1.2.0", 'c'));
        RegistryFiles.Publish(registry, Release("2.0.0-beta.1", 'd'));
        RegistryFiles.WriteIndex(registry);
        var index = ModRegistry.Parse(File.ReadAllBytes(Path.Combine(registry, "index.json")));
        Assert.Equal(["2.0.0-beta.1", "1.2.0"], index.Mods.Select(m => m.Version));

        var catalog = new ModCatalog(index.Mods.Select(m => ("curator/index", m)));
        var stable = catalog.Check(new InstalledMod("sample", "Sample", "1.0.0", "dir", "digest"), Release("1.0.0"));
        Assert.True(stable.CanUpdate);
        Assert.Equal("1.2.0", stable.Listing!.Latest.Version);
        var beta = catalog.Check(new InstalledMod("sample", "Sample", "2.0.0-alpha.1", "dir", "digest"), Release("2.0.0-alpha.1"));
        Assert.Equal("2.0.0-beta.1", beta.Listing!.Latest.Version);

        // Only the newest stable may follow a pre-release; anything else is a duplicate.
        static void Invalid(params RegistryMod[] mods) => Assert.Throws<InvalidDataException>(() =>
            ModRegistry.Parse(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new RegistryIndex(RegistryFiles.Schema, mods), ModRegistry.Json))));
        Invalid(Release("1.2.0"), Release("1.0.0"));
        Invalid(Release("2.0.0-beta.1"), Release("2.0.0-alpha.1"));
        Invalid(Release("2.0.0-beta.1"), Release("2.1.0"));
    }

    [Fact]
    public void Withdrawn_versions_stay_on_record_but_are_not_offered()
    {
        string registry = temp.FullName;
        RegistryFiles.Publish(registry, Release("1.0.0"));
        RegistryFiles.Publish(registry, Release("1.1.0", 'b'));
        var file = RegistryFiles.Withdraw(registry, "sample", "1.1.0");
        RegistryFiles.WriteIndex(registry);
        Assert.Equal(["1.0.0"], file.Listed.Select(v => v.Version));
        Assert.Equal(2, file.Versions.Length);
        Assert.Equal("1.0.0", ModRegistry.Parse(File.ReadAllBytes(Path.Combine(registry, "index.json"))).Mods.Single().Version);
        file = RegistryFiles.Withdraw(registry, "sample", "1.1.0", restore: true);
        RegistryFiles.WriteIndex(registry);
        Assert.Null(file.Withdrawn);
        Assert.Equal("1.1.0", ModRegistry.Parse(File.ReadAllBytes(Path.Combine(registry, "index.json"))).Mods.Single().Version);
        Assert.Throws<InvalidOperationException>(() => RegistryFiles.Withdraw(registry, "sample", "9.9.9"));
    }

    [Fact]
    public void Check_reports_hand_edits_that_break_the_registry()
    {
        string registry = temp.FullName;
        RegistryFiles.Publish(registry, Release("1.0.0"));
        RegistryFiles.Publish(registry, Release("1.1.0", 'b'));
        RegistryFiles.WriteIndex(registry);
        string path = Path.Combine(registry, "mods", "sample.json");
        string json = File.ReadAllText(path);

        // Reformatting the index is fine; changing what it lists is not.
        string index = Path.Combine(registry, "index.json");
        File.WriteAllText(index, File.ReadAllText(index).Replace("\n", "\r\n").Replace("  ", "    "));
        Assert.True(RegistryFiles.IndexIsCurrent(registry));
        File.WriteAllText(path, json.Replace("\"1.1.0\"", "\"1.2.0\""));
        Assert.Empty(RegistryFiles.Check(registry));
        Assert.False(RegistryFiles.IndexIsCurrent(registry));

        var file = RegistryFiles.ParseModFile(Encoding.UTF8.GetBytes(json));
        File.WriteAllBytes(path, RegistryFiles.Serialize(file with { Versions = [.. file.Versions.Reverse()] }));
        Assert.Contains(RegistryFiles.Check(registry), p => p.Contains("newest first"));

        File.WriteAllBytes(path, RegistryFiles.Serialize(file with { Id = "other" }));
        Assert.Contains(RegistryFiles.Check(registry), p => p.Contains("must match the mod ID"));

        File.WriteAllText(path, json);
        File.Delete(index);
        Assert.False(RegistryFiles.IndexIsCurrent(registry));
    }

    [Fact]
    public async Task Older_versions_load_from_the_mod_file_only_when_asked()
    {
        var mod = new RegistryModFile(RegistryFiles.Schema, "sample", Author, [Release("1.1.0", 'b'), Release("1.0.0")])
        { Withdrawn = null };
        var server = new GitHub(new()
        {
            ["/curator/index/refs/heads/main/index.json"] = Listing(Release("1.1.0", 'b')),
            ["/curator/index/refs/heads/main/mods/sample.json"] = Encoding.UTF8.GetString(RegistryFiles.Serialize(mod)),
        });
        using var http = new HttpClient(server);
        var registry = new ModRegistry(http, temp.FullName);
        var catalog = await ModCatalog.LoadAsync(registry, ["curator/index"]);
        Assert.Single(server.Requests);
        Assert.Equal("1.1.0", catalog.Resolve("sample").Version);
        Assert.Throws<InvalidOperationException>(() => catalog.Resolve("sample@1.0.0"));

        var older = await catalog.ResolveAsync(registry, "sample@1.0.0");
        Assert.Equal(new string('a', 40), older.Commit);
        var history = await ModCatalog.HistoryAsync(registry, catalog.Mods.Single());
        Assert.Equal(["1.1.0", "1.0.0"], history.Releases.Select(r => r.Mod.Version));
        Assert.All(history.Releases, r => Assert.Equal(["curator/index"], r.Registries));
    }

    [Fact]
    public async Task A_mod_file_from_another_repository_is_rejected()
    {
        var mod = new RegistryModFile(RegistryFiles.Schema, "sample", "someone/else", [Release("1.0.0") with { Repository = "someone/else" }]);
        using var http = new HttpClient(new GitHub(new()
        {
            ["/curator/index/refs/heads/main/mods/sample.json"] = Encoding.UTF8.GetString(RegistryFiles.Serialize(mod)),
        }));
        var registry = new ModRegistry(http, temp.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.VersionsAsync("curator/index", Release("1.1.0")));
    }

    [Fact]
    public async Task Rejected_downloads_leave_no_partial_install()
    {
        string prefix = $"/{Repo}/{Commit}/{Sample.Folder}";
        string native = "[[xbe_patch]]\noff=\"0x100\"\nbytes=\"hex:01\"";
        using var http = new HttpClient(new GitHub(new()
        {
            [$"{prefix}/mod.toml"] = Manifest,
            [$"{prefix}/patches/test.toml"] = native
        }));
        var registry = new ModRegistry(http, temp.FullName);
        var bad = Sample;
        bad.Files["mod.toml"] = Hash("wrong");
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.FetchAsync(bad));
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.FetchAsync(Sample with { Version = "2" }));
        var code = Sample;
        code.Files.Add("patches/test.toml", Hash(native));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => registry.FetchAsync(code));
        Assert.Contains("native", error.Message);
        await Assert.ThrowsAsync<HttpRequestException>(() => registry.FetchAsync(Sample with { Folder = "missing" }));
        Assert.Empty(temp.GetFileSystemInfos());
    }
}
