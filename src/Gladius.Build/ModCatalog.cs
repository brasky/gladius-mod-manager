using Semver;
using System.Security.Cryptography;
using System.Text;

namespace Gladius.Build;

public enum UpdateState { Current, NewerLocally, Available, Review, OtherSource, Local, Unlisted, Unknown }

public sealed record Release(RegistryMod Mod, string[] Registries)
{
    public SemVersion? Version { get; } = Parse(Mod.Version);
    internal static SemVersion? Parse(string value) =>
        SemVersion.TryParse(value, SemVersionStyles.Strict, out var version) ? version : null;

    // Identical file sets can be published by multiple registries at distinct commits.
    /// <summary>Same mod, version and files from the same author repository. The registry commit can differ,
    /// for example after the author rewrites history without changing the files.</summary>
    public static bool SameRelease(RegistryMod a, RegistryMod b) =>
        a.Identity.Equals(b.Identity, StringComparison.OrdinalIgnoreCase) && a.Version == b.Version
        && a.Folder == b.Folder && SameContent(a, b);

    public static bool SameContent(RegistryMod a, RegistryMod b) =>
        a.Files.Count == b.Files.Count && a.Files.All(f => b.Files.TryGetValue(f.Key, out var hash)
            && hash.Equals(f.Value, StringComparison.OrdinalIgnoreCase));
}

public sealed record CatalogMod(Release[] Releases, bool IdConflict)
{
    public RegistryMod Latest => Releases[0].Mod;
    public bool Disputed => Releases.Length > 1 && Releases[0].Version != null &&
        Releases[0].Version!.ComparePrecedenceTo(Releases[1].Version) == 0;
}

public sealed record UpdateCheck(InstalledMod Installed, CatalogMod? Listing, UpdateState State)
{
    public bool CanUpdate => State == UpdateState.Available;
    public string Status => State switch
    {
        UpdateState.Current => "Up to date",
        UpdateState.NewerLocally => "Newer locally",
        UpdateState.Available => "Update available",
        UpdateState.OtherSource => "Different source",
        UpdateState.Review => "Review changes",
        UpdateState.Unlisted => "Unavailable in registries",
        UpdateState.Unknown => "Check incomplete",
        _ => "Local only"
    };

    public static string Plan(IEnumerable<UpdateCheck> updates) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join("\n", updates.Select(u => u.Installed.Fingerprint + ":" + u.Listing!.Latest.Key)))));
}

