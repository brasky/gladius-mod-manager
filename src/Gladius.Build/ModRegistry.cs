using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gladius.Build;

public sealed record RegistryIndex(int Schema, RegistryMod[] Mods);

public sealed record RegistryMod(string Id, string Name, string Version, string Description,
    string Repository, string Commit, string Folder, SortedDictionary<string, string> Files)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Identity => Repository + ":" + Id;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Changelog { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Source => $"https://github.com/{Repository}/tree/{Commit}" +
        (Folder.Length == 0 ? "" : "/" + Folder);

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));

    public static RegistryMod Create(string directory, string repository, string commit, string folder)
    {
        var mod = Mod.Load(directory);
        var m = mod.Manifest;
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            if (relative != "mod.toml" && relative != "thumbnail.png" && !relative.StartsWith("files/", StringComparison.Ordinal)
                && !relative.StartsWith("patches/", StringComparison.Ordinal)) continue;
            using var stream = File.OpenRead(path);
            files.Add(relative, Convert.ToHexString(SHA256.HashData(stream)));
        }
        var entry = new RegistryMod(m.Id, m.Name, m.Version, m.Description ?? "", ModRegistry.RepositoryName(repository), commit, folder, files)
        { Category = mod.Category, Changelog = mod.Changelog };
        entry.Validate();
        entry.CheckMod(mod);
        return entry;
    }

    internal void CheckMod(Mod mod)
    {
        if (mod.Manifest.Id != Id || mod.Manifest.Version != Version || mod.Manifest.Name != Name ||
            (mod.Manifest.Game != null && !mod.Manifest.Game.Equals("4C410008", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Manifest does not match the Gladius listing for {Id}.");
        if (mod.ModifiesEmulator)
            throw new InvalidDataException("Registry installs do not support native patches.");
    }

    internal void Validate()
    {
        ModRegistry.CheckRepository(Repository);
        if ((Category != null && !Text(Category, 36)) ||
            (Changelog != null && (Changelog.Length > 4000 || Changelog.Any(c => char.IsControl(c) && c is not ('\n' or '\r')))) ||
            !Regex.IsMatch(Commit ?? "", @"\A[0-9a-fA-F]{40}\z") ||
            !Regex.IsMatch(Id ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,79}\z") ||
            !Text(Name, 150) || !Text(Version, 64) || Description == null || Description.Length > 3000 ||
            Description.Any(c => char.IsControl(c) && c != '\n' && c != '\r') ||
            Folder == null || (Folder.Length > 0 && !SafePath(Folder)) ||
            Files == null || !Files.ContainsKey("mod.toml"))
            throw new InvalidDataException("Invalid registry listing. Check the metadata, commit and file list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, hash) in Files)
        {
            if (!SafePath(path) || !seen.Add(path) || !Regex.IsMatch(hash ?? "", @"\A[0-9a-fA-F]{64}\z") ||
                !(path is "mod.toml" or "thumbnail.png" || path.StartsWith("files/", StringComparison.Ordinal)
                  || (path.StartsWith("patches/", StringComparison.Ordinal) && path.Count(c => c == '/') == 1
                      && path.EndsWith(".toml", StringComparison.Ordinal))))
                throw new InvalidDataException($"Invalid registry file for {Id}.");
        }
    }

    private static bool Text(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    private static bool SafePath(string path) => path.Length <= 240 && path.Split('/').All(part =>
        Regex.IsMatch(part, @"\A[a-zA-Z0-9_-][a-zA-Z0-9._ -]*\z") && !part.EndsWith('.') && !part.EndsWith(' ')
        && !Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
}

/// <summary>Public GitHub only. Download the explicitly listed files, never a repository checkout.</summary>
public sealed class ModRegistry
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "GladiusModManager");
    public static RegistrySettings Sources { get; } = new(Path.Combine(Root, "registry.txt"));
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        IgnoreReadOnlyProperties = true
    };
    private readonly HttpClient http;
    private readonly string cache;

    public ModRegistry(HttpClient? client = null, string? directory = null)
    {
        http = client ?? Client;
        cache = directory ?? Path.Combine(Root, "downloads");
    }

    public const string DefaultRepository = "brasky/gladius-mod-manager";
    public static string Configured => Sources.Enabled.FirstOrDefault() ?? "";

    public static string RepositoryName(string input)
    {
        const string prefix = "https://github.com/";
        string value = input.Trim().TrimEnd('/');
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..];
            if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) value = value[..^4];
        }
        CheckRepository(value);
        return value;
    }

    public static void Configure(string repo) => Sources.Select(repo);

    internal static void CheckRepository(string repo)
    {
        if (!Regex.IsMatch(repo ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,38}/[a-zA-Z0-9_-][a-zA-Z0-9_.-]{0,99}\z"))
            throw new InvalidDataException("Use a public GitHub owner/repo. Configure it with gmm registry use owner/repo.");
    }

    public static RegistryIndex Parse(byte[] bytes)
    {
        RegistryIndex? index;
        try { index = JsonSerializer.Deserialize<RegistryIndex>(bytes, Json); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid registry JSON: {ex.Message}", ex); }
        if (index?.Schema != RegistryFiles.Schema || index.Mods == null)
            throw new InvalidDataException($"Expected registry index schema {RegistryFiles.Schema} and a mods array. This registry may need a newer manager.");
        // One entry per mod, or two when the newest is a pre-release and the second its newest stable version.
        var seen = new Dictionary<string, List<RegistryMod>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in index.Mods)
        {
            if (entry == null) throw new InvalidDataException("Empty registry entry.");
            entry.Validate();
            if (!seen.TryGetValue(entry.Id, out var entries)) seen.Add(entry.Id, entries = []);
            else if (entries.Count > 1 || !StableAfterPreRelease(entries[0], entry))
                throw new InvalidDataException($"Duplicate mod ID {entry.Id}.");
            entries.Add(entry);
        }
        return index;
    }

    private static bool StableAfterPreRelease(RegistryMod newest, RegistryMod stable) =>
        newest.Repository.Equals(stable.Repository, StringComparison.OrdinalIgnoreCase)
        && Release.Parse(newest.Version) is { IsPrerelease: true } pre
        && Release.Parse(stable.Version) is { IsPrerelease: false } release
        && release.ComparePrecedenceTo(pre) < 0;

    public async Task<RegistryIndex> BrowseAsync(string repo, CancellationToken token = default)
    {
        repo = RepositoryName(repo);
        using var stream = new MemoryStream();
        try { await Download($"{repo}/refs/heads/main/{RegistryFiles.IndexName}", stream, token); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new InvalidDataException($"No public {RegistryFiles.IndexName} found on {repo}/main. Local mods remain available.", ex);
        }
        return Parse(stream.ToArray());
    }

    /// <summary>Every version a registry offers for one mod, newest first, from its <c>mods/&lt;id&gt;.json</c>.</summary>
    public async Task<RegistryMod[]> VersionsAsync(string repo, RegistryMod listing, CancellationToken token = default)
    {
        repo = RepositoryName(repo);
        listing.Validate();
        using var stream = new MemoryStream();
        await Download($"{repo}/refs/heads/main/{RegistryModFile.PathFor(listing.Id)}", stream, token);
        var file = RegistryFiles.ParseModFile(stream.ToArray(), listing.Id);
        if (!file.Repository.Equals(listing.Repository, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{repo}: {listing.Id} versions come from {file.Repository}, not {listing.Repository}.");
        return file.Listed.ToArray();
    }

    /// <summary>Downloads with no size limit. Gives up only when GitHub sends nothing for two minutes.</summary>
    private async Task Download(string path, Stream output, CancellationToken token)
    {
        var stall = TimeSpan.FromMinutes(2);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(stall);
        var uri = new Uri("https://raw.githubusercontent.com/" + path);
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub returned {(int)response.StatusCode} for {path}.", null, response.StatusCode);
        using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            timeout.CancelAfter(stall);
        }
    }

    public async Task<byte[]> ThumbnailAsync(RegistryMod entry, CancellationToken token)
    {
        entry.Validate();
        var expected = entry.Files["thumbnail.png"];
        using var buffer = new MemoryStream();
        var file = entry.Folder.Length == 0 ? "thumbnail.png" : entry.Folder + "/thumbnail.png";
        await Download($"{entry.Repository}/{entry.Commit}/{file}", buffer, token);
        var data = buffer.ToArray();
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Thumbnail integrity check failed.");
        return data;
    }

    public async Task<string> FetchAsync(RegistryMod entry, IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        entry.Validate();
        Directory.CreateDirectory(cache);
        string target = Path.Combine(cache, entry.Key);
        if (Directory.Exists(target))
        {
            Verify(entry, target);
            return target;
        }
        string stage = Directory.CreateDirectory(Path.Combine(cache, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            int done = 0;
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = token };
            await Parallel.ForEachAsync(entry.Files.Keys, parallel, async (name, ct) =>
            {
                string dest = Path.Combine(stage, name);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await using (var file = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var relative = entry.Folder.Length == 0 ? name : entry.Folder + "/" + name;
                    await Download($"{entry.Repository}/{entry.Commit}/{relative}", file, ct);
                }
                progress?.Report($"Downloaded {Interlocked.Increment(ref done)}/{entry.Files.Count}  {name}");
            });
            Verify(entry, stage);
            token.ThrowIfCancellationRequested();
            File.WriteAllBytes(target + ".json", JsonSerializer.SerializeToUtf8Bytes(entry, Json));
            Directory.Move(stage, target);
            return target;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    public static RegistryMod? Origin(string directory)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!string.Equals(Path.GetDirectoryName(path), Path.Combine(Root, "downloads"),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return null;
        RegistryMod? entry;
        try { entry = JsonSerializer.Deserialize<RegistryMod>(File.ReadAllBytes(path + ".json"), Json); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid download metadata.", ex); }
        if (entry == null || entry.Key != Path.GetFileName(path))
            throw new InvalidDataException("Download metadata has changed. Download the mod again.");
        entry.Validate();
        return entry;
    }

    public static void CheckDownloadedMod(Mod mod)
    {
        if (Origin(mod.Directory) is RegistryMod entry)
        {
            entry.CheckMod(mod);
            CheckFiles(entry, mod.Directory);
        }
    }

    private static void Verify(RegistryMod entry, string directory)
    {
        CheckFiles(entry, directory);
        entry.CheckMod(Mod.Load(directory));
    }

    private static void CheckFiles(RegistryMod entry, string directory)
    {
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetRelativePath(directory, path).Replace('\\', '/');
            using var file = File.OpenRead(path);
            if (!entry.Files.TryGetValue(name, out var expected) ||
                !Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Integrity check failed for {name}. No mod installed.");
            count++;
        }
        if (count != entry.Files.Count) throw new InvalidDataException("Incomplete registry download.");
    }
}
