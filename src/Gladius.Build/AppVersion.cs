using System.Reflection;
using System.Text.Json;
using Semver;

namespace Gladius.Build;

/// <summary>A newer release of the manager on GitHub.</summary>
public sealed record AppRelease(string Version, string Url);

/// <summary>
/// The manager's own version, set by the Release workflow (-p:Version), and the check for a newer one.
/// Local builds are versioned 0.0.0-dev (Directory.Build.props) and never report an update.
/// </summary>
public static class AppVersion
{
    private const string Development = "0.0.0-dev";

    private static readonly string Informational = typeof(AppVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Development;

    /// <summary>The version without build metadata, e.g. 0.1.1.</summary>
    public static string Current { get; } = Informational.Split('+')[0];

    public static bool IsDevelopment => Current == Development;

    /// <summary>What Settings shows: the version, or "Development build (commit)" for a local build.</summary>
    public static string Display
    {
        get
        {
            if (!IsDevelopment) return Current;
            string commit = Informational.Contains('+') ? Informational.Split('+')[1] : "";
            return commit.Length >= 7 ? $"Development build ({commit[..7]})" : "Development build";
        }
    }

    /// <summary>True when <paramref name="tag"/> (v1.2.0 or 1.2.0) is a newer version than <paramref name="current"/>.</summary>
    public static bool IsNewer(string tag, string current) =>
        Parse(tag) is { } latest && Parse(current) is { } installed && latest.ComparePrecedenceTo(installed) > 0;

    /// <summary>
    /// Whether a release is offered to someone on <paramref name="current"/>: newer, and either stable or
    /// on the same pre-release line (1.0.0-preview follows 0.9.0-preview; a stable version is only offered
    /// stable releases).
    /// </summary>
    public static bool IsOffered(string tag, string current)
    {
        if (Parse(tag) is not { } release || Parse(current) is not { } installed) return false;
        if (release.ComparePrecedenceTo(installed) <= 0) return false;
        return !release.IsPrerelease || (installed.IsPrerelease && Line(release) == Line(installed));
    }

    private static string Line(SemVersion version) => version.Prerelease.Split('.')[0];

    private static SemVersion? Parse(string tag) =>
        SemVersion.TryParse(tag.StartsWith('v') ? tag[1..] : tag, SemVersionStyles.Strict, out var version) ? version : null;

    /// <summary>
    /// The newest release of <paramref name="repository"/> offered to this build (see <see cref="IsOffered"/>),
    /// if any. One unauthenticated GitHub API request for the recent releases; a development build doesn't check.
    /// </summary>
    public static async Task<AppRelease?> CheckAsync(HttpClient http, string repository, string current, CancellationToken token = default)
    {
        if (current == Development) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases?per_page=50");
        request.Headers.UserAgent.ParseAdd("GladiusModManager");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) return null;   // rate-limited, or the repository is unreachable
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        if (json.RootElement.ValueKind != JsonValueKind.Array) return null;
        AppRelease? best = null;
        foreach (var release in json.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            string tag = release.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            string url = release.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString()! : "";
            // Only ever link to this repository's own release pages.
            if (!url.StartsWith($"https://github.com/{repository}/releases/", StringComparison.Ordinal)) continue;
            if (!IsOffered(tag, current) || (best != null && !IsNewer(tag, best.Version))) continue;
            best = new AppRelease(tag.TrimStart('v'), url);
        }
        return best;
    }
}
