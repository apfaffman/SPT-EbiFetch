using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EbiFetch.Tests;

public sealed class ManifestAndInstallerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServerPathService _paths;
    private readonly ManifestStore _store;
    private readonly ModInstallerService _installer;

    public ManifestAndInstallerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-test-{Guid.NewGuid():N}");
        string modFolder = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch");
        Directory.CreateDirectory(modFolder);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "config"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "patchers"));

        _paths = new ServerPathService(_tempRoot, "SPT_Runtime", modFolder);
        _store = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        _installer = new ModInstallerService(_paths, _store, NullLogger<ModInstallerService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task InstallUpdateAndDelete_UnifiedMod_MaintainsAtomicManifestAndCleansOrphans()
    {
        await _store.LoadAsync();

        string v1Zip = CreateZip("v1.zip", new Dictionary<string, string>
        {
            ["Wrapper/README.md"] = "ignore me",
            ["Wrapper/SPT/user/mods/MixedMod/MixedServer.dll"] = "server-v1",
            ["Wrapper/SPT/user/mods/MixedMod/old-only.json"] = "{\"old\":true}",
            ["Wrapper/BepInEx/plugins/MixedMod/MixedClient.dll"] = "client-v1",
            ["Wrapper/BepInEx/config/mixed.cfg"] = "setting=1"
        });

        var installV1 = await _installer.InstallOrUpdateFromArchiveAsync(v1Zip, new ModInstallRequest
        {
            ModId = "2441",
            Name = "Mixed Mod",
            Tier = ModTiers.Optional,
            Version = "1.0.0",
            ForgeId = 2441,
            ForgeUrl = "https://sp-mod.com/mod/2441/mixed-mod",
            Description = "Mixed server + client mod",
            ConfigPolicy = ConfigPolicies.SeedIfMissing
        });

        Assert.True(installV1.RestartRequired);
        Assert.True(_store.RestartRequired);
        Assert.Equal(4, installV1.AddedOrUpdatedCount);
        Assert.Equal(0, installV1.RemovedOrphanCount);
        Assert.Equal(1, installV1.DiscardedClutterCount);

        string expectedClientHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("client-v1")));
        var clientFile = installV1.Entry.Files.Single(f => f.RelativePath == "BepInEx/plugins/MixedMod/MixedClient.dll");
        Assert.Equal(expectedClientHash, clientFile.Sha256);
        Assert.Equal(FileSides.Client, clientFile.Side);
        Assert.Equal(9, clientFile.Size);

        // Verify files landed on disk and clutter did not
        Assert.True(File.Exists(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "MixedMod", "old-only.json")));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "MixedMod", "MixedClient.dll")));

        // Update to v2: drop old-only.json, update MixedClient.dll, add new.json
        string v2Zip = CreateZip("v2.zip", new Dictionary<string, string>
        {
            ["SPT_Runtime/user/mods/MixedMod/MixedServer.dll"] = "server-v2",
            ["SPT_Runtime/user/mods/MixedMod/new.json"] = "{\"new\":true}",
            ["BepInEx/plugins/MixedMod/MixedClient.dll"] = "client-v2",
            ["BepInEx/config/mixed.cfg"] = "setting=2"
        });

        var installV2 = await _installer.InstallOrUpdateFromArchiveAsync(v2Zip, new ModInstallRequest
        {
            ModId = "2441",
            Name = "Mixed Mod",
            Tier = ModTiers.Optional,
            Version = "2.0.0",
            ForgeId = 2441
        });

        Assert.Equal(1, installV2.RemovedOrphanCount);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "MixedMod", "old-only.json")));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "MixedMod", "new.json")));
        Assert.Equal("client-v2", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "MixedMod", "MixedClient.dll")));

        // Reload manifest from disk to verify atomic persistence
        var reloadedStore = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        await reloadedStore.LoadAsync();
        var reloadedMod = reloadedStore.GetSnapshot().Mods["2441"];
        Assert.Equal("2.0.0", reloadedMod.Version);
        Assert.Equal(4, reloadedMod.Files.Count);

        // Ownership conflict check against another modId
        string conflictingZip = CreateZip("conflict.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/MixedMod/MixedClient.dll"] = "hijack"
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _installer.InstallOrUpdateFromArchiveAsync(conflictingZip, new ModInstallRequest
            {
                ModId = "other-mod",
                Name = "Other Mod"
            }));

        // Delete mod: removes all files & empty subdirs, preserves tracked roots
        var deleted = await _installer.DeleteModAsync("2441");
        Assert.True(deleted.RestartRequired);
        Assert.Equal(4, deleted.DeletedCount);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "MixedMod")));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "MixedMod")));
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins")));
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods")));
        Assert.Empty(_store.GetSnapshot().Mods);
    }

    [Fact]
    public async Task ClientOnlyMod_DoesNotFlagServerRestart_AndTierUpdatesPersist()
    {
        await _store.LoadAsync();

        string zip = CreateZip("client-only.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/HudTweaks.dll"] = "hud-v1"
        });

        var result = await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "hud-tweaks",
            Name = "HUD Tweaks",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        Assert.False(result.RestartRequired);
        Assert.False(_store.RestartRequired);

        await _store.SetSyncToHeadlessAsync("hud-tweaks", true);
        Assert.True(_store.GetSnapshot().Mods["hud-tweaks"].SyncToHeadless);

        // Switching from enforced -> optional clears SyncToHeadless automatically.
        await _store.SetModTierAsync("hud-tweaks", ModTiers.Optional);
        await _store.SetConfigPolicyAsync("hud-tweaks", ConfigPolicies.Overwrite);
        await _store.SetStrictPruningAsync(true);
        await _store.SetSyncServerModsToClientsAsync(true);

        var reloaded = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        await reloaded.LoadAsync();
        Assert.True(reloaded.GetSnapshot().StrictPruning);
        Assert.True(reloaded.GetSnapshot().SyncServerModsToClients);
        Assert.Equal(ModTiers.Optional, reloaded.GetSnapshot().Mods["hud-tweaks"].Tier);
        Assert.False(reloaded.GetSnapshot().Mods["hud-tweaks"].SyncToHeadless);
        Assert.Equal(ConfigPolicies.Overwrite, reloaded.GetSnapshot().Mods["hud-tweaks"].ConfigPolicy);
        Assert.NotNull(reloaded.FindClientFile("BepInEx/plugins/HudTweaks.dll"));
        Assert.Null(reloaded.FindClientFile("BepInEx/plugins/NotManaged.dll"));

        // Verify FindClientFile respects SyncServerModsToClients for server-side files.
        string mixedZip = CreateZip("mixed-server-toggle.zip", new Dictionary<string, string>
        {
            ["SPT_Runtime/user/mods/ServerOnly/ServerMod.dll"] = "srv-mod"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(mixedZip, new ModInstallRequest
        {
            ModId = "srv-only",
            Name = "Server Only",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });
        Assert.NotNull(_store.FindClientFile("SPT_Runtime/user/mods/ServerOnly/ServerMod.dll"));
        await _store.SetSyncServerModsToClientsAsync(false);
        Assert.Null(_store.FindClientFile("SPT_Runtime/user/mods/ServerOnly/ServerMod.dll"));
    }

    [Fact]
    public async Task EscapeFromTarkovData_TracksModFilesAndPreservesVanillaFilesOnDelete()
    {
        await _store.LoadAsync();

        string vanillaManagedDir = Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "Managed");
        Directory.CreateDirectory(vanillaManagedDir);
        string vanillaDll = Path.Combine(vanillaManagedDir, "Assembly-CSharp.dll");
        await File.WriteAllTextAsync(vanillaDll, "vanilla-game-assembly");

        string zip = CreateZip("dynamic-maps.zip", new Dictionary<string, string>
        {
            ["Wrapper/EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll"] = "vec-gfx",
            ["Wrapper/EscapeFromTarkov_Data/StreamingAssets/CustomPack/map.bundle"] = "bundle-bytes",
            ["Wrapper/BepInEx/plugins/DynamicMaps/DynamicMaps.dll"] = "dyn-maps"
        });

        var installed = await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "dynamic-maps",
            Name = "Dynamic Maps",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        Assert.False(installed.RestartRequired);
        string modManagedDll = Path.Combine(vanillaManagedDir, "Unity.VectorGraphics.dll");
        string modBundle = Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "StreamingAssets", "CustomPack", "map.bundle");
        Assert.True(File.Exists(modManagedDll));
        Assert.True(File.Exists(modBundle));
        Assert.NotNull(_store.FindClientFile("EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll"));
        Assert.NotNull(_store.FindClientFile("EscapeFromTarkov_Data/StreamingAssets/CustomPack/map.bundle"));

        await _installer.DeleteModAsync("dynamic-maps");

        Assert.False(File.Exists(modManagedDll));
        Assert.False(File.Exists(modBundle));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "StreamingAssets", "CustomPack")));
        Assert.True(File.Exists(vanillaDll));
        Assert.True(Directory.Exists(vanillaManagedDir));
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "StreamingAssets")));
    }

    [Fact]
    public async Task RehashModifiedFilesAsync_UpdatesManifestWhenTrackedFileChangesOnDisk()
    {
        await _store.LoadAsync();

        string zip = CreateZip("bot-traversal.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/BotTraversal/Data/options.json"] = "{\"Traversal\":true}"
        });

        await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "3312",
            Name = "Bot Traversal",
            Tier = ModTiers.Enforced,
            Version = "2.0.1"
        });

        string originalHash = _store.GetSnapshot().Mods["3312"].Files[0].Sha256;
        string diskPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "BotTraversal", "Data", "options.json");

        // Prime stat cache with initial state.
        await _store.RehashModifiedFilesAsync();

        // Simulate plugin/admin rewriting options.json on disk (size change).
        await File.WriteAllTextAsync(diskPath, "{\"Traversal\":false}");
        var afterSizeChange = await _store.RehashModifiedFilesAsync();
        string hash2 = afterSizeChange.Mods["3312"].Files[0].Sha256;
        Assert.NotEqual(originalHash, hash2);
        Assert.Equal(new FileInfo(diskPath).Length, afterSizeChange.Mods["3312"].Files[0].Size);

        // Simulate same-size in-place edit with newer mtime.
        await File.WriteAllTextAsync(diskPath, "{\"Traversal\":12345}");
        File.SetLastWriteTimeUtc(diskPath, DateTime.UtcNow.AddSeconds(5));
        var afterSameSize = await _store.RehashModifiedFilesAsync();
        string hash3 = afterSameSize.Mods["3312"].Files[0].Sha256;
        Assert.NotEqual(hash2, hash3);
    }

    private string CreateZip(string fileName, Dictionary<string, string> entries)
    {
        string path = Path.Combine(_tempRoot, fileName);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var (entryName, content) in entries)
        {
            var entry = zip.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), utf8NoBom);
            writer.Write(content);
        }

        return path;
    }
}
