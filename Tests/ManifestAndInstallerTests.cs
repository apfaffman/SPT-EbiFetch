using System.Diagnostics;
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
        Assert.NotNull(installV1.Entry.UpdatedAt);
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
        Assert.NotNull(reloadedMod.UpdatedAt);
        Assert.True(reloadedMod.UpdatedAt >= installV1.Entry.UpdatedAt);
        Assert.Equal(4, reloadedMod.Files.Count);

        // Ownership conflict check against another modId
        string conflictingZip = CreateZip("conflict.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/MixedMod/MixedClient.dll"] = "hijack"
        });
        await Assert.ThrowsAsync<ModOwnershipConflictException>(() =>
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
        Assert.False(_store.GetSnapshot().StrictPruning);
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

    [Fact]
    public async Task InstallSevenZip_UsesBundledNative7zzsAndParallelHashes()
    {
        await _store.LoadAsync();

        string bundledSource = Path.Combine(AppContext.BaseDirectory, "tools", "linux-x64", "7zzs");
        Assert.True(File.Exists(bundledSource), $"Expected bundled 7zzs at '{bundledSource}'.");

        string modToolsDir = Path.Combine(_paths.ModFolder, "tools", "linux-x64");
        Directory.CreateDirectory(modToolsDir);
        string mod7zzs = Path.Combine(modToolsDir, "7zzs");
        File.Copy(bundledSource, mod7zzs, overwrite: true);

        string? resolved = ArchiveNormalizer.FindSevenZipExecutable(_paths.ModFolder);
        Assert.Equal(mod7zzs, resolved);

        string srcDir = Path.Combine(_tempRoot, "7z-src");
        Directory.CreateDirectory(Path.Combine(srcDir, "Wrapper", "BepInEx", "plugins", "FastMod"));
        Directory.CreateDirectory(Path.Combine(srcDir, "Wrapper", "SPT", "user", "mods", "FastServer"));
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Wrapper", "README.md"), "clutter");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Wrapper", "BepInEx", "plugins", "FastMod", "Fast.dll"), "fast-client-bytes");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Wrapper", "SPT", "user", "mods", "FastServer", "FastServer.dll"), "fast-server-bytes");

        string archivePath = Path.Combine(_tempRoot, "fast-mod.7z");
        var psi = new ProcessStartInfo(mod7zzs) { WorkingDirectory = srcDir, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("a");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add("Wrapper");
        using (var proc = Process.Start(psi)!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        var progressEvents = new System.Collections.Concurrent.ConcurrentBag<ModInstallProgress>();
        var progress = new SyncProgressCollector(progressEvents);

        var result = await _installer.InstallOrUpdateFromArchiveAsync(archivePath, new ModInstallRequest
        {
            ModId = "fast-7z",
            Name = "Fast 7z Mod",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        }, progress: progress);

        Assert.Contains(progressEvents, p => p.IsPercentage);
        Assert.Contains(progressEvents, p => p.Phase.Contains("Hashing", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, result.AddedOrUpdatedCount);
        Assert.Equal(1, result.DiscardedClutterCount);
        Assert.True(result.RestartRequired);

        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("fast-client-bytes")));
        var clientEntry = result.Entry.Files.Single(f => f.RelativePath == "BepInEx/plugins/FastMod/Fast.dll");
        Assert.Equal(expectedHash, clientEntry.Sha256);
        Assert.Equal("fast-client-bytes", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "FastMod", "Fast.dll")));
        Assert.Equal("fast-server-bytes", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "FastServer", "FastServer.dll")));
    }

    [Theory]
    [InlineData("BepInEx/plugins/EbiFetch.dll")]
    [InlineData("BepInEx/config/BepInEx.cfg")]
    public async Task InstallFromArchive_RejectsProtectedClientPluginAndCoreConfig(string protectedPath)
    {
        await _store.LoadAsync();

        string zip = CreateZip("bad-protected.zip", new Dictionary<string, string>
        {
            [protectedPath] = "overwrite-attempt"
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "bad-mod",
            Name = "Bad Mod",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        }));
    }

    [Fact]
    public async Task InstallFromArchive_ConflictThrowsTypedDetails_AndAtomicReplacePreservesConfigsAndCleansOrphans()
    {
        await _store.LoadAsync();

        string oldZip = CreateZip("adopted-sain.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/SAIN/SAIN.dll"] = "old-sain-bytes",
            ["BepInEx/plugins/SAIN/legacy.dll"] = "orphan-bytes",
            ["BepInEx/config/SAIN.cfg"] = "user-tweaked-config"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(oldZip, new ModInstallRequest
        {
            ModId = "adopted-sain",
            Name = "SAIN (Adopted)",
            Tier = ModTiers.Enforced,
            Version = "3.0.0"
        });

        string newZip = CreateZip("sain-forge.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/SAIN/SAIN.dll"] = "new-sain-bytes",
            ["BepInEx/plugins/SAIN/new-helper.dll"] = "helper-bytes",
            ["BepInEx/config/SAIN.cfg"] = "default-config"
        });

        // 1. Default behavior still rejects with typed conflict metadata.
        var ex = await Assert.ThrowsAsync<ModOwnershipConflictException>(() =>
            _installer.InstallOrUpdateFromArchiveAsync(newZip, new ModInstallRequest
            {
                ModId = "sain-forge",
                Name = "SAIN",
                Tier = ModTiers.Enforced,
                Version = "3.1.0",
                ConfigPolicy = ConfigPolicies.SeedIfMissing
            }));

        var conflict = Assert.Single(ex.Conflicts);
        Assert.Equal("adopted-sain", conflict.ModId);
        Assert.Equal("SAIN (Adopted)", conflict.ModName);
        Assert.Equal(2, conflict.OverlappingFileCount);
        Assert.Equal(3, conflict.TotalOwnedFileCount);
        Assert.True(_store.GetSnapshot().Mods.ContainsKey("adopted-sain"));
        Assert.False(_store.GetSnapshot().Mods.ContainsKey("sain-forge"));

        // 2. Opt-in replacement atomically swaps modId, preserves existing config, and deletes old orphan.
        var result = await _installer.InstallOrUpdateFromArchiveAsync(newZip, new ModInstallRequest
        {
            ModId = "sain-forge",
            Name = "SAIN",
            Tier = ModTiers.Enforced,
            Version = "3.1.0",
            ConfigPolicy = ConfigPolicies.SeedIfMissing,
            PreserveExistingConfigs = true,
            ReplaceConflictingModIds = ["adopted-sain"]
        });

        Assert.Equal(["adopted-sain"], result.ReplacedModIds);
        Assert.Equal(1, result.RemovedOrphanCount);
        Assert.Equal(1, result.PreservedConfigCount);

        var snapshot = _store.GetSnapshot();
        Assert.False(snapshot.Mods.ContainsKey("adopted-sain"));
        Assert.True(snapshot.Mods.ContainsKey("sain-forge"));
        Assert.Equal("new-sain-bytes", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "SAIN", "SAIN.dll")));
        Assert.Equal("helper-bytes", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "SAIN", "new-helper.dll")));
        Assert.Equal("user-tweaked-config", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "config", "SAIN.cfg")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "SAIN", "legacy.dll")));
    }

    [Fact]
    public async Task InstallFromArchive_PartialReplaceStillBlocksUnconfirmedConflicts()
    {
        await _store.LoadAsync();

        await _installer.InstallOrUpdateFromArchiveAsync(
            CreateZip("mod-a.zip", new Dictionary<string, string> { ["BepInEx/plugins/ModA/a.dll"] = "a" }),
            new ModInstallRequest { ModId = "mod-a", Name = "Mod A", Tier = ModTiers.Enforced, Version = "1.0.0" });
        await _installer.InstallOrUpdateFromArchiveAsync(
            CreateZip("mod-b.zip", new Dictionary<string, string> { ["BepInEx/plugins/ModB/b.dll"] = "b" }),
            new ModInstallRequest { ModId = "mod-b", Name = "Mod B", Tier = ModTiers.Enforced, Version = "1.0.0" });

        string comboZip = CreateZip("combo.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/ModA/a.dll"] = "a2",
            ["BepInEx/plugins/ModB/b.dll"] = "b2"
        });

        var ex = await Assert.ThrowsAsync<ModOwnershipConflictException>(() =>
            _installer.InstallOrUpdateFromArchiveAsync(comboZip, new ModInstallRequest
            {
                ModId = "combo-mod",
                Name = "Combo",
                Tier = ModTiers.Enforced,
                Version = "1.0.0",
                ReplaceConflictingModIds = ["mod-a"]
            }));

        var conflict = Assert.Single(ex.Conflicts);
        Assert.Equal("mod-b", conflict.ModId);
        Assert.True(_store.GetSnapshot().Mods.ContainsKey("mod-a"));
        Assert.True(_store.GetSnapshot().Mods.ContainsKey("mod-b"));
    }

    [Fact]
    public async Task BulkUnmanage_BulkDelete_AndBulkSetTier_ActAtomically()
    {
        await _store.LoadAsync();

        await _installer.InstallOrUpdateFromArchiveAsync(
            CreateZip("bulk-a.zip", new Dictionary<string, string> { ["BepInEx/plugins/BulkA/a.dll"] = "a" }),
            new ModInstallRequest { ModId = "bulk-a", Name = "Bulk A", Tier = ModTiers.Enforced, SyncToHeadless = true, Version = "1.0.0" });
        await _installer.InstallOrUpdateFromArchiveAsync(
            CreateZip("bulk-b.zip", new Dictionary<string, string> { ["SPT_Runtime/user/mods/BulkB/b.dll"] = "b" }),
            new ModInstallRequest { ModId = "bulk-b", Name = "Bulk B", Tier = ModTiers.Enforced, Version = "1.0.0" });
        await _installer.InstallOrUpdateFromArchiveAsync(
            CreateZip("bulk-c.zip", new Dictionary<string, string> { ["BepInEx/plugins/BulkC/c.dll"] = "c" }),
            new ModInstallRequest { ModId = "bulk-c", Name = "Bulk C", Tier = ModTiers.Enforced, Version = "1.0.0" });

        // 1. BulkSetTier updates client-synced mod (and clears SyncToHeadless), skips server-only mod.
        var (afterTier, changed) = await _store.SetModsTierAsync(["bulk-a", "bulk-b"], ModTiers.Optional);
        Assert.Equal(1, changed);
        Assert.Equal(ModTiers.Optional, afterTier.Mods["bulk-a"].Tier);
        Assert.False(afterTier.Mods["bulk-a"].SyncToHeadless);
        Assert.Equal(ModTiers.Enforced, afterTier.Mods["bulk-b"].Tier);

        // 2. Unmanage removes manifest entry while keeping disk files intact.
        var unman = await _installer.UnmanageModAsync("bulk-a");
        Assert.Equal(["bulk-a"], unman.UnmanagedModIds);
        Assert.Equal(1, unman.UntrackedFileCount);
        Assert.False(_store.GetSnapshot().Mods.ContainsKey("bulk-a"));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "BulkA", "a.dll")));

        // 3. BulkDelete deletes files and removes remaining mods in one atomic commit.
        var del = await _installer.DeleteModsAsync(["bulk-b", "bulk-c", "does-not-exist"]);
        Assert.Equal(2, del.DeletedModIds.Count);
        Assert.Equal(2, del.DeletedFileCount);
        Assert.True(del.RestartRequired);
        Assert.Empty(_store.GetSnapshot().Mods);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "BulkB", "b.dll")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "BulkC", "c.dll")));
    }

    [Fact]
    public async Task FindMissingFilesOnDisk_DetectsDeletedTrackedFiles()
    {
        await _store.LoadAsync();

        string zip = CreateZip("integrity.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/Integrity/Mod.dll"] = "dll",
            ["BepInEx/config/Integrity.cfg"] = "cfg"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "999",
            Name = "Integrity Mod",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        Assert.Empty(_installer.FindMissingFilesOnDisk(_store.GetSnapshot()));

        // Delete one tracked file on disk
        string dllPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "Integrity", "Mod.dll");
        File.Delete(dllPath);

        var missing = _installer.FindMissingFilesOnDisk(_store.GetSnapshot());
        Assert.True(missing.ContainsKey("999"));
        Assert.Single(missing["999"]);
        Assert.Contains("BepInEx/plugins/Integrity/Mod.dll", missing["999"]);

        // Reinstall with PreserveExistingConfigs restores missing DLL and keeps config intact
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "config", "Integrity.cfg"), "user-edited");
        var repaired = await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "999",
            Name = "Integrity Mod",
            Tier = ModTiers.Enforced,
            Version = "1.0.0",
            PreserveExistingConfigs = true
        });
        Assert.Equal(1, repaired.PreservedConfigCount);
        Assert.Empty(_installer.FindMissingFilesOnDisk(_store.GetSnapshot()));
        Assert.Equal("user-edited", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "config", "Integrity.cfg")));
    }

    [Fact]
    public async Task Install_UntrackedArchiveFiles_ThrowsPromptExceptionAndInstallsWhenIgnored()
    {
        string zip = CreateZip("ScopeWheelZoom.zip", new()
        {
            ["BepInEx/plugins/ScopeWheelZoom/ScopeWheelZoom.dll"] = "zoom-dll-bytes",
            ["build-info.json"] = "{\"version\":\"1.0.5\"}",
            ["FORGE-SUBMISSION.md"] = "submission",
            ["README.md"] = "readme"
        });

        var baseReq = new ModInstallRequest
        {
            ModId = "3703",
            Name = "Scope Wheel Zoom",
            Tier = ModTiers.Optional,
            Version = "1.0.5"
        };

        // First pass prompts user with the untracked file list
        var ex = await Assert.ThrowsAsync<ArchiveUntrackedFilesException>(() =>
            _installer.InstallOrUpdateFromArchiveAsync(zip, baseReq));
        Assert.Equal(1, ex.InstallableFileCount);
        Assert.Equal(["build-info.json"], ex.UntrackedFiles);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "build-info.json")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "ScopeWheelZoom", "ScopeWheelZoom.dll")));

        // Confirmed retry discards build-info.json and installs only the tracked DLL
        var result = await _installer.InstallOrUpdateFromArchiveAsync(zip, baseReq with { IgnoreUntrackedFiles = true });
        Assert.Equal(1, result.AddedOrUpdatedCount);
        Assert.Equal(3, result.DiscardedClutterCount);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "ScopeWheelZoom", "ScopeWheelZoom.dll")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "build-info.json")));
    }

    [Fact]
    public async Task PinVersion_PersistsAcrossReloadExportAndManualUpdate()
    {
        await _store.LoadAsync();
        string zip1 = CreateZip("pin-v1.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/PinMod.dll"] = "v1"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(zip1, new ModInstallRequest
        {
            ModId = "9001",
            Name = "PinMod",
            Version = "1.0.0",
            ForgeId = 9001
        });

        Assert.False(_store.GetSnapshot().Mods["9001"].PinVersion);
        await _store.SetPinVersionAsync("9001", true);

        var reloaded = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        await reloaded.LoadAsync();
        Assert.True(reloaded.GetSnapshot().Mods["9001"].PinVersion);

        var exported = ServerConfigExport.FromManifest(reloaded.GetSnapshot());
        Assert.True(exported.Mods.Single(m => m.ModId == "9001").PinVersion);

        // Manual update preserves existing pin unless explicitly cleared.
        string zip2 = CreateZip("pin-v2.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/PinMod.dll"] = "v2"
        });
        var updated = await _installer.InstallOrUpdateFromArchiveAsync(zip2, new ModInstallRequest
        {
            ModId = "9001",
            Name = "PinMod",
            Version = "1.1.0",
            ForgeId = 9001
        });
        Assert.True(updated.Entry.PinVersion);
    }

    [Fact]
    public async Task ApplySelfUpdateFromArchive_UpdatesSelfPreservesConfigAndRejectsForeignFiles()
    {
        await _store.LoadAsync();

        string existingConfig = Path.Combine(_paths.ModFolder, "config.json");
        string legacyDll = Path.Combine(_paths.ModFolder, "EbiFetch.dll");
        await File.WriteAllTextAsync(existingConfig, "{\"custom\":true}");
        await File.WriteAllTextAsync(legacyDll, "legacy-server-dll");

        string selfZip = CreateZip("ebifetch-self-2.0.2.zip", new Dictionary<string, string>
        {
            ["SPT_Runtime/user/mods/EbiFetch/EbiFetchServer.dll"] = "server-2.0.2",
            ["SPT_Runtime/user/mods/EbiFetch/config.json"] = "{\"default\":true}",
            ["SPT_Runtime/user/mods/EbiFetch/client/ebifetch-ui"] = "ui-2.0.2",
            ["BepInEx/plugins/EbiFetch.dll"] = "client-2.0.2"
        });

        var res = await _installer.ApplySelfUpdateFromArchiveAsync(selfZip, "2.0.2");
        Assert.Equal("2.0.2", res.Version);
        Assert.True(res.PreservedConfig);
        Assert.Equal(3, res.UpdatedFileCount);
        Assert.True(_store.RestartRequired);
        Assert.Equal("server-2.0.2", await File.ReadAllTextAsync(Path.Combine(_paths.ModFolder, "EbiFetchServer.dll")));
        Assert.Equal("client-2.0.2", await File.ReadAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "EbiFetch.dll")));
        Assert.Equal("{\"custom\":true}", await File.ReadAllTextAsync(existingConfig));
        Assert.False(File.Exists(legacyDll));

        // Archive attempting to write outside EbiFetch must be rejected before touching disk.
        string badZip = CreateZip("ebifetch-bad.zip", new Dictionary<string, string>
        {
            ["SPT_Runtime/user/mods/EbiFetch/EbiFetchServer.dll"] = "server",
            ["BepInEx/plugins/EbiFetch.dll"] = "client",
            ["BepInEx/plugins/OtherMod.dll"] = "sneaky"
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => _installer.ApplySelfUpdateFromArchiveAsync(badZip, "2.0.3"));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "OtherMod.dll")));
    }

    [Fact]
    public async Task Audit_TrackedMarkdownLicense_PreservedAcrossZipSevenZipAndReconcile()
    {
        await _store.LoadAsync();

        string zip = CreateZip("licensed-mod.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/Test/Example.dll"] = "dll-bytes",
            ["BepInEx/plugins/Test/LICENSE.md"] = "MIT License",
            ["BepInEx/plugins/Test/README.md"] = "should-be-discarded"
        });

        var res = await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "licensed-zip",
            Name = "Licensed ZIP",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        Assert.Contains(res.Entry.Files, f => f.RelativePath == "BepInEx/plugins/Test/Example.dll");
        Assert.Contains(res.Entry.Files, f => f.RelativePath == "BepInEx/plugins/Test/LICENSE.md");
        Assert.DoesNotContain(res.Entry.Files, f => f.RelativePath == "BepInEx/plugins/Test/README.md");

        // Later rehash and unmanaged disk scan must retain the tracked LICENSE.md and ignore README.md.
        var rehashed = await _store.RehashModifiedFilesAsync();
        Assert.Contains(rehashed.Mods["licensed-zip"].Files, f => f.RelativePath == "BepInEx/plugins/Test/LICENSE.md");

        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "Test", "README.md"), "disk-readme");
        await _installer.UnmanageModsAsync(["licensed-zip"]);
        var scanned = new DiskAdoptionService(_paths).ScanUnmanaged(_store.GetSnapshot());
        var candidate = Assert.Single(scanned);
        Assert.Contains("BepInEx/plugins/Test/LICENSE.md", candidate.RelativePaths);
        Assert.DoesNotContain("BepInEx/plugins/Test/README.md", candidate.RelativePaths);

        // Also verify 7z archive preserves tracked LICENSE.md.
        string bundled7zzs = Path.Combine(AppContext.BaseDirectory, "tools", "linux-x64", "7zzs");
        if (OperatingSystem.IsLinux() && File.Exists(bundled7zzs))
        {
            string srcDir = Path.Combine(_tempRoot, "7z-lic-src");
            Directory.CreateDirectory(Path.Combine(srcDir, "BepInEx", "plugins", "Lic7z"));
            await File.WriteAllTextAsync(Path.Combine(srcDir, "BepInEx", "plugins", "Lic7z", "Plugin.dll"), "7z-dll");
            await File.WriteAllTextAsync(Path.Combine(srcDir, "BepInEx", "plugins", "Lic7z", "LICENSE.md"), "7z-license");
            await File.WriteAllTextAsync(Path.Combine(srcDir, "BepInEx", "plugins", "Lic7z", "README.md"), "7z-readme");

            string sevenZipPath = Path.Combine(_tempRoot, "licensed-7z.7z");
            var psi = new ProcessStartInfo(bundled7zzs) { WorkingDirectory = srcDir, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("a");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add(sevenZipPath);
            psi.ArgumentList.Add("BepInEx");
            using var proc = Process.Start(psi)!;
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);

            var res7z = await _installer.InstallOrUpdateFromArchiveAsync(sevenZipPath, new ModInstallRequest
            {
                ModId = "licensed-7z",
                Name = "Licensed 7z",
                Tier = ModTiers.Enforced,
                Version = "1.0.0"
            });
            Assert.Contains(res7z.Entry.Files, f => f.RelativePath == "BepInEx/plugins/Lic7z/LICENSE.md");
            Assert.DoesNotContain(res7z.Entry.Files, f => f.RelativePath == "BepInEx/plugins/Lic7z/README.md");
        }
    }

    [Fact]
    public async Task Audit_PinVersion_RoundTripsExportAndPreservesExistingPinWhenBackupOmitsField()
    {
        await _store.LoadAsync();

        string zip = CreateZip("pin-mod.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/PinMod/PinMod.dll"] = "pin-bytes"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(zip, new ModInstallRequest
        {
            ModId = "900",
            Name = "PinMod",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        await _store.SetPinVersionAsync("900", true);
        Assert.True(_store.GetSnapshot().Mods["900"].PinVersion);

        // Export captures explicit pinVersion=true and round-trips through JSON.
        string json = System.Text.Json.JsonSerializer.Serialize(
            ServerConfigExport.FromManifest(_store.GetSnapshot()),
            ManifestDocument.JsonOptions);
        var parsed = ServerConfigExport.Parse(json);
        var exported = Assert.Single(parsed.Mods);
        Assert.True(exported.PinVersion);
        Assert.True(exported.ResolveEffectivePinVersion(existingPin: false));

        // Explicit false overrides an existing pin.
        var explicitUnpin = exported with { PinVersion = false };
        Assert.False(explicitUnpin.ResolveEffectivePinVersion(existingPin: true));

        // Older pre-2.0.1 export JSON missing "pinVersion" deserializes as null and preserves an existing pin.
        const string legacyJson = """
        {
          "schemaVersion": 1,
          "mods": [
            { "modId": "900", "name": "PinMod", "version": "1.0.0", "tier": "enforced" }
          ]
        }
        """;
        var legacy = ServerConfigExport.Parse(legacyJson);
        var legacyMod = Assert.Single(legacy.Mods);
        Assert.Null(legacyMod.PinVersion);
        Assert.True(legacyMod.ResolveEffectivePinVersion(existingPin: true));
        Assert.False(legacyMod.ResolveEffectivePinVersion(existingPin: false));
    }

    [Fact]
    public void Audit_ClientStatusEvaluateRecord_UsesPrecisePolicyWordingAndKeepsStatesDistinct()
    {
        var manifest = new ManifestDocument { AutoSyncClientPlugin = false };
        string expectedFp = ClientStatusService.ComputeExpectedFingerprint(manifest, isHeadless: false, enabledOptionalMods: []);
        var ts = new DateTimeOffset(2026, 12, 29, 22, 0, 0, TimeSpan.Zero);

        var compliant = ClientStatusService.EvaluateRecord(
            new ClientStatusRecord { ProfileId = "p1", LastSeenUtc = ts, LastSyncOutcome = SyncOutcomes.Compliant, SyncFingerprint = expectedFp },
            "Alice", manifest, null);
        Assert.Equal(ComplianceStates.Compliant, compliant.ComplianceState);
        Assert.Equal("Last successful sync matched the current server policy.", compliant.Reason);
        Assert.Equal(ts, compliant.LastSeenUtc);

        var restart = ClientStatusService.EvaluateRecord(
            new ClientStatusRecord { ProfileId = "p2", LastSeenUtc = ts, LastSyncOutcome = SyncOutcomes.RestartPending, SyncFingerprint = expectedFp },
            "Bob", manifest, null);
        Assert.Equal(ComplianceStates.RestartPending, restart.ComplianceState);

        var stale = ClientStatusService.EvaluateRecord(
            new ClientStatusRecord { ProfileId = "p3", LastSeenUtc = ts, LastSyncOutcome = SyncOutcomes.Compliant, SyncFingerprint = "old-fp" },
            "Cara", manifest, null);
        Assert.Equal(ComplianceStates.OutOfDate, stale.ComplianceState);

        var err = ClientStatusService.EvaluateRecord(
            new ClientStatusRecord { ProfileId = "p4", LastSeenUtc = ts, LastSyncOutcome = SyncOutcomes.Error, SyncFingerprint = expectedFp, ErrorMessage = "disk full" },
            "Dan", manifest, null);
        Assert.Equal(ComplianceStates.Error, err.ComplianceState);
        Assert.Equal("disk full", err.Reason);
    }

    [Fact]
    public async Task Install_AllowsParentModAndAddonToCoOwnLicenseFile_AndReferenceCountsDeletion()
    {
        await _store.LoadAsync();

        string addonZip = CreateZip("thatslit-fika.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/ThatsLit/ThatsLit.Sync.dll"] = "sync-dll",
            ["BepInEx/plugins/ThatsLit/LICENSE"] = "MIT License (addon)"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(addonZip, new ModInstallRequest
        {
            ModId = "addon-247",
            Name = "That's Lit_fika",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        // Parent mod installs into the same folder with its own DLL and a shared LICENSE path.
        string parentZip = CreateZip("thatslit-core.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/ThatsLit/ThatsLit.Core.dll"] = "core-dll",
            ["BepInEx/plugins/ThatsLit/LICENSE"] = "MIT License (parent)"
        });
        await _installer.InstallOrUpdateFromArchiveAsync(parentZip, new ModInstallRequest
        {
            ModId = "3450",
            Name = "That's Lit",
            Tier = ModTiers.Enforced,
            Version = "1.500.2"
        });

        var snap = _store.GetSnapshot();
        Assert.True(snap.Mods.ContainsKey("addon-247"));
        Assert.True(snap.Mods.ContainsKey("3450"));

        // Both mods agree on the exact on-disk LICENSE SHA-256 so clients never see a hash conflict.
        string addonLicSha = snap.Mods["addon-247"].Files.Single(f => f.RelativePath == "BepInEx/plugins/ThatsLit/LICENSE").Sha256;
        string parentLicSha = snap.Mods["3450"].Files.Single(f => f.RelativePath == "BepInEx/plugins/ThatsLit/LICENSE").Sha256;
        Assert.Equal(parentLicSha, addonLicSha);

        string licDiskPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "ThatsLit", "LICENSE");
        string coreDiskPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "ThatsLit", "ThatsLit.Core.dll");
        string syncDiskPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "ThatsLit", "ThatsLit.Sync.dll");
        Assert.True(File.Exists(coreDiskPath));
        Assert.True(File.Exists(syncDiskPath));
        Assert.True(File.Exists(licDiskPath));

        // Non-LICENSE overlap (e.g. another mod shipping ThatsLit.Core.dll) must STILL be rejected.
        string clashZip = CreateZip("clash.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/ThatsLit/ThatsLit.Core.dll"] = "clashing-dll"
        });
        await Assert.ThrowsAsync<ModOwnershipConflictException>(() =>
            _installer.InstallOrUpdateFromArchiveAsync(clashZip, new ModInstallRequest
            {
                ModId = "9999",
                Name = "Clashing Mod",
                Tier = ModTiers.Enforced,
                Version = "1.0.0"
            }));

        // Deleting the addon removes ThatsLit.Sync.dll but preserves LICENSE because 3450 still tracks it.
        await _installer.DeleteModAsync("addon-247");
        Assert.False(File.Exists(syncDiskPath));
        Assert.True(File.Exists(coreDiskPath));
        Assert.True(File.Exists(licDiskPath));

        // Deleting the last owner (3450) removes both ThatsLit.Core.dll and LICENSE cleanly.
        await _installer.DeleteModAsync("3450");
        Assert.False(File.Exists(coreDiskPath));
        Assert.False(File.Exists(licDiskPath));
    }

    [Fact]
    public async Task SelfUpdateMovesSharpCompressIntoPrivateEbiLibAndCleansLegacyTopLevelCopy()
    {
        await _store.LoadAsync();
        string legacySharp = Path.Combine(_paths.ModFolder, "SharpCompress.dll");
        await File.WriteAllTextAsync(legacySharp, "old-top-level-sharpcompress");

        string zip = CreateZip("self-ebilib.zip", new Dictionary<string, string>
        {
            ["SPT_Runtime/user/mods/EbiFetch/EbiFetchServer.dll"] = "server-bin",
            ["SPT_Runtime/user/mods/EbiFetch/ebi-lib/SharpCompress.dll"] = "private-sharpcompress",
            ["BepInEx/plugins/EbiFetch.dll"] = "client-bin"
        });

        await _installer.ApplySelfUpdateFromArchiveAsync(zip, "2.0.5");

        Assert.False(File.Exists(legacySharp));
        string expectedPrivate = Path.Combine(_paths.ModFolder, "ebi-lib", "SharpCompress.dll");
        Assert.True(File.Exists(expectedPrivate));
        Assert.Equal(expectedPrivate, EbiFetch.Server.EbiFetchServer.ResolvePrivateDependencyPath(
            Path.Combine(_paths.ModFolder, "EbiFetchServer.dll"), "SharpCompress"));
        Assert.Null(EbiFetch.Server.EbiFetchServer.ResolvePrivateDependencyPath(
            Path.Combine(_paths.ModFolder, "EbiFetchServer.dll"), "SomeOtherAssembly"));
    }

    [Fact]
    public async Task AutoCleanupLegacyTopLevelSharpCompressOnStartup_RequiresPrivateCopyAndNotifiesWithoutThrowing()
    {
        await _store.LoadAsync();
        Assert.False(_installer.HasLegacyTopLevelSharpCompress());

        var noop = await _installer.CleanupLegacyTopLevelSharpCompressOnStartupAsync();
        Assert.False(noop.Removed);
        Assert.Null(_installer.StartupCleanupNotice);
        Assert.False(_store.RestartRequired);

        string legacy = Path.Combine(_paths.ModFolder, "SharpCompress.dll");
        await File.WriteAllTextAsync(legacy, "legacy-2.0");
        Assert.True(_installer.HasLegacyTopLevelSharpCompress());

        // Refuse removal if ebi-lib/SharpCompress.dll is absent, surfacing a warning notice without crashing startup.
        var skipped = await _installer.CleanupLegacyTopLevelSharpCompressOnStartupAsync();
        Assert.False(skipped.Removed);
        Assert.True(File.Exists(legacy));
        Assert.False(_store.RestartRequired);
        Assert.Contains("ebi-lib/SharpCompress.dll is missing", _installer.StartupCleanupNotice);

        // Once ebi-lib/SharpCompress.dll exists, startup cleanup deletes the legacy copy, notifies, and marks restart required.
        string privateDir = Path.Combine(_paths.ModFolder, "ebi-lib");
        Directory.CreateDirectory(privateDir);
        string privateCopy = Path.Combine(privateDir, "SharpCompress.dll");
        await File.WriteAllTextAsync(privateCopy, "private-2.0.5");

        var removed = await _installer.CleanupLegacyTopLevelSharpCompressOnStartupAsync();
        Assert.True(removed.Removed);
        Assert.False(File.Exists(legacy));
        Assert.False(_installer.HasLegacyTopLevelSharpCompress());
        Assert.True(File.Exists(privateCopy));
        Assert.True(_store.RestartRequired);
        Assert.Contains("automatically", _installer.StartupCleanupNotice);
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

    private sealed class SyncProgressCollector(System.Collections.Concurrent.ConcurrentBag<ModInstallProgress> bag)
        : IProgress<ModInstallProgress>
    {
        public void Report(ModInstallProgress value) => bag.Add(value);
    }
}
