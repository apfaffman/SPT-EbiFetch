using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EbiFetch.Tests;

public sealed class DiskAdoptionAndReconcileTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServerPathService _paths;
    private readonly ManifestStore _store;
    private readonly ModInstallerService _installer;
    private readonly DiskAdoptionService _adoption;

    public DiskAdoptionAndReconcileTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-adopt-{Guid.NewGuid():N}");
        string modFolder = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch");
        Directory.CreateDirectory(modFolder);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "config"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "patchers"));

        _paths = new ServerPathService(_tempRoot, "SPT_Runtime", modFolder);
        _store = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        _installer = new ModInstallerService(_paths, _store, NullLogger<ModInstallerService>.Instance);
        _adoption = new DiskAdoptionService(_paths);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task ExportAndTryAdoptFromDisk_MatchesDllsPreservesEditedConfigAndRejectsMismatchedDll()
    {
        await _store.LoadAsync();

        string dllRel = "BepInEx/plugins/BotTraversal/BotTraversal.dll";
        string cfgRel = "BepInEx/plugins/BotTraversal/Data/bottraversal.options.json";
        string srvRel = "SPT_Runtime/user/mods/BotTraversalServer/BotTraversalServer.dll";
        string srvCfgRel = "SPT_Runtime/user/mods/BotTraversalServer/config/settings.jsonc";

        WriteFile(dllRel, "dll-bytes-v2");
        WriteFile(cfgRel, "{\"custom\":true}");
        WriteFile(srvRel, "server-dll-v2");
        WriteFile(srvCfgRel, "// admin tweaked\n{\"rate\":5}");

        // Friend's export has identical DLL hashes, but default config hashes.
        var expectedFiles = new List<ModFileEntry>
        {
            new() { RelativePath = dllRel, Sha256 = Sha("dll-bytes-v2"), Size = "dll-bytes-v2".Length, Side = FileSides.Client },
            new() { RelativePath = cfgRel, Sha256 = Sha("{\"custom\":false}"), Size = "{\"custom\":false}".Length, Side = FileSides.Client },
            new() { RelativePath = srvRel, Sha256 = Sha("server-dll-v2"), Size = "server-dll-v2".Length, Side = FileSides.Server },
            new() { RelativePath = srvCfgRel, Sha256 = Sha("{\"rate\":1}"), Size = "{\"rate\":1}".Length, Side = FileSides.Server }
        };

        var req = new ModInstallRequest
        {
            ModId = "3312",
            Name = "Bot Traversal",
            Version = "2.1.0",
            Tier = ModTiers.Enforced,
            SyncToHeadless = true,
            ForgeId = 3312
        };

        var adopted = await _installer.TryAdoptFromDiskAsync(req, expectedFiles);
        Assert.NotNull(adopted);
        Assert.False(adopted!.RestartRequired);
        Assert.Equal(2, adopted.PreservedConfigCount);
        Assert.Equal(4, adopted.Entry.Files.Count);

        // Existing configs on disk were NOT overwritten and their actual on-disk hashes were recorded.
        Assert.Equal("{\"custom\":true}", File.ReadAllText(FullPath(cfgRel)));
        Assert.Equal(Sha("{\"custom\":true}"), adopted.Entry.Files.Single(f => f.RelativePath == cfgRel).Sha256);

        // ServerConfigExport now carries Files for downstream friends.
        var export = ServerConfigExport.FromManifest(_store.GetSnapshot());
        Assert.Single(export.Mods);
        Assert.Equal(4, export.Mods[0].Files?.Count);

        // Mismatched non-config DLL returns null (caller should download from Forge).
        var wrongVersion = new List<ModFileEntry>
        {
            new() { RelativePath = "BepInEx/plugins/Other.dll", Sha256 = Sha("v2"), Size = 2, Side = FileSides.Client }
        };
        WriteFile("BepInEx/plugins/Other.dll", "v1");
        var mismatch = await _installer.TryAdoptFromDiskAsync(
            new ModInstallRequest { ModId = "other", Name = "Other", Version = "2.0.0" },
            wrongVersion);
        Assert.Null(mismatch);
    }

    [Fact]
    public async Task InstallFromArchive_PreserveExistingConfigs_KeepsDiskConfigsAndRecordsActualHash()
    {
        await _store.LoadAsync();

        string cfgRel = "BepInEx/config/mymod.cfg";
        string jsonRel = "BepInEx/plugins/MyMod/options.json";
        WriteFile(cfgRel, "user=kept");
        WriteFile(jsonRel, "{\"kept\":1}");

        string zipPath = CreateZip("mymod.zip", new Dictionary<string, string>
        {
            ["BepInEx/plugins/MyMod/MyMod.dll"] = "new-dll",
            ["BepInEx/plugins/MyMod/options.json"] = "{\"kept\":0}",
            ["BepInEx/config/mymod.cfg"] = "user=default"
        });

        var result = await _installer.InstallOrUpdateFromArchiveAsync(zipPath, new ModInstallRequest
        {
            ModId = "mymod",
            Name = "MyMod",
            Version = "1.0.0",
            PreserveExistingConfigs = true
        });

        Assert.Equal(2, result.PreservedConfigCount);
        Assert.Equal("user=kept", File.ReadAllText(FullPath(cfgRel)));
        Assert.Equal("{\"kept\":1}", File.ReadAllText(FullPath(jsonRel)));
        Assert.Equal("new-dll", File.ReadAllText(FullPath("BepInEx/plugins/MyMod/MyMod.dll")));
        Assert.Equal(Sha("user=kept"), result.Entry.Files.Single(f => f.RelativePath == cfgRel).Sha256);
    }

    [Fact]
    public async Task DiskAdoptionService_ScansUnmanagedExcludesProtectedAndAdoptsPairedMod()
    {
        await _store.LoadAsync();

        // Protected / core / clutter files that MUST be ignored by ScanUnmanaged
        WriteFile("SPT_Runtime/user/mods/EbiFetch/EbiFetch.dll", "self");
        WriteFile("BepInEx/plugins/EbiFetch.dll", "self-client");
        WriteFile("BepInEx/plugins/spt/spt-core.dll", "spt-core");
        WriteFile("BepInEx/patchers/spt-prepatch.dll", "prepatch");
        WriteFile("BepInEx/plugins/Fika/Fika.Headless.dll", "headless");
        WriteFile("BepInEx/config/BepInEx.cfg", "bepinex");
        WriteFile("BepInEx/config/ebifetch-prefs.json", "{}");

        // Unmanaged paired server + client mod + loose plugin + clutter README
        WriteFile("SPT_Runtime/user/mods/CoolServer/CoolServer.dll", "srv-bin");
        WriteFile("SPT_Runtime/user/mods/CoolServer/README.md", "clutter");
        WriteFile("BepInEx/plugins/CoolClient/CoolClient.dll", "cli-bin");
        WriteFile("BepInEx/plugins/LoosePlugin.dll", "loose-bin");

        var discovered = _adoption.ScanUnmanaged(_store.GetSnapshot());
        Assert.Equal(3, discovered.Count);
        Assert.Contains(discovered, d => d.Key == "SPT_Runtime/user/mods/CoolServer" && d.Side == FileSides.Server && d.RelativePaths.Count == 1);
        Assert.Contains(discovered, d => d.Key == "BepInEx/plugins/CoolClient" && d.Side == FileSides.Client && d.RelativePaths.Count == 1);
        Assert.Contains(discovered, d => d.Key == "BepInEx/plugins/LoosePlugin.dll" && d.Side == FileSides.Client);

        // Adopt CoolServer + CoolClient together as one unified mod
        var serverItem = discovered.Single(d => d.Key == "SPT_Runtime/user/mods/CoolServer");
        var clientItem = discovered.Single(d => d.Key == "BepInEx/plugins/CoolClient");
        var pairedFiles = serverItem.RelativePaths.Select(p => (p, serverItem.Side))
            .Concat(clientItem.RelativePaths.Select(p => (p, clientItem.Side)))
            .ToList();

        var res = await _installer.AdoptFilesFromDiskAsync(new ModInstallRequest
        {
            ModId = "cool-mod",
            Name = "Cool Mod",
            Version = "1.2.3",
            Tier = ModTiers.Enforced
        }, pairedFiles);

        Assert.Equal(2, res.Entry.Files.Count);
        Assert.False(res.RestartRequired);

        // Runtime-generated configs/caches inside already-owned server/client folders must NOT resurface as unmanaged mods,
        // while an unmanaged addon .dll dropped into an owned folder IS surfaced cleanly on its own.
        WriteFile("SPT_Runtime/user/mods/CoolServer/config/runtime.jsonc", "{\"generated\":true}");
        WriteFile("SPT_Runtime/user/mods/CoolServer/history/session1.json", "{}");
        WriteFile("BepInEx/plugins/CoolClient/CoolClient.Addon.dll", "addon-bin");

        var remaining = _adoption.ScanUnmanaged(_store.GetSnapshot());
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, d => d.Key == "BepInEx/plugins/LoosePlugin.dll");
        Assert.Contains(remaining, d => d.Key == "BepInEx/plugins/CoolClient/CoolClient.Addon.dll");
        Assert.DoesNotContain(remaining, d => d.Key.Contains("CoolServer", StringComparison.OrdinalIgnoreCase));
    }

    private string FullPath(string canonicalRel) =>
        Path.Combine(_tempRoot, canonicalRel.Replace('/', Path.DirectorySeparatorChar));

    private void WriteFile(string canonicalRel, string content)
    {
        string full = FullPath(canonicalRel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static string Sha(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private string CreateZip(string fileName, Dictionary<string, string> entries)
    {
        string path = Path.Combine(_tempRoot, fileName);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var w = new StreamWriter(entry.Open());
            w.Write(content);
        }
        return path;
    }
}