public sealed class ModCatalog
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    public CatalogMod[] Mods { get; }
    public string[] Errors { get; }
    private readonly ILookup<string, CatalogMod> byId;

    public ModCatalog(IEnumerable<(string Registry, RegistryMod Mod)> rows, params string[] errors)
    {
        Errors = errors;
        var groups = rows.GroupBy(r => r.Mod.Identity, Names).ToArray();
        var counts = groups.ToLookup(g => g.First().Mod.Id, Names);
        Mods = groups.Select(group =>
        {
            var releases = new List<Release>();
            foreach (var row in group)
            {
                int same = releases.FindIndex(r => r.Mod.Version == row.Mod.Version && Release.SameContent(r.Mod, row.Mod));
                if (same >= 0)
                {
                    var existing = releases[same];
                    if (!existing.Registries.Contains(row.Registry, Names))
                        releases[same] = existing with { Registries = [.. existing.Registries, row.Registry] };
                }
                else releases.Add(new(row.Mod, [row.Registry]));
            }
            var sorted = releases.OrderByDescending(r => r.Version!, SemVersion.PrecedenceComparer).ToArray();
            return new CatalogMod(sorted, counts[sorted[0].Mod.Id].Count() > 1);
        }).ToArray();
        byId = Mods.ToLookup(m => m.Latest.Id, Names);
    }

    public static async Task<ModCatalog> LoadAsync(ModRegistry registry, IEnumerable<string> sources,
        CancellationToken token = default)
    {
        using var gate = new SemaphoreSlim(4);
        var results = await Task.WhenAll(sources.Select(async repo =>
        {
            await gate.WaitAsync(token);
            try { return (repo, mods: (await registry.BrowseAsync(repo, token)).Mods, error: ""); }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or InvalidDataException or IOException or OperationCanceledException)
            {
                var reasons = new List<string>();
                for (Exception? e = ex; e != null; e = e.InnerException) reasons.Add(e.Message);
                return (repo, mods: Array.Empty<RegistryMod>(), error: $"{repo}: {string.Join(" ", reasons.Distinct())}");
            }
            finally { gate.Release(); }
        }));
        return new(results.SelectMany(r => r.mods.Select(m => (r.repo, m))),
            results.Select(r => r.error).Where(e => e.Length > 0).ToArray());
    }

    public RegistryMod Resolve(string selector) => Pick(Find(selector), selector);

    /// <summary>Like <see cref="Resolve"/>, but an older <c>@version</c> is looked up in the mod's version history.</summary>
    public async Task<RegistryMod> ResolveAsync(ModRegistry registry, string selector, CancellationToken token = default)
    {
        var item = Find(selector);
        var parts = selector.Split('@', 2);
        if (parts.Length == 2 && !item.Releases.Any(r => r.Mod.Version == parts[1]))
            item = await HistoryAsync(registry, item, token);
        return Pick(item, selector);
    }

    private CatalogMod Find(string selector)
    {
        string name = selector.Split('@', 2)[0];
        var matches = Mods.Where(m => Names.Equals(m.Latest.Identity, name) || Names.Equals(m.Latest.Id, name)).ToList();
        if (matches.Count == 0) throw new InvalidOperationException($"No listing for {selector}.");
        if (matches.Count > 1) throw new InvalidOperationException($"Multiple sources for {selector}. Specify owner/repo:id.");
        return matches[0];
    }

    private static RegistryMod Pick(CatalogMod item, string selector)
    {
        var parts = selector.Split('@', 2);
        if (parts.Length == 1 && !item.Disputed) return item.Latest;
        var choices = item.Releases.Where(r => parts.Length == 2 && r.Mod.Version == parts[1]).ToArray();
        if (choices.Length != 1) throw new InvalidOperationException("Missing or conflicting version. Review the listings in Browse.");
        return choices[0].Mod;
    }

    /// <summary>
    /// Every offered version of a listing, merged across the registries that list it, newest first. The
    /// index only carries each mod's latest version; older ones come from the registries' mod files. A
    /// registry that can't be read keeps just its index entry.
    /// </summary>
    public static async Task<CatalogMod> HistoryAsync(ModRegistry registry, CatalogMod item, CancellationToken token = default)
    {
        var rows = item.Releases.SelectMany(r => r.Registries.Select(source => (source, r.Mod))).ToList();
        foreach (var source in item.Releases.SelectMany(r => r.Registries).Distinct(Names).ToArray())
        {
            try
            {
                foreach (var version in await registry.VersionsAsync(source, item.Latest, token))
                    rows.Add((source, version));
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or InvalidDataException or IOException or OperationCanceledException) { }
        }
        return new ModCatalog(rows).Mods.Single() with { IdConflict = item.IdConflict };
    }

    public UpdateCheck Check(InstalledMod installed, RegistryMod? origin)
    {
        var candidates = byId[installed.Id].ToArray();
        var item = candidates.FirstOrDefault(c => Names.Equals(c.Latest.Repository, origin?.Repository));
        if (item == null)
        {
            var reason = candidates.Length > 0 ? UpdateState.OtherSource :
                origin == null ? UpdateState.Local : Errors.Length > 0 ? UpdateState.Unknown : UpdateState.Unlisted;
            return new(installed, candidates.Length == 1 ? candidates[0] : null, reason);
        }
        var current = Release.Parse(installed.Version);
        if (current is { IsPrerelease: false } && item.Releases[0].Version is { IsPrerelease: true })
        {
            var stable = item.Releases.Where(r => r.Version is { IsPrerelease: false }).ToArray();
            if (stable.Length > 0) item = item with { Releases = stable };
        }
        var latest = item.Releases[0].Version;
        var state = UpdateState.Review;
        if (current != null && latest != null && !item.Disputed)
        {
            int compare = latest.ComparePrecedenceTo(current);
            if (compare < 0) state = UpdateState.NewerLocally;
            else if (compare > 0 && (!latest.IsPrerelease || current.IsPrerelease)) state = UpdateState.Available;
            else if (compare == 0 && Release.SameContent(origin!, item.Latest)) state = UpdateState.Current;
        }
        return new(installed, item, state);
    }

    public UpdateCheck[] CheckAll(InstallRecord? record, ModProfile profile) =>
        (record?.Mods ?? []).Select(m =>
        {
            try
            {
                var origin = record?.Origins?.GetValueOrDefault(m.Id) ?? ModRegistry.Origin(m.Path);
                return Check(m, origin);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new UpdateCheck(m, null, UpdateState.Unknown);
            }
        }).ToArray();

    // The caller installs the returned list once, only after every download and setting validates.
    public static async Task<ModProfile> PrepareUpdatesAsync(ModProfile library, IEnumerable<UpdateCheck> updates,
        ModRegistry client, Action<string>? report = null)
    {
        var staged = new ModProfile { Mods = [.. library.Mods] };
        foreach (var update in updates)
        {
            if (!update.CanUpdate)
                throw new InvalidOperationException($"Cannot update {update.Installed.Id}.");
            var next = update.Listing!.Latest;
            report?.Invoke($"Updating {next.Identity} from {update.Installed.Version} to {next.Version}.");
            staged.Include(await client.FetchAsync(next));
            staged.Get(next.Id).Resolve();
        }
        return staged;
    }
}
