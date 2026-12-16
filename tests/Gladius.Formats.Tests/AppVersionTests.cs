using System.Net;
using System.Text;
using Gladius.Build;
using Xunit;

namespace Gladius.Formats.Tests;

public class AppVersionTests
{
    [Theory]
    [InlineData("v0.1.2", "0.1.1", true)]
    [InlineData("0.2.0", "0.1.9", true)]
    [InlineData("v1.0.0", "1.0.0-beta.2", true)]
    [InlineData("v0.1.1", "0.1.1", false)]
    [InlineData("v0.1.0", "0.1.1", false)]
    [InlineData("nightly", "0.1.1", false)]
    public void Compares_release_tags_by_version(string tag, string current, bool newer) =>
        Assert.Equal(newer, AppVersion.IsNewer(tag, current));

    [Theory]
    [InlineData("v0.9.1", "0.9.0", true)]
    [InlineData("v1.0.0-preview", "0.9.0", false)]          // stable users only get stable releases
    [InlineData("v1.0.0-preview", "0.9.0-preview", true)]   // same pre-release line
    [InlineData("v0.9.0-preview.2", "0.9.0-preview.1", true)]
    [InlineData("v1.0.0-beta", "0.9.0-preview", false)]     // a different line
    [InlineData("v1.0.0", "0.9.0-preview", true)]           // stable is always offered
    [InlineData("v0.8.0-preview", "0.9.0-preview", false)]
    public void Offers_stable_releases_and_the_same_pre_release_line(string tag, string current, bool offered) =>
        Assert.Equal(offered, AppVersion.IsOffered(tag, current));

    // The test build may be a local one (0.0.0-dev) or stamped by the Release workflow, so check that
    // the shown version agrees with whichever it is rather than assume one.
    [Fact]
    public void The_shown_version_matches_how_it_was_built() =>
        Assert.Equal(AppVersion.IsDevelopment, AppVersion.Display.StartsWith("Development build", StringComparison.Ordinal));

    [Fact]
    public async Task Picks_the_newest_offered_release()
    {
        const string repo = "owner/manager";
        static HttpClient Serving(HttpStatusCode status, string body) => new(new Fake(status, body));
        static string Entry(string tag, string? url = null, bool draft = false) =>
            $$"""{"tag_name":"{{tag}}","html_url":"{{url ?? $"https://github.com/{repo}/releases/tag/{tag}"}}","draft":{{(draft ? "true" : "false")}}}""";
        string List(params string[] entries) => "[" + string.Join(",", entries) + "]";
        string releases = List(Entry("v1.1.0-preview"), Entry("v1.0.0"), Entry("v1.2.0-beta"), Entry("v0.9.0"),
            Entry("v2.0.0", draft: true), Entry("v3.0.0", "https://example.com/download"));

        // Stable: the newest stable release. The draft and the foreign link are never offered.
        Assert.Equal("1.0.0", (await AppVersion.CheckAsync(Serving(HttpStatusCode.OK, releases), repo, "0.9.0"))!.Version);
        // Preview: the newest preview, ahead of the stable 1.0.0; the beta line is left out.
        var preview = await AppVersion.CheckAsync(Serving(HttpStatusCode.OK, releases), repo, "0.9.0-preview");
        Assert.Equal(new AppRelease("1.1.0-preview", $"https://github.com/{repo}/releases/tag/v1.1.0-preview"), preview);
        // Already newest.
        Assert.Null(await AppVersion.CheckAsync(Serving(HttpStatusCode.OK, releases), repo, "1.0.0"));
        // Rate-limited, or not a list.
        Assert.Null(await AppVersion.CheckAsync(Serving(HttpStatusCode.Forbidden, "{}"), repo, "0.9.0"));
        Assert.Null(await AppVersion.CheckAsync(Serving(HttpStatusCode.OK, "{}"), repo, "0.9.0"));
        // Development builds don't ask.
        Assert.Null(await AppVersion.CheckAsync(Serving(HttpStatusCode.OK, releases), repo, "0.0.0-dev"));
    }

    private sealed class Fake(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Contains("GladiusModManager", request.Headers.UserAgent.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
