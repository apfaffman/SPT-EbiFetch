using System.IO.Compression;
using System.Reflection;
using System.Text;
using EbiFetch.Server;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using EbiFetch.Server.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SPTarkov.Server.Web;
using Xunit;

namespace EbiFetch.Tests;

public sealed class AdminControllerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServerPathService _paths;
    private readonly ManifestStore _manifestStore;
    private readonly ModInstallerService _installer;
    private readonly LogStoreService _logStore;

    public AdminControllerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-p3-{Guid.NewGuid():N}");
        string modFolder = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch");
        Directory.CreateDirectory(modFolder);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "plugins"));

        _paths = new ServerPathService(_tempRoot, "SPT_Runtime", modFolder);
        var config = new ServerConfigService(new ServerConfig());
        _manifestStore = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        _installer = new ModInstallerService(_paths, _manifestStore, NullLogger<ModInstallerService>.Instance);
        _logStore = new LogStoreService(_paths, config, NullLogger<LogStoreService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void ModMetadata_RegistersSicHomePageMatchingBlazorRoute()
    {
        var metadata = new ModMetadata();
        Assert.IsAssignableFrom<IModBlazorMetadata>(metadata);
        Assert.Equal("/ebifetch", metadata.HomePage);

        var components = typeof(ModMetadata).Assembly.ExportedTypes
            .Where(t => typeof(IComponent).IsAssignableFrom(t) &&
                        t.IsDefined(typeof(Microsoft.AspNetCore.Components.RouteAttribute)))
            .ToList();
        var adminComponent = Assert.Single(components);
        var routeAttr = adminComponent.GetCustomAttribute<Microsoft.AspNetCore.Components.RouteAttribute>();
        Assert.NotNull(routeAttr);
        Assert.Equal("/ebifetch", routeAttr!.Template);
    }

    [Fact]
    public async Task UploadModArchive_InstallsZipAndRejectsUnsupportedExtensions()
    {
        await _manifestStore.LoadAsync();
        using var forge = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", new HttpClient(), null, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);
        var controller = new AdminController(_paths, _manifestStore, _installer, forge, _logStore, NullLogger<AdminController>.Instance);

        // Unsupported file extension -> 400
        using var badMs = new MemoryStream(Encoding.UTF8.GetBytes("nope"));
        var badFile = new FormFile(badMs, 0, badMs.Length, "file", "mod.rar");
        var badRes = await controller.UploadModArchiveAsync(badFile, null, null, null, null, false, null, null, null, null, false, default);
        Assert.IsType<BadRequestObjectResult>(badRes);

        // Valid zip -> 200 & stored in manifest.json
        using var zipMs = new MemoryStream();
        using (var zip = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("BepInEx/plugins/Sample.dll").Open(), new UTF8Encoding(false));
            writer.Write("dll-bytes");
        }
        zipMs.Position = 0;

        var goodFile = new FormFile(zipMs, 0, zipMs.Length, "file", "SampleMod.zip");
        var okRes = await controller.UploadModArchiveAsync(
            goodFile, "sample-mod", "Sample Mod", "1.2.3", ModTiers.Optional, false, ConfigPolicies.SeedIfMissing,
            "https://sp-mod.com/mod/555/sample-mod", "A sample mod", null, false, default);

        var ok = Assert.IsType<OkObjectResult>(okRes);
        var installResult = Assert.IsType<ModInstallResult>(ok.Value);
        Assert.Equal("sample-mod", installResult.ModId);
        Assert.Equal(555, installResult.Entry.ForgeId);
        Assert.True(_manifestStore.GetSnapshot().Mods.ContainsKey("sample-mod"));

        // Conflicting upload under a new modId -> 409 Conflict; confirming replace -> 200 OK
        zipMs.Position = 0;
        var conflictFile = new FormFile(zipMs, 0, zipMs.Length, "file", "SampleModNew.zip");
        var conflictRes = await controller.UploadModArchiveAsync(
            conflictFile, "sample-mod-new", "Sample Mod New", "1.2.4", ModTiers.Enforced, false, ConfigPolicies.SeedIfMissing,
            null, "Replaced", null, false, default);
        Assert.IsType<ConflictObjectResult>(conflictRes);

        zipMs.Position = 0;
        var replaceFile = new FormFile(zipMs, 0, zipMs.Length, "file", "SampleModNew.zip");
        var replaceRes = await controller.UploadModArchiveAsync(
            replaceFile, "sample-mod-new", "Sample Mod New", "1.2.4", ModTiers.Enforced, false, ConfigPolicies.SeedIfMissing,
            null, "Replaced", "sample-mod", false, default);
        var replacedOk = Assert.IsType<OkObjectResult>(replaceRes);
        var replacedInstall = Assert.IsType<ModInstallResult>(replacedOk.Value);
        Assert.Equal(["sample-mod"], replacedInstall.ReplacedModIds);
        Assert.False(_manifestStore.GetSnapshot().Mods.ContainsKey("sample-mod"));
        Assert.True(_manifestStore.GetSnapshot().Mods.ContainsKey("sample-mod-new"));

        // Archive with untracked root file -> 422 UnprocessableEntity; retrying with ignoreUntrackedFiles=true -> 200 OK
        using var untrackedMs = new MemoryStream();
        using (var zip = new ZipArchive(untrackedMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w1 = new StreamWriter(zip.CreateEntry("BepInEx/plugins/Zoom/Zoom.dll").Open(), new UTF8Encoding(false))) w1.Write("zoom");
            using (var w2 = new StreamWriter(zip.CreateEntry("build-info.json").Open(), new UTF8Encoding(false))) w2.Write("{}");
        }
        untrackedMs.Position = 0;
        var untrackedFile = new FormFile(untrackedMs, 0, untrackedMs.Length, "file", "Zoom.zip");
        var untrackedRes = await controller.UploadModArchiveAsync(
            untrackedFile, "zoom", "Zoom", "1.0.5", ModTiers.Optional, false, ConfigPolicies.SeedIfMissing,
            null, "", null, false, default);
        Assert.IsType<UnprocessableEntityObjectResult>(untrackedRes);

        untrackedMs.Position = 0;
        var confirmedFile = new FormFile(untrackedMs, 0, untrackedMs.Length, "file", "Zoom.zip");
        var confirmedRes = await controller.UploadModArchiveAsync(
            confirmedFile, "zoom", "Zoom", "1.0.5", ModTiers.Optional, false, ConfigPolicies.SeedIfMissing,
            null, "", null, true, default);
        Assert.IsType<OkObjectResult>(confirmedRes);
        Assert.True(_manifestStore.GetSnapshot().Mods.ContainsKey("zoom"));
    }

    [Fact]
    public async Task DownloadLog_ReturnsPhysicalFileOrNotFound()
    {
        using var forge = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", new HttpClient(), null, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);
        var controller = new AdminController(_paths, _manifestStore, _installer, forge, _logStore, NullLogger<AdminController>.Instance);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("client log contents"));
        var batch = await _logStore.SaveBatchAsync("profile123", [new UploadedLogPart("LogOutput.log", ms, IsGzipped: false)]);

        var found = controller.DownloadLog("profile123", batch.Timestamp, "LogOutput.log");
        var fileRes = Assert.IsType<PhysicalFileResult>(found);
        Assert.EndsWith("LogOutput.log", fileRes.FileName);

        var missing = controller.DownloadLog("profile123", batch.Timestamp, "../evil.log");
        Assert.IsType<NotFoundObjectResult>(missing);
    }

    [Fact]
    public async Task ExportConfig_RoundTripsOptionsModsAddonsAndRawManifest()
    {
        await _manifestStore.LoadAsync();
        await _manifestStore.SetStrictPruningAsync(true);
        await _manifestStore.SetSyncServerModsToClientsAsync(true);
        await _manifestStore.UpdateAsync(doc =>
        {
            doc.Mods["3312"] = new ModEntry
            {
                Name = "Bot Traversal",
                Version = "2.0.1",
                Tier = ModTiers.Enforced,
                SyncToHeadless = true,
                ConfigPolicy = ConfigPolicies.Overwrite,
                ForgeId = 3312,
                ForgeUrl = "https://sp-mod.com/mod/3312/bot-traversal",
                Files = [new ModFileEntry { RelativePath = "BepInEx/plugins/BotTraversal/BotTraversal.dll", Sha256 = "abc", Size = 10, Side = FileSides.Client }]
            };
            doc.Mods["addon-243"] = new ModEntry
            {
                Name = "Bot Traversal FikaSync",
                Version = "2.0.1",
                Tier = ModTiers.Enforced,
                SyncToHeadless = true,
                ForgeUrl = "https://sp-mod.com/addon/243/bot-traversal-fikasync",
                Files = [new ModFileEntry { RelativePath = "BepInEx/plugins/BotTraversal/BotTraversal.FikaSync.dll", Sha256 = "def", Size = 20, Side = FileSides.Client }]
            };
            return doc;
        });

        using var forge = new ForgeClient(
            "https://sp-mod.com/api/v0", "https://sp-mod.com", new HttpClient(), null, TimeSpan.Zero, NullLogger<ForgeClient>.Instance);
        var controller = new AdminController(_paths, _manifestStore, _installer, forge, _logStore, NullLogger<AdminController>.Instance);

        var res = Assert.IsType<FileContentResult>(controller.ExportConfig());
        string exportedJson = Encoding.UTF8.GetString(res.FileContents);
        Assert.Contains("BotTraversal.dll", exportedJson); // File hashes included for disk adoption on import

        var parsed = ServerConfigExport.Parse(exportedJson);
        Assert.True(parsed.StrictPruning);
        Assert.True(parsed.SyncServerModsToClients);
        Assert.Equal(2, parsed.Mods.Count);
        Assert.Equal("3312", parsed.Mods[0].ModId);
        Assert.False(parsed.Mods[0].IsAddon);
        Assert.Equal(3312, parsed.Mods[0].ForgeId);
        Assert.Single(parsed.Mods[0].Files!);
        Assert.Equal("addon-243", parsed.Mods[1].ModId);
        Assert.True(parsed.Mods[1].IsAddon);
        Assert.Null(parsed.Mods[1].ForgeId);
        Assert.Single(parsed.Mods[1].Files!);

        // Raw manifest.json should also parse cleanly into the same ServerConfigExport structure.
        string rawManifestJson = await File.ReadAllTextAsync(_paths.ManifestPath);
        var fromManifest = ServerConfigExport.Parse(rawManifestJson);
        Assert.True(fromManifest.StrictPruning);
        Assert.Equal(2, fromManifest.Mods.Count);
        Assert.Contains(fromManifest.Mods, m => m.ModId == "addon-243" && m.IsAddon && m.SyncToHeadless);
    }
}
