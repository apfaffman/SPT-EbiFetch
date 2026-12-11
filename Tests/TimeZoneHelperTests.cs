using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EbiFetch.Tests;

public sealed class TimeZoneHelperTests : IDisposable
{
    private readonly string _tempRoot;

    public TimeZoneHelperTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-tz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void ResolveAndFormat_HandlesUtcFixedOffsetsAndInvalidFallback()
    {
        var sampleUtc = new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.Zero);

        Assert.Null(TimeZoneHelper.NormalizeId(null));
        Assert.Null(TimeZoneHelper.NormalizeId("UTC"));
        Assert.Equal("UTC-08:00", TimeZoneHelper.NormalizeId("utc-08:00"));

        Assert.True(TimeZoneHelper.TryResolve("UTC-08:00", out var minus8));
        Assert.Equal("2026-12-10 12:30:00 UTC-08:00", TimeZoneHelper.FormatTimestamp(sampleUtc, minus8, "yyyy-MM-dd HH:mm:ss", includeZone: true));

        if (TimeZoneHelper.TryResolve("America/Los_Angeles", out var la))
        {
            Assert.Equal("America/Los_Angeles", TimeZoneHelper.FormatShortZone(la, sampleUtc));
        }

        Assert.True(TimeZoneHelper.TryResolve("UTC+05:30", out var plus530));
        Assert.Equal("2026-12-11 02:00:00", TimeZoneHelper.FormatTimestamp(sampleUtc, plus530, "yyyy-MM-dd HH:mm:ss"));

        Assert.False(TimeZoneHelper.TryResolve("Not/A_Real_Zone", out var fallback));
        Assert.Equal(TimeZoneInfo.Utc, fallback);

        Assert.True(TimeZoneHelper.TryParseLogBatchTimestamp("20261210-203000-123", out var parsed));
        Assert.Equal(sampleUtc.AddMilliseconds(123), parsed);
        Assert.Equal("UTC-07:00", TimeZoneHelper.FromOffsetMinutes(-420));
    }

    [Fact]
    public async Task ManifestStore_PersistsDisplayTimeZoneAcrossReloadsAndExports()
    {
        string modFolder = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch");
        var paths = new ServerPathService(_tempRoot, "SPT_Runtime", modFolder);
        var store = new ManifestStore(paths, NullLogger<ManifestStore>.Instance);
        await store.LoadAsync();

        var updated = await store.SetDisplayTimeZoneAsync("UTC-08:00");
        Assert.Equal("UTC-08:00", updated.DisplayTimeZone);

        var reloadedStore = new ManifestStore(paths, NullLogger<ManifestStore>.Instance);
        await reloadedStore.LoadAsync();
        Assert.Equal("UTC-08:00", reloadedStore.GetSnapshot().DisplayTimeZone);

        var exported = ServerConfigExport.FromManifest(reloadedStore.GetSnapshot());
        Assert.Equal("UTC-08:00", exported.DisplayTimeZone);

        var reset = await reloadedStore.SetDisplayTimeZoneAsync("UTC");
        Assert.Null(reset.DisplayTimeZone);

        await Assert.ThrowsAsync<ArgumentException>(() => reloadedStore.SetDisplayTimeZoneAsync("Invalid/Zone"));
    }
}
