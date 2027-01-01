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
    public void SelectBestVersion_PrefersMatchingSptReleaseWhenVersionStringsCollide()
    {
        // Reproduces mods like I'm Not Festive (3244) with two distinct 1.1.0 releases (4.1.x vs 5.0.0).
        var v41 = new ForgeModVersion(
            Id: 1001,
            Version: "1.1.0",
            DownloadUrl: "https://example.test/im-not-festive-4.1.zip",
            ContentLength: 1000,
            SptVersionConstraint: ">=4.1.0 <5.0.0",
            FikaCompatibility: "compatible",
            SptVersions: ["4.1.0", "4.1.6", "4.1.7"],
            PublishedAt: "2026-09-01T00:00:00Z");
        var v50 = new ForgeModVersion(
            Id: 1002,
            Version: "1.1.0",
            DownloadUrl: "https://example.test/im-not-festive-5.0.zip",
            ContentLength: 1000,
            SptVersionConstraint: "~5.0.0",
            FikaCompatibility: "compatible",
            SptVersions: ["5.0.0"],
            PublishedAt: "2026-12-20T00:00:00Z");

        var versions = new[] { v41, v50 };

        // SPT 5.0.0 server must pick the 5.0.0 release (both default lookup and preferredVersion="1.1.0")
        Assert.Equal(1002, ForgeClient.SelectBestVersion(versions, "5.0.0")!.Id);
        Assert.Equal(1002, ForgeClient.SelectBestVersion(versions, "5.0.0", preferredVersion: "1.1.0")!.Id);

        // SPT 4.1.7 server must pick the 4.1.x release
        Assert.Equal(1001, ForgeClient.SelectBestVersion(versions, "4.1.7")!.Id);
        Assert.Equal(1001, ForgeClient.SelectBestVersion(versions, "4.1.7", preferredVersion: "1.1.0")!.Id);

        // Backup import from 4.1 with preferredVersion="1.0.0" on SPT 5.0.0 upgrades to compatible 5.0.0 release
        var v41Old = v41 with { Id = 999, Version = "1.0.0" };
        Assert.Equal(1002, ForgeClient.SelectBestVersion([v41Old, v41, v50], "5.0.0", preferredVersion: "1.0.0")!.Id);

        // Constraint-only fallback (when SptVersions list is empty) must not confuse "<5.0.0" with SPT 5.0.0
        var v41ConstraintOnly = v41 with { SptVersions = [] };
        var v50ConstraintOnly = v50 with { SptVersions = [] };
        Assert.Equal(1002, ForgeClient.SelectBestVersion([v41ConstraintOnly, v50ConstraintOnly], "5.0.0")!.Id);
        Assert.Equal(1001, ForgeClient.SelectBestVersion([v41ConstraintOnly, v50ConstraintOnly], "4.1.7")!.Id);
    }

    [Fact]
    public async Task GetModAsync_ExpandsMultiBuildVersionsAndSelectsMatchingSptBuildLink()
    {
        const string json = """
        {
          "success": true,
          "data": {
            "id": 3244,
            "guid": "com.fums.imnotfestive",
            "name": "I'm Not Festive",
            "slug": "im-not-festive",
            "detail_url": "https://sp-mod.com/mod/3244/im-not-festive",
            "versions": [
              {
                "id": 16521,
                "version": "1.1.0",
                "link": "https://sp-mod.com/mod/download/3244/im-not-festive/1.1.0",
                "content_length": 10164,
                "spt_version_constraint": "~4.1 || ~5.0.0",
                "fika_compatibility": "compatible",
                "published_at": "2026-11-07T02:57:00.000000Z",
                "builds": [
                  {
                    "id": 15846,
                    "link": "https://sp-mod.com/mod/download/3244/im-not-festive/1.1.0/15846",
                    "content_length": 10164,
                    "spt_version_constraint": "~4.1"
                  },
                  {
                    "id": 33100,
                    "link": "https://sp-mod.com/mod/download/3244/im-not-festive/1.1.0/33100",
                    "content_length": 10066,
                    "spt_version_constraint": "~5.0.0"
                  }
                ]
              }
            ]
          }
        }
        """;

        using var http = new HttpClient(new StubHttpHandler(_ => JsonResponse(json)));
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var mod = await client.GetModAsync(3244);
        Assert.Equal(2, mod.Versions.Count);

        var best50 = ForgeClient.SelectBestVersion(mod.Versions, "5.0.0", preferredVersion: "1.1.0");
        Assert.NotNull(best50);
        Assert.Equal(33100, best50!.Id);
        Assert.Equal("https://sp-mod.com/mod/download/3244/im-not-festive/1.1.0/33100", best50.DownloadUrl);
        Assert.Equal("~5.0.0", best50.SptVersionConstraint);

        var best41 = ForgeClient.SelectBestVersion(mod.Versions, "4.1.7", preferredVersion: "1.1.0");
        Assert.NotNull(best41);
        Assert.Equal(15846, best41!.Id);
        Assert.Equal("https://sp-mod.com/mod/download/3244/im-not-festive/1.1.0/15846", best41.DownloadUrl);
        Assert.Equal("~4.1", best41.SptVersionConstraint);
    }

    [Fact]
    public async Task CheckUpdates_FormatsBlockingModDetailsForBlockedUpdates()
    {
        const string json = """
        {
          "success": true,
          "data": {
            "updates": [],
            "up_to_date": [],
            "incompatible_with_spt": [],
            "blocked_updates": [
              {
                "current_version": { "mod_id": 1342, "name": "UI Fixes", "slug": "ui-fixes", "version": "7.0.0" },
                "latest_version": { "id": 18713, "version": "7.0.1", "spt_versions": ["5.0.1", "5.0.0"] },
                "block_reason": "dependency_constraint_violation",
                "blocking_mods": [
                  {
                    "mod_id": 1745,
                    "mod_guid": "com.tyfon.discarder",
                    "mod_name": "Discarder",
                    "current_version": "6.0.0",
                    "constraint": "~6",
                    "incompatible_with": "7.0.1"
                  }
                ]
              }
            ]
          }
        }
        """;

        using var http = new HttpClient(new StubHttpHandler(_ => JsonResponse(json)));
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var mods = new Dictionary<string, ModEntry>
        {
            ["1342"] = new ModEntry { Name = "UI Fixes", Version = "7.0.0", ForgeId = 1342 }
        };

        var result = await client.CheckUpdatesAsync(mods, "5.0.1", forceRefresh: true);
        Assert.True(result.TryGetValue("1342", out var status));
        Assert.Equal("blocked", status!.Status);
        Assert.Equal("7.0.1", status.LatestVersion);
        Assert.Contains("Blocked by Discarder 6.0.0", status.Reason);
        Assert.Contains("requires ~6", status.Reason);
        Assert.Contains("incompatible with 7.0.1", status.Reason);
        Assert.Contains("dependency_constraint_violation", status.Reason);
    }

    [Fact]
    public async Task CheckUpdates_EnrichesMissingDependencyReasonWhenInstalledDepLacksSptTag()
    {
        var handler = new StubHttpHandler(req =>
        {
            string path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/v0/mods/updates", StringComparison.Ordinal))
            {
                const string updatesJson = """
                {
                  "success": true,
                  "data": {
                    "updates": [],
                    "up_to_date": [],
                    "incompatible_with_spt": [],
                    "blocked_updates": [
                      {
                        "current_version": { "mod_id": 2681, "name": "Manimal's Ammo Loading Animations", "version": "3.0.0" },
                        "latest_version": { "id": 18398, "version": "3.1.0", "spt_versions": ["4.1.7"] },
                        "block_reason": "missing_dependency"
                      }
                    ]
                  }
                }
                """;
                return JsonResponse(updatesJson);
            }

            if (path.StartsWith("/api/v0/mods/dependencies", StringComparison.Ordinal))
            {
                const string depsJson = """
                {
                  "success": true,
                  "data": {
                    "2681:3.1.0": [
                      { "id": 1426, "name": "UnityToolkit", "slug": "unitytoolkit", "latest_compatible_version": null, "dependencies": [] },
                      { "id": 2112, "name": "Continuous Load Ammo", "slug": "continuous-load-ammo", "latest_compatible_version": { "id": 14910, "version": "1.2.0", "link": "https://sp-mod.com/dl/2112" }, "dependencies": [] }
                    ]
                  }
                }
                """;
                return JsonResponse(depsJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var mods = new Dictionary<string, ModEntry>
        {
            ["2681"] = new ModEntry { Name = "Manimal's Ammo Loading Animations", Version = "3.0.0", ForgeId = 2681 },
            ["1426"] = new ModEntry { Name = "UnityToolkit", Version = "2.0.3", ForgeId = 1426 },
            ["2112"] = new ModEntry { Name = "Continuous Load Ammo", Version = "1.2.0", ForgeId = 2112 }
        };

        var result = await client.CheckUpdatesAsync(mods, "4.1.7", forceRefresh: true);
        Assert.True(result.TryGetValue("2681", out var status));
        Assert.Equal("blocked", status!.Status);
        Assert.Contains("UnityToolkit (#1426)", status.Reason);
        Assert.Contains("SPT 4.1.7", status.Reason);
    }

    [Fact]
    public async Task CheckUpdates_HandlesUpdatesCacheAndSameMinorFallback()
    {
        int calls = 0;
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            string path = req.RequestUri!.PathAndQuery;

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
        Assert.Equal(2, calls); // 1x /mods/updates + 1x /mod/300 fallback

        // Cached call makes zero extra HTTP requests
        var cached = await client.CheckUpdatesAsync(mods, "4.1.6");
        Assert.Equal(2, calls);
        Assert.Equal("1.2.0", cached["100"].LatestVersion);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task GetJson_StopsImmediatelyAndTripsCircuitBreakerOn429And403(HttpStatusCode statusCode)
    {
        int calls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            calls++;
            var resp = new HttpResponseMessage(statusCode);
            if (statusCode == HttpStatusCode.TooManyRequests)
            {
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
            }
            return resp;
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var ex1 = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetModAsync(100));
        Assert.Contains(((int)statusCode).ToString(), ex1.Message);
        Assert.Equal(1, calls); // Never retries

        // Circuit breaker blocks subsequent requests without hitting the network.
        var ex2 = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetModAsync(200));
        Assert.Contains("paused", ex2.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetModAsync_CachesResponseRespectingCacheControlAndSortsUpdatesQuery()
    {
        int modCalls = 0;
        int noStoreCalls = 0;
        string? seenUpdatesQuery = null;

        var handler = new StubHttpHandler(req =>
        {
            string path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/v0/mod/101", StringComparison.Ordinal))
            {
                modCalls++;
                var resp = JsonResponse("""{"success":true,"data":{"id":101,"name":"CachedMod","slug":"cached","versions":[]}}""");
                resp.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(15) };
                return resp;
            }

            if (path.StartsWith("/api/v0/mod/102", StringComparison.Ordinal))
            {
                noStoreCalls++;
                var resp = JsonResponse("""{"success":true,"data":{"id":102,"name":"NoStoreMod","slug":"nostore","versions":[]}}""");
                resp.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                return resp;
            }

            if (path.StartsWith("/api/v0/mods/updates", StringComparison.Ordinal))
            {
                seenUpdatesQuery = Uri.UnescapeDataString(path);
                return JsonResponse("""{"success":true,"data":{"updates":[],"up_to_date":[],"blocked_updates":[],"incompatible_with_spt":[]}}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var m1 = await client.GetModAsync(101);
        var m2 = await client.GetModAsync(101);
        Assert.Equal("CachedMod", m1.Name);
        Assert.Equal("CachedMod", m2.Name);
        Assert.Equal(1, modCalls);

        await client.GetModAsync(102);
        await client.GetModAsync(102);
        Assert.Equal(2, noStoreCalls);

        var mods = new Dictionary<string, ModEntry>
        {
            ["900"] = new() { Name = "Zeta", ForgeId = 900, Version = "1.0.0" },
            ["100"] = new() { Name = "Alpha", ForgeId = 100, Version = "2.0.0" },
            ["500"] = new() { Name = "Mid", ForgeId = 500, Version = "1.5.0" }
        };
        await client.CheckUpdatesAsync(mods, "5.0.1", forceRefresh: true);
        Assert.NotNull(seenUpdatesQuery);
        Assert.Contains("mods=100:2.0.0,500:1.5.0,900:1.0.0", seenUpdatesQuery);
    }

    [Fact]
    public async Task CheckUpdates_BatchesFallbackAndMissingDependencyLookups()
    {
        int modsBatchCalls = 0;
        int depsBatchCalls = 0;
        string? seenModsQuery = null;
        string? seenDepsQuery = null;

        var handler = new StubHttpHandler(req =>
        {
            string path = Uri.UnescapeDataString(req.RequestUri!.PathAndQuery);
            if (path.StartsWith("/api/v0/mods/updates", StringComparison.Ordinal))
            {
                const string updatesJson = """
                {
                  "success": true,
                  "data": {
                    "updates": [],
                    "up_to_date": [],
                    "incompatible_with_spt": [
                      { "mod_id": 400, "name": "Delta", "slug": "delta", "version": "1.0.0", "reason": "no_version_for_spt" },
                      { "mod_id": 300, "name": "Gamma", "slug": "gamma", "version": "1.0.0", "reason": "no_version_for_spt" }
                    ],
                    "blocked_updates": [
                      {
                        "current_version": { "mod_id": 600, "name": "Mod600", "slug": "mod600", "version": "1.0.0" },
                        "latest_version": { "version": "1.2.0" },
                        "block_reason": "missing_dependency"
                      },
                      {
                        "current_version": { "mod_id": 500, "name": "Mod500", "slug": "mod500", "version": "1.0.0" },
                        "latest_version": { "version": "2.0.0" },
                        "block_reason": "missing_dependency"
                      }
                    ]
                  }
                }
                """;
                return JsonResponse(updatesJson);
            }

            if (path.StartsWith("/api/v0/mods?filter[id]=", StringComparison.Ordinal))
            {
                modsBatchCalls++;
                seenModsQuery = path;
                const string modsJson = """
                {
                  "success": true,
                  "data": [
                    {
                      "id": 300, "name": "Gamma", "slug": "gamma",
                      "versions": [{ "id": 1, "version": "1.1.0", "link": "https://sp-mod.com/dl/300/1.1.0", "spt_version_constraint": "~5.0.0" }]
                    },
                    {
                      "id": 400, "name": "Delta", "slug": "delta",
                      "versions": [{ "id": 2, "version": "1.0.0", "link": "https://sp-mod.com/dl/400/1.0.0", "spt_version_constraint": "~5.0.0" }]
                    }
                  ]
                }
                """;
                return JsonResponse(modsJson);
            }

            if (path.StartsWith("/api/v0/mods/dependencies", StringComparison.Ordinal))
            {
                depsBatchCalls++;
                seenDepsQuery = path;
                const string depsJson = """
                {
                  "success": true,
                  "data": {
                    "500:2.0.0": [{ "id": 999, "name": "ReqLib", "slug": "reqlib", "dependencies": [] }],
                    "600:1.2.0": [{ "id": 998, "name": "OtherLib", "slug": "otherlib", "dependencies": [] }]
                  }
                }
                """;
                return JsonResponse(depsJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var mods = new Dictionary<string, ModEntry>
        {
            ["300"] = new() { Name = "Gamma", ForgeId = 300, Version = "1.0.0" },
            ["400"] = new() { Name = "Delta", ForgeId = 400, Version = "1.0.0" },
            ["500"] = new() { Name = "Mod500", ForgeId = 500, Version = "1.0.0" },
            ["600"] = new() { Name = "Mod600", ForgeId = 600, Version = "1.0.0" }
        };

        var result = await client.CheckUpdatesAsync(mods, "5.0.1", forceRefresh: true);

        Assert.Equal(1, modsBatchCalls);
        Assert.Equal(1, depsBatchCalls);
        Assert.Contains("filter[id]=300,400", seenModsQuery);
        Assert.Contains("mods=500:2.0.0,600:1.2.0", seenDepsQuery);
        Assert.Equal("update", result["300"].Status);
        Assert.Equal("1.1.0", result["300"].LatestVersion);
        Assert.Equal("up_to_date", result["400"].Status);
        Assert.Contains("ReqLib (#999)", result["500"].Reason);
        Assert.Contains("OtherLib (#998)", result["600"].Reason);
        Assert.Null(client.ActiveRateLimitWarning);
    }

    [Fact]
    public async Task CheckUpdates_ExposesRateLimitWarningOnMidCheck429()
    {
        int calls = 0;
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            string path = req.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/v0/mods/updates", StringComparison.Ordinal))
            {
                const string updatesJson = """
                {
                  "success": true,
                  "data": {
                    "updates": [],
                    "up_to_date": [],
                    "blocked_updates": [],
                    "incompatible_with_spt": [
                      { "mod_id": 300, "name": "Gamma", "slug": "gamma", "version": "1.0.0", "reason": "no_version_for_spt" },
                      { "mod_id": 400, "name": "Delta", "slug": "delta", "version": "1.0.0", "reason": "no_version_for_spt" }
                    ]
                  }
                }
                """;
                return JsonResponse(updatesJson);
            }

            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var mods = new Dictionary<string, ModEntry>
        {
            ["300"] = new() { Name = "Gamma", ForgeId = 300, Version = "1.0.0" },
            ["400"] = new() { Name = "Delta", ForgeId = 400, Version = "1.0.0" }
        };

        var result = await client.CheckUpdatesAsync(mods, "5.0.1", forceRefresh: true);
        Assert.Equal("incompatible", result["300"].Status);
        Assert.NotNull(client.ActiveRateLimitWarning);
        Assert.Contains("429", client.ActiveRateLimitWarning);
        Assert.Equal(2, calls);

        // Forced follow-up hits the circuit breaker immediately without sending any HTTP request.
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CheckUpdatesAsync(mods, "5.0.1", forceRefresh: true));
        Assert.Equal(2, calls);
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
    public async Task CheckUpdates_PopulatesBlockedReasonAndDownloadUrl()
    {
        const string updatesJson = """
        {
          "success": true,
          "data": {
            "updates": [],
            "up_to_date": [],
            "blocked_updates": [
              {
                "current_version": { "mod_id": 500, "name": "ModA", "slug": "mod-a", "version": "1.0.0" },
                "latest_version": { "version": "2.0.0", "link": "https://sp-mod.com/dl/500/2.0.0" },
                "block_reason": "major_version_change"
              },
              {
                "current_version": { "mod_id": 501, "name": "ModB", "slug": "mod-b", "version": "1.0.0" },
                "latest_version": { "version": "1.5.0" },
                "block_reason": "dependency_conflict"
              }
            ],
            "incompatible_with_spt": []
          }
        }
        """;

        using var http = new HttpClient(new StubHttpHandler(_ => JsonResponse(updatesJson)));
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var mods = new Dictionary<string, ModEntry>
        {
            ["500"] = new() { Name = "ModA", ForgeId = 500, Version = "1.0.0" },
            ["501"] = new() { Name = "ModB", ForgeId = 501, Version = "1.0.0" }
        };

        var result = await client.CheckUpdatesAsync(mods, "4.0.0");

        Assert.Equal("blocked", result["500"].Status);
        Assert.Equal("2.0.0", result["500"].LatestVersion);
        Assert.Equal("https://sp-mod.com/dl/500/2.0.0", result["500"].DownloadUrl);
        Assert.Equal("major_version_change", result["500"].Reason);

        Assert.Equal("blocked", result["501"].Status);
        Assert.Equal("1.5.0", result["501"].LatestVersion);
        Assert.Equal("https://sp-mod.com/mod/download/501/mod-b/1.5.0", result["501"].DownloadUrl);
        Assert.Equal("dependency_conflict", result["501"].Reason);
    }

    [Fact]
    public async Task AddonParsing_Lookup_Discovery_AndUpdateCheck()
    {
        Assert.True(ForgeClient.TryParseForgeResource("https://sp-mod.com/addon/243/bot-traversal-fikasync", out int id1, out bool isAddon1));
        Assert.Equal(243, id1);
        Assert.True(isAddon1);

        Assert.True(ForgeClient.TryParseForgeResource("addon-243", out int id2, out bool isAddon2));
        Assert.Equal(243, id2);
        Assert.True(isAddon2);

        Assert.True(ForgeClient.TryParseForgeResource("https://sp-mod.com/mod/3312/bot-traversal", out int id3, out bool isAddon3));
        Assert.Equal(3312, id3);
        Assert.False(isAddon3);

        const string addonJson = """
        {
          "success": true,
          "data": {
            "id": 243,
            "mod_id": 3312,
            "name": "Bot Traversal FikaSync",
            "slug": "bot-traversal-fikasync",
            "teaser": "For Fika and Headless users.",
            "detail_url": "https://sp-mod.com/addon/243/bot-traversal-fikasync",
            "versions": [
              {
                "id": 512,
                "version": "2.0.1",
                "link": "https://sp-mod.com/addon/download/243/bot-traversal-fikasync/2.0.1",
                "content_length": 4324,
                "mod_version_constraint": "~2.0.1"
              }
            ]
          }
        }
        """;

        const string addonsListJson = """
        {
          "success": true,
          "data": [
            {
              "id": 243,
              "mod_id": 3312,
              "name": "Bot Traversal FikaSync",
              "slug": "bot-traversal-fikasync",
              "teaser": "For Fika and Headless users.",
              "detail_url": "https://sp-mod.com/addon/243/bot-traversal-fikasync",
              "versions": [
                {
                  "id": 512,
                  "version": "2.0.1",
                  "link": "https://sp-mod.com/addon/download/243/bot-traversal-fikasync/2.0.1",
                  "content_length": 4324,
                  "mod_version_constraint": "~2.0.1"
                }
              ]
            }
          ]
        }
        """;

        bool hitModsUpdates = false;
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            string pq = req.RequestUri!.PathAndQuery;
            if (pq.Contains("/mods/updates", StringComparison.Ordinal))
            {
                hitModsUpdates = true;
                return JsonResponse("""{"success":true,"data":{"updates":[],"up_to_date":[],"blocked_updates":[],"incompatible_with_spt":[]}}""");
            }
            if (pq.Contains("/addon/243?", StringComparison.Ordinal))
            {
                return JsonResponse(addonJson);
            }
            if (pq.Contains("/addons?filter%5Bmod_id%5D=3312", StringComparison.Ordinal))
            {
                return JsonResponse(addonsListJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var addons = await client.GetAddonsForModAsync(3312);
        Assert.Single(addons);
        Assert.True(addons[0].IsAddon);
        Assert.Equal("addon-243", addons[0].CanonicalModId);
        Assert.Equal(3312, addons[0].ParentModId);
        Assert.Equal("Mod ~2.0.1", addons[0].Versions[0].SptVersionConstraint);

        var updates = await client.CheckUpdatesAsync(new Dictionary<string, ModEntry>
        {
            ["addon-243"] = new()
            {
                Name = "Bot Traversal FikaSync",
                Version = "2.0.0",
                ForgeUrl = "https://sp-mod.com/addon/243/bot-traversal-fikasync"
            }
        }, "4.1.6");

        Assert.False(hitModsUpdates); // Addons must not collide with /mods/updates mod IDs!
        Assert.Equal("update", updates["addon-243"].Status);
        Assert.Equal("2.0.1", updates["addon-243"].LatestVersion);
        Assert.Equal("https://sp-mod.com/addon/download/243/bot-traversal-fikasync/2.0.1", updates["addon-243"].DownloadUrl);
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

    [Fact]
    public async Task GetDependenciesAsync_FlattensAndDeduplicatesTransitiveDependencies()
    {
        const string depsJson = """
        {
          "success": true,
          "data": {
            "3340:0.4.6": [
              {
                "id": 2512,
                "guid": "com.wtt.contentbackport",
                "name": "WTT - Content Backport",
                "slug": "wtt-content-backport",
                "conflict": false,
                "latest_compatible_version": {
                  "id": 15862,
                  "version": "2.0.5",
                  "link": "https://sp-mod.com/mod/download/2512/wtt-content-backport/2.0.5/15223",
                  "content_length": 1048576,
                  "fika_compatibility": "compatible"
                },
                "dependencies": [
                  {
                    "id": 2310,
                    "guid": "com.wtt.commonlib",
                    "name": "WTT - CommonLib",
                    "slug": "wtt-commonlib",
                    "conflict": false,
                    "latest_compatible_version": {
                      "id": 16720,
                      "version": "3.0.7",
                      "link": "https://sp-mod.com/mod/download/2310/wtt-commonlib/3.0.7/16029",
                      "content_length": 251999,
                      "fika_compatibility": "compatible"
                    },
                    "dependencies": []
                  }
                ]
              },
              {
                "id": 2310,
                "guid": "com.wtt.commonlib",
                "name": "WTT - CommonLib",
                "slug": "wtt-commonlib",
                "conflict": false,
                "latest_compatible_version": {
                  "id": 16720,
                  "version": "3.0.7",
                  "link": "https://sp-mod.com/mod/download/2310/wtt-commonlib/3.0.7/16029",
                  "content_length": 251999,
                  "fika_compatibility": "compatible"
                },
                "dependencies": []
              }
            ]
          }
        }
        """;

        string? requestedPath = null;
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            requestedPath = req.RequestUri!.PathAndQuery;
            return JsonResponse(depsJson);
        }));
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", http, http, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);

        var deps = await client.GetDependenciesAsync(3340, "0.4.6", "4.1.7");

        Assert.Equal("/api/v0/mods/dependencies?mods=3340:0.4.6&spt_version=4.1.7", requestedPath);
        Assert.Equal(2, deps.Count);
        // Leaf dependency (CommonLib) appears before Content Backport and is deduplicated.
        Assert.Equal(2310, deps[0].Id);
        Assert.Equal("3.0.7", deps[0].LatestCompatibleVersion!.Version);
        Assert.Equal("https://sp-mod.com/mod/2310/wtt-commonlib", deps[0].DetailUrl);
        Assert.Equal(2512, deps[1].Id);
        Assert.Equal("2.0.5", deps[1].LatestCompatibleVersion!.Version);
    }

    [Fact]
    public void Audit_SelectCompatibleBuild_DoesNotSelectSpacedExclusiveUpperBound()
    {
        var versions = new List<ForgeModVersion>
        {
            new(201, "2.0.0", "https://sp-mod.com/dl/201", 100, ">=4.1.0 < 5.0.0", "compatible", [], "2026-12-20T00:00:00Z"),
            new(202, "1.5.0", "https://sp-mod.com/dl/202", 100, "~5.0.0", "compatible", [], "2026-12-19T00:00:00Z")
        };

        var best = ForgeClient.SelectBestVersion(versions, "5.0.0");
        Assert.NotNull(best);
        Assert.Equal(202, best!.Id);
        Assert.Equal("1.5.0", best.Version);
    }

    [Theory]
    [InlineData(">=4.1.0 < 5.0.0", "5.0.0", SptCompatibility.Incompatible)]
    [InlineData(">=4.1.0 <5.0.0", "5.0.0", SptCompatibility.Incompatible)]
    [InlineData(">=4.1.0 < 5.0.0", "4.1.7", SptCompatibility.CompatibleExact)]
    [InlineData(">=5.0.0 <=5.0.1", "5.0.1", SptCompatibility.CompatibleExact)]
    [InlineData(">5.0.0 <5.0.2", "5.0.0", SptCompatibility.CompatibleMinor)]
    [InlineData(">5.0.0 <5.0.2", "5.0.1", SptCompatibility.CompatibleExact)]
    [InlineData("~5.0.0", "5.0.1", SptCompatibility.CompatibleExact)]
    [InlineData("^5.0.0", "5.1.0", SptCompatibility.CompatibleExact)]
    [InlineData("~4.1.0 || ~5.0.0", "5.0.1", SptCompatibility.CompatibleExact)]
    [InlineData("~4.1.0 || ~4.2.0", "5.0.0", SptCompatibility.Incompatible)]
    [InlineData("", "5.0.0", SptCompatibility.Unknown)]
    [InlineData("Mod ~2.0.0", "5.0.0", SptCompatibility.Unknown)]
    [InlineData("not-a-valid-range ???", "5.0.0", SptCompatibility.Unknown)]
    public void EvaluateSptCompatibility_EvaluatesSemverRangesAndUnknowns(string constraint, string sptVersion, SptCompatibility expected)
    {
        var v = new ForgeModVersion(1, "1.0.0", "https://sp-mod.com/dl/1", 10, constraint, "compatible", [], "2026-12-20T00:00:00Z");
        Assert.Equal(expected, ForgeClient.EvaluateSptCompatibility(v, sptVersion));
    }

    [Fact]
    public void SelectBestVersion_AndSelfUpdate_EnforcePrecedenceUnknownAndNoCompatibleFallback()
    {
        // Explicit SptVersions takes precedence over a conflicting constraint string.
        var conflicting = new ForgeModVersion(10, "2.0.0", "https://sp-mod.com/dl/10", 10, "~5.0.0", "compatible", ["4.1.7"], "2026-12-20T00:00:00Z");
        Assert.Equal(SptCompatibility.Incompatible, ForgeClient.EvaluateSptCompatibility(conflicting, "5.0.0"));

        // No compatible candidate returns null (never silently picks an incompatible build).
        Assert.Null(ForgeClient.SelectBestVersion([conflicting], "5.0.0"));

        // Same version string with different build IDs selects the compatible build (or higher build ID on tie).
        var build41 = new ForgeModVersion(500, "2.0.3", "https://sp-mod.com/dl/500", 10, "~4.1.0", "compatible", [], "2026-12-20T00:00:00Z");
        var build50a = new ForgeModVersion(501, "2.0.3", "https://sp-mod.com/dl/501", 10, "~5.0.0", "compatible", [], "2026-12-20T00:00:00Z");
        var build50b = new ForgeModVersion(502, "2.0.3", "https://sp-mod.com/dl/502", 10, "~5.0.0", "compatible", [], "2026-12-20T00:00:00Z");
        Assert.Equal(502, ForgeClient.SelectBestVersion([build41, build50a, build50b], "5.0.1", preferredVersion: "2.0.3")!.Id);

        // Self-update NEVER authorizes an unsupported/unknown or incompatible constraint.
        var unknownNewer = new ForgeModVersion(600, "2.1.0", "https://sp-mod.com/dl/600", 10, "unsupported ???", "compatible", [], "2026-12-25T00:00:00Z");
        var incompatNewer = new ForgeModVersion(601, "2.1.0", "https://sp-mod.com/dl/601", 10, ">=4.1.0 < 5.0.0", "compatible", [], "2026-12-25T00:00:00Z");
        Assert.Null(ForgeClient.SelectSelfUpdateVersion([unknownNewer, incompatNewer], "5.0.1", "2.0.3"));

        var compatNewer = new ForgeModVersion(602, "2.0.4", "https://sp-mod.com/dl/602", 10, "~5.0.0", "compatible", [], "2026-12-24T00:00:00Z");
        Assert.Equal(602, ForgeClient.SelectSelfUpdateVersion([unknownNewer, incompatNewer, compatNewer], "5.0.1", "2.0.3")!.Id);
        Assert.Null(ForgeClient.SelectSelfUpdateVersion([compatNewer], "5.0.1", "2.0.4"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Audit_AlreadyQueuedRequestsRespectBreaker(HttpStatusCode statusCode)
    {
        int outgoingCalls = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        var handler = new AsyncStubHttpHandler(async (req, ct) =>
        {
            int n = Interlocked.Increment(ref outgoingCalls);
            if (n == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
                var resp = new HttpResponseMessage(statusCode);
                if (statusCode == HttpStatusCode.TooManyRequests)
                {
                    resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
                }
                return resp;
            }

            return JsonResponse("""{"success":true,"data":{"id":200,"name":"Second","slug":"second","versions":[]}}""");
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0",
            "https://sp-mod.com",
            http,
            http,
            TimeSpan.FromMilliseconds(150),
            NullLogger<ForgeClient>.Instance,
            utcNow: () => now);

        var req1 = client.GetModAsync(100);
        await firstEntered.Task;

        // Queue second request while first is in-flight and pacing forces req2 to wait.
        var req2 = client.GetModAsync(200);
        await Task.Delay(25);
        releaseFirst.TrySetResult();

        await Assert.ThrowsAsync<HttpRequestException>(() => req1);
        await Assert.ThrowsAsync<HttpRequestException>(() => req2);
        Assert.Equal(1, outgoingCalls);

        // Forced update refresh also respects the active breaker with zero outgoing calls.
        var mods = new Dictionary<string, ModEntry>
        {
            ["200"] = new() { Name = "Second", ForgeId = 200, Version = "1.0.0" }
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CheckUpdatesAsync(mods, "5.0.1", forceRefresh: true));
        Assert.Equal(1, outgoingCalls);

        // Advancing the controlled clock: 429 recovers after 2h, while 403 (24h ban) stays blocked until past 24h.
        now = now.AddHours(2);
        if (statusCode == HttpStatusCode.Forbidden)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetModAsync(200));
            Assert.Equal(1, outgoingCalls);
            now = now.AddHours(23);
        }

        var recovered = await client.GetModAsync(200);
        Assert.Equal("Second", recovered.Name);
        Assert.Equal(2, outgoingCalls);

        // Cancelling a queued request while paced throws OperationCanceledException without hitting HTTP.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetModAsync(201, cts.Token));
        Assert.Equal(2, outgoingCalls);
    }

    [Fact]
    public async Task DailyOriginBudget_CountsOnlyNonCacheHitsAndBlocksBeforeBan()
    {
        int calls = 0;
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

        var handler = new StubHttpHandler(req =>
        {
            calls++;
            var resp = JsonResponse("""{"success":true,"data":{"id":1,"name":"Mod","slug":"mod","versions":[]}}""");
            resp.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            if (req.RequestUri!.PathAndQuery.Contains("/mod/99", StringComparison.Ordinal))
            {
                resp.Headers.Add("cf-cache-status", "HIT");
            }
            return resp;
        });

        using var http = new HttpClient(handler);
        using var client = new ForgeClient(
            "https://sp-mod.com/api/v0",
            "https://sp-mod.com",
            http,
            http,
            TimeSpan.Zero,
            NullLogger<ForgeClient>.Instance,
            utcNow: () => now,
            maxOriginRequestsPer24Hours: 2);

        // Cloudflare HIT responses are free and do not consume the daily origin budget.
        await client.GetModAsync(99);
        await client.GetModAsync(99);
        await client.GetModAsync(99);
        Assert.Null(client.ActiveRateLimitWarning);

        // Two non-HIT origin requests exhaust the 2-request test budget.
        await client.GetModAsync(1);
        await client.GetModAsync(2);
        Assert.Contains("daily safety budget", client.ActiveRateLimitWarning, StringComparison.OrdinalIgnoreCase);

        // Subsequent request is blocked locally without hitting the network.
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetModAsync(3));
        Assert.Equal(5, calls);

        // Once 24 hours roll past, budget recovers.
        now = now.AddHours(25);
        Assert.Null(client.ActiveRateLimitWarning);
        await client.GetModAsync(3);
        Assert.Equal(6, calls);
    }

    [Fact]
    public async Task DownloadArchive_DetectsForgeWebsiteChallengeAndPausesOnlyForgeSiteDownloads()
    {
        int forgeCalls = 0;
        int externalCalls = 0;
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host.Equals("sp-mod.com", StringComparison.OrdinalIgnoreCase))
            {
                forgeCalls++;
                var challenge = new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("<html>Just a moment...</html>", Encoding.UTF8, "text/html")
                };
                challenge.Headers.Add("cf-mitigated", "challenge");
                return challenge;
            }

            externalCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("PK\x05\x06"u8.ToArray())
            };
        });

        string staging = Path.Combine(Path.GetTempPath(), $"ebifetch-dl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var http = new HttpClient(handler);
            using var client = new ForgeClient(
                "https://sp-mod.com/api/v0",
                "https://sp-mod.com",
                http,
                http,
                TimeSpan.Zero,
                NullLogger<ForgeClient>.Instance,
                utcNow: () => now,
                siteDownloadMinInterval: TimeSpan.Zero);

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.DownloadArchiveAsync("https://sp-mod.com/mod/download/123/test/1.0.0", staging));
            Assert.Contains("Cloudflare challenge", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Forge website downloads paused", client.ActiveRateLimitWarning, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, forgeCalls);

            // Second Forge website download is paused immediately without sending HTTP traffic.
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.DownloadArchiveAsync("https://sp-mod.com/mod/download/124/other/1.0.0", staging));
            Assert.Equal(1, forgeCalls);

            // External CDN downloads (e.g., GitHub) are NOT blocked by the Forge website breaker.
            string downloaded = await client.DownloadArchiveAsync("https://github.com/example/mod/releases/download/v1/mod.zip", staging);
            Assert.True(File.Exists(downloaded));
            Assert.Equal(1, externalCalls);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { /* ignore */ }
        }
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

    private sealed class AsyncStubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
