using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EbiFetch.Tests;

public sealed class ForgeClientTests
{
    [Theory]
    [InlineData("2441", true, 2441)]
    [InlineData("https://sp-mod.com/mod/2441/narconet-mod-sync", true, 2441)]
    [InlineData("https://sp-mod.com/mod/download/2441/narconet-mod-sync/1.9.5", true, 2441)]
    [InlineData("https://forge.sp-tarkov.com/mod/123/legacy-mod", true, 123)]
    [InlineData("https://example.com/mod/2441/not-forge", false, 0)]
    [InlineData("not-a-number", false, 0)]
    public void TryParseModId_HandlesSupportedFormats(string input, bool expectedOk, int expectedId)
    {
        bool ok = ForgeClient.TryParseModId(input, out int id);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedId, id);
    }

    [Fact]
    public async Task CheckUpdates_HandlesUpdatesCacheFallbackAndRetryAfter()
    {
        int calls = 0;
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            string path = req.RequestUri!.PathAndQuery;

            if (calls == 1)
            {
                var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
                return rateLimited;
            }

            if (path.StartsWith("/api/v0/mods/updates", StringComparison.Ordinal))
            {
                const string json = """
                {
                  "success": true,
                  "data": {
                    "updates": [
                      {
                        "current_version": { "mod_id": 100, "name": "Alpha", "slug": "alpha", "version": "1.0.0" },
                        "recommended_version": { "mod_id": 100, "version": "1.2.0", "link": "https://sp-mod.com/mod/download/100/alpha/1.2.0" },
                        "update_reason": "newer"
                      }
                    ],
                    "up_to_date": [
                      { "mod_id": 200, "name": "Beta", "slug": "beta", "version": "2.0.0" }
                    ],
                    "incompatible_with_spt": [
                      { "mod_id": 300, "name": "Gamma", "slug": "gamma", "version": "1.0.0", "reason": "no_version_for_spt" }
                    ]
                  }
                }
                """;
                return JsonResponse(json);
            }

            if (path.StartsWith("/api/v0/mod/300", StringComparison.Ordinal))
            {
                const string modJson = """
                {
                  "success": true,
                  "data": {
                    "id": 300,
                    "name": "Gamma",
                    "slug": "gamma",
                    "teaser": "Same minor fallback mod",
                    "versions": [
                      { "id": 1, "version": "1.0.0", "link": "https://sp-mod.com/dl/300/1.0.0", "spt_versions": ["4.1.3"] },
                      { "id": 2, "version": "1.1.0", "link": "https://sp-mod.com/dl/300/1.1.0", "spt_versions": ["4.1.5"] }
                    ]
                  }
                }
                """;
                return JsonResponse(modJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0",
            "https://sp-mod.com",
            http,
            http,
            TimeSpan.Zero,
            NullLogger<ForgeClient>.Instance);

        var mods = new Dictionary<string, ModEntry>
        {
            ["100"] = new() { Name = "Alpha", ForgeId = 100, Version = "1.0.0" },
            ["200"] = new() { Name = "Beta", ForgeId = 200, Version = "2.0.0" },
            ["300"] = new() { Name = "Gamma", ForgeId = 300, Version = "1.0.0" }
        };

        var result = await client.CheckUpdatesAsync(mods, "4.1.6");

        Assert.Equal("update", result["100"].Status);
        Assert.Equal("1.2.0", result["100"].LatestVersion);
        Assert.Equal("up_to_date", result["200"].Status);
        // Promoted via same-minor 4.1.x fallback!
        Assert.Equal("update", result["300"].Status);
        Assert.Equal("1.1.0", result["300"].LatestVersion);
        Assert.Equal("4.1.5", result["300"].FallbackSptTarget);
        Assert.Equal(3, calls); // 1x 429 + 1x /mods/updates + 1x /mod/300 fallback

        // Cached call makes zero extra HTTP requests
        var cached = await client.CheckUpdatesAsync(mods, "4.1.6");
        Assert.Equal(3, calls);
        Assert.Equal("1.2.0", cached["100"].LatestVersion);
    }

    [Fact]
    public async Task GetModAsync_HandlesNullAndStringContentLength()
    {
        const string modJson = """
        {
          "success": true,
          "data": {
            "id": 1745,
            "name": "Discarder",
            "slug": "discarder",
            "versions": [
              { "id": 1, "version": "5.0.0", "link": "https://sp-mod.com/dl/1745/5.0.0", "content_length": 12345 },
              { "id": 2, "version": "4.0.0", "link": "https://sp-mod.com/dl/1745/4.0.0", "content_length": "4096" },
              { "id": 3, "version": "3.0.0", "link": "https://sp-mod.com/dl/1745/3.0.0", "content_length": null }
            ]
          }
        }
        """;

        using var http = new HttpClient(new StubHttpHandler(_ => JsonResponse(modJson)));
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var info = await client.GetModAsync(1745);

        Assert.Equal("Discarder", info.Name);
        Assert.Equal(3, info.Versions.Count);
        Assert.Equal(12345, info.Versions[0].ContentLength);
        Assert.Equal(4096, info.Versions[1].ContentLength);
        Assert.Equal(0, info.Versions[2].ContentLength);
    }

    [Fact]
    public async Task DownloadArchive_RejectsInsecureRemoteHttp()
    {
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.DownloadArchiveAsync("http://sp-mod.com/mod.zip", Path.GetTempPath()));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
