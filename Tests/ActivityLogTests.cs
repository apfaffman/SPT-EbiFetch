using System.IO.Compression;
using System.Text;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EbiFetch.Tests;

public sealed class ActivityLogTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServerPathService _paths;
    private readonly ActivityLogService _activity;
    private readonly ManifestStore _store;
    private readonly ModInstallerService _installer;

    public ActivityLogTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-act-{Guid.NewGuid():N}");
        string modFolder = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch");
        Directory.CreateDirectory(modFolder);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "plugins"));

        _paths = new ServerPathService(_tempRoot, "SPT_Runtime", modFolder);
        _activity = new ActivityLogService(_paths, NullLogger<ActivityLogService>.Instance);
        _store = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance, _activity);
        _installer = new ModInstallerService(_paths, _store, NullLogger<ModInstallerService>.Instance, _activity);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task InstallerAndManifestStore_RecordInstallUpdateConfigAndDeleteNewestFirst()
    {
        await _store.LoadAsync();

        string v1Zip = CreateZip("v1.zip", "BepInEx/plugins/Demo.dll", "v1");
        await _installer.InstallOrUpdateFromArchiveAsync(v1Zip, new ModInstallRequest
        {
            ModId = "demo",
            Name = "Demo Mod",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        await _store.SetModTierAsync("demo", ModTiers.Optional);
        await _store.SetStrictPruningAsync(false);

        string v2Zip = CreateZip("v2.zip", "BepInEx/plugins/Demo.dll", "v2");
        await _installer.InstallOrUpdateFromArchiveAsync(v2Zip, new ModInstallRequest
        {
            ModId = "demo",
            Name = "Demo Mod",
            Tier = ModTiers.Optional,
            Version = "2.0.0"
        });

        await _installer.DeleteModAsync("demo");

        // Reload from disk to verify persistence across server restarts
        var reloaded = new ActivityLogService(_paths, NullLogger<ActivityLogService>.Instance);
        reloaded.Load();
        var entries = reloaded.GetRecent();

        Assert.Equal(5, entries.Count);
        Assert.Equal(ActivityActions.Delete, entries[0].Action);
        Assert.Contains("Deleted Demo Mod", entries[0].Summary);

        Assert.Equal(ActivityActions.Update, entries[1].Action);
        Assert.Contains("1.0.0 → 2.0.0", entries[1].Summary);

        Assert.Equal(ActivityActions.Config, entries[2].Action);
        Assert.Contains("Strict client pruning disabled", entries[2].Summary);

        Assert.Equal(ActivityActions.Config, entries[3].Action);
        Assert.Contains("enforced → optional", entries[3].Summary);

        Assert.Equal(ActivityActions.Install, entries[4].Action);
        Assert.Contains("Installed Demo Mod", entries[4].Summary);
    }

    [Fact]
    public void ActivityLog_CapsRetentionAndSupportsClear()
    {
        for (int i = 1; i <= 260; i++)
        {
            _activity.Record(ActivityActions.Install, $"mod-{i}", $"Mod {i}", $"Installed Mod {i}");
        }

        var entries = _activity.GetRecent();
        Assert.Equal(ActivityLogService.MaxRetainedEntries, entries.Count);
        Assert.Equal("mod-260", entries[0].ModId);
        Assert.Equal("mod-61", entries[^1].ModId);

        var reloaded = new ActivityLogService(_paths, NullLogger<ActivityLogService>.Instance);
        reloaded.Load();
        Assert.Equal(ActivityLogService.MaxRetainedEntries, reloaded.GetRecent().Count);
        Assert.Equal("mod-260", reloaded.GetRecent()[0].ModId);

        _activity.Clear();
        Assert.Empty(_activity.GetRecent());
        Assert.False(File.Exists(_paths.ActivityLogPath));
    }

    private string CreateZip(string fileName, string entryPath, string content)
    {
        string path = Path.Combine(_tempRoot, fileName);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry(entryPath).Open(), new UTF8Encoding(false));
        writer.Write(content);
        return path;
    }
}
