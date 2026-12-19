using System.Net;
using System.Text;
using EbiFetch.Server.Services;
using Xunit;

namespace EbiFetch.Tests;

public sealed class GitReleaseClientTests
{
    [Theory]
    [InlineData("https://github.com/owner/my-mod", "GitHub", "owner/my-mod", "my-mod", null, null)]
    [InlineData("https://github.com/owner/my-mod.git", "GitHub", "owner/my-mod", "my-mod", null, null)]
    [InlineData("https://github.com/owner/my-mod/releases/tag/v1.4.2", "GitHub", "owner/my-mod", "my-mod", "v1.4.2", null)]
    [InlineData("https://github.com/owner/my-mod/releases/download/v1.4.2/MyMod-1.4.2.zip", "GitHub", "owner/my-mod", "my-mod", "v1.4.2", "MyMod-1.4.2.zip")]
    [InlineData("https://gitlab.com/group/sub/cool-mod", "GitLab", "group/sub/cool-mod", "cool-mod", null, null)]
    [InlineData("https://gitlab.com/group/cool-mod/-/releases/v2.0.0", "GitLab", "group/cool-mod", "cool-mod", "v2.0.0", null)]
    [InlineData("https://gitlab.com/group/cool-mod/-/releases/v2.0.0/downloads/CoolMod.7z", "GitLab", "group/cool-mod", "cool-mod", "v2.0.0", "CoolMod.7z")]
    [InlineData("https://git.example.org/team/mod/-/releases/v0.9.1", "GitLab", "team/mod", "mod", "v0.9.1", null)]
    public void TryParseUrl_ParsesGitHubAndGitLabForms(
        string url,
        string expectedProvider,
        string expectedProject,
        string expectedRepo,
        string? expectedTag,
        string? expectedDirectFile)
    {
        Assert.True(GitReleaseClient.TryParseUrl(url, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(expectedProvider, parsed!.Provider.ToString());
        Assert.Equal(expectedProject, parsed.ProjectPath);
        Assert.Equal(expectedRepo, parsed.RepoName);
        Assert.Equal(expectedTag, parsed.Tag);
        Assert.Equal(expectedDirectFile, parsed.DirectFileName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("http://github.com/owner/repo")]
    [InlineData("https://example.com/random/file.zip")]
    [InlineData("https://github.com/owner/repo/releases/download/v1.0.0/readme.txt")]
    public void TryParseUrl_RejectsUnsupportedOrInsecureUrls(string url)
    {
        Assert.False(GitReleaseClient.TryParseUrl(url, out _));
    }

    [Fact]
    public async Task LookupAsync_DirectGitHubReleaseAsset_ReturnsImmediatelyWithoutApiCall()
    {
        bool called = false;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            called = true;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }));
        using var client = new GitReleaseClient(http);

        var lookup = await client.LookupAsync("https://github.com/apfaffman/SPT-EbiFetch/releases/download/v1.2.0/EbiFetch-v1.2.0.zip");

        Assert.False(called);
        Assert.Equal("GitHub", lookup.Provider);
        Assert.Equal("spt-ebifetch", lookup.SuggestedModId);
        Assert.Single(lookup.Assets);
        Assert.Equal("EbiFetch-v1.2.0.zip", lookup.Assets[0].FileName);
        Assert.Equal("1.2.0", lookup.Assets[0].NormalizedVersion);
        Assert.Equal("https://github.com/apfaffman/SPT-EbiFetch/releases/tag/v1.2.0", lookup.Assets[0].ReleaseUrl);
    }

    [Fact]
    public async Task LookupAsync_GitHubRepo_FiltersNonArchiveAssetsAndSkipsDrafts()
    {
        const string json = """
        [
          {
            "tag_name": "v2.0.0-draft",
            "name": "Draft",
            "draft": true,
            "assets": [
              { "name": "Draft.zip", "size": 100, "browser_download_url": "https://github.com/o/r/releases/download/v2.0.0-draft/Draft.zip" }
            ]
          },
          {
            "tag_name": "v1.5.0",
            "name": "Release 1.5.0",
            "html_url": "https://github.com/o/r/releases/tag/v1.5.0",
            "draft": false,
            "assets": [
              { "name": "SHA256SUMS.txt", "size": 64, "browser_download_url": "https://github.com/o/r/releases/download/v1.5.0/SHA256SUMS.txt" },
              { "name": "MyMod-1.5.0.7z", "size": 4096, "browser_download_url": "https://github.com/o/r/releases/download/v1.5.0/MyMod-1.5.0.7z" }
            ]
          }
        ]
        """;

        string? requestedUri = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            requestedUri = req.RequestUri!.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }));
        using var client = new GitReleaseClient(http, gitHubApiOverride: "http://127.0.0.1:9999");

        var lookup = await client.LookupAsync("https://github.com/o/r");

        Assert.Equal("http://127.0.0.1:9999/repos/o/r/releases?per_page=10", requestedUri);
        Assert.Equal("GitHub", lookup.Provider);
        Assert.Single(lookup.Assets);
        Assert.Equal("MyMod-1.5.0.7z", lookup.Assets[0].FileName);
        Assert.Equal("1.5.0", lookup.Assets[0].NormalizedVersion);
        Assert.Equal(4096, lookup.Assets[0].Size);
    }

    [Fact]
    public async Task LookupAsync_GitLabProject_ResolvesAssetLinksAndMarkdownUploads()
    {
        const string json = """
        [
          {
            "tag_name": "v3.1.0",
            "name": "3.1.0",
            "description": "Download [archive](/uploads/abc123/ExtraPack.7z) or [evil](http://127.0.0.1:8080/internal.zip).",
            "_links": { "self": "https://gitlab.com/grp/sub/my-mod/-/releases/v3.1.0" },
            "assets": {
              "links": [
                { "name": "MainMod.zip", "direct_asset_url": "https://gitlab.com/grp/sub/my-mod/-/releases/v3.1.0/downloads/MainMod.zip" },
                { "name": "LocalEvil.zip", "direct_asset_url": "http://127.0.0.1:8080/evil.zip" },
                { "name": "Docs", "url": "https://gitlab.com/grp/sub/my-mod/-/blob/main/README.md" }
              ]
            }
          }
        ]
        """;

        string? requestedUri = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            requestedUri = req.RequestUri!.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }));
        using var client = new GitReleaseClient(http, gitLabApiOverride: "http://127.0.0.1:9998/api/v4");

        var lookup = await client.LookupAsync("https://gitlab.com/grp/sub/my-mod");

        Assert.Equal("http://127.0.0.1:9998/api/v4/projects/grp%2Fsub%2Fmy-mod/releases?per_page=10", requestedUri);
        Assert.Equal("GitLab", lookup.Provider);
        Assert.Equal(2, lookup.Assets.Count);
        Assert.Equal("MainMod.zip", lookup.Assets[0].FileName);
        Assert.Equal("ExtraPack.7z", lookup.Assets[1].FileName);
        Assert.Equal("https://gitlab.com/grp/sub/my-mod/uploads/abc123/ExtraPack.7z", lookup.Assets[1].DownloadUrl);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
