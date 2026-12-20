using System.Net;
using System.Text;
using System.Text.Json;
using EbiFetch.Server.Services;
using EbiFetch.Server.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SPTarkov.Server.Core.Models.Common;
using Xunit;

namespace EbiFetch.Tests;

public sealed class SptReleaseServiceTests
{
    private const string Valid417ReleaseJson = """
    {
      "tag_name": "4.1.7",
      "name": "SPT 4.1.7 (40743)",
      "draft": false,
      "prerelease": false,
      "assets": [
        {
          "name": "SPT-4.1.7-40743-2ef1a5a.7z",
          "size": 165529399,
          "digest": "sha256:53358b00180c499797de1b79aff8825605f728d540ac9ee2a5127bac75043951",
          "browser_download_url": "https://github.com/SP-Tushonka/build/releases/download/4.1.7/SPT-4.1.7-40743-2ef1a5a.7z"
        }
      ]
    }
    """;

    [Fact]
    public async Task GetReleaseAsync_ParsesValidReleaseAndCachesWithinTtl()
    {
        int calls = 0;
        DateTimeOffset now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        using var http = new HttpClient(new StubHandler(req =>
        {
            calls++;
            Assert.Equal("http://127.0.0.1:9999/tags/4.1.7", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Valid417ReleaseJson, Encoding.UTF8, "application/json")
            };
        }));

        using var svc = new SptReleaseService(
            http,
            tagApiBase: "http://127.0.0.1:9999/tags",
            clock: () => now);

        var first = await svc.GetReleaseAsync("4.1.7");
        var second = await svc.GetReleaseAsync("v4.1.7");

        Assert.NotNull(first);
        Assert.Equal("4.1.7", first!.Version);
        Assert.Equal("40743", first.EftBuild);
        Assert.Equal("SPT-4.1.7-40743-2ef1a5a.7z", first.FileName);
        Assert.Equal(165529399, first.Size);
        Assert.Equal("53358b00180c499797de1b79aff8825605f728d540ac9ee2a5127bac75043951", first.Sha256);
        Assert.Equal(first, second);
        Assert.Equal(1, calls);

        // Advance past 6h TTL and confirm refresh.
        now = now.AddHours(7);
        var third = await svc.GetReleaseAsync("4.1.7");
        Assert.NotNull(third);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("../4.1.7")]
    [InlineData("4.1.7-beta.1")]
    public async Task GetReleaseAsync_RejectsInvalidVersionStringsWithoutCallingHttp(string version)
    {
        int calls = 0;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var svc = new SptReleaseService(http, tagApiBase: "http://127.0.0.1:9999/tags");

        var result = await svc.GetReleaseAsync(version);

        Assert.Null(result);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task GetReleaseAsync_RejectsUntrustedUrlOrMissingDigestOrDraft()
    {
        const string badJson = """
        {
          "tag_name": "4.1.7",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "SPT-4.1.7-40743-2ef1a5a.7z",
              "size": 1000,
              "digest": "sha256:53358b00180c499797de1b79aff8825605f728d540ac9ee2a5127bac75043951",
              "browser_download_url": "https://evil.example.com/SPT-4.1.7-40743-2ef1a5a.7z"
            },
            {
              "name": "SPT-4.1.7-40743-2ef1a5a.7z",
              "size": 1000,
              "digest": "",
              "browser_download_url": "https://github.com/SP-Tushonka/build/releases/download/4.1.7/SPT-4.1.7-40743-2ef1a5a.7z"
            }
          ]
        }
        """;

        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(badJson, Encoding.UTF8, "application/json")
        }));
        using var svc = new SptReleaseService(http, tagApiBase: "http://127.0.0.1:9999/tags");

        Assert.Null(await svc.GetReleaseAsync("4.1.7"));
    }

    [Fact]
    public async Task HealthEndpoint_IncludesSptReleaseMetadata()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ebifetch-health-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch"));
        try
        {
            var paths = new ServerPathService(
                tempRoot,
                Path.Combine(tempRoot, "SPT_Runtime"),
                Path.Combine(tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch"));
            var store = new ManifestStore(paths, NullLogger<ManifestStore>.Instance);
            await store.LoadAsync();
            var configService = new ServerConfigService(paths, NullLogger<ServerConfigService>.Instance);
            var logStore = new LogStoreService(paths, configService, NullLogger<LogStoreService>.Instance);

            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Valid417ReleaseJson, Encoding.UTF8, "application/json")
            }));
            using var releaseSvc = new SptReleaseService(http, tagApiBase: "http://127.0.0.1:9999/tags");

            var listener = new EbiFetchHttpListener(
                paths,
                store,
                logStore,
                configService,
                _ => true,
                () => "4.1.7",
                NullLogger<EbiFetchHttpListener>.Instance,
                sptReleaseService: releaseSvc);

            var ctx = new DefaultHttpContext();
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Path = "/ebifetch/api/health";
            ctx.Response.Body = new MemoryStream();

            await listener.HandleAsync(new MongoId("660000000000000000000001"), ctx);

            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
            ctx.Response.Body.Position = 0;
            using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
            Assert.Equal("4.1.7", doc.RootElement.GetProperty("sptVersion").GetString());
            var rel = doc.RootElement.GetProperty("sptRelease");
            Assert.Equal("4.1.7", rel.GetProperty("version").GetString());
            Assert.Equal("40743", rel.GetProperty("eftBuild").GetString());
            Assert.Equal("53358b00180c499797de1b79aff8825605f728d540ac9ee2a5127bac75043951", rel.GetProperty("sha256").GetString());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
