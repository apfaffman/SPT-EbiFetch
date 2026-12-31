using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PFAFFO.EbiFetch.Models;
using PFAFFO.EbiFetch.Services;
using Xunit;

namespace EbiFetch.ClientTests;

public sealed class ClientSyncTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _configDir;
    private readonly PrefsStore _prefsStore;

    public ClientSyncTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-cli-{Guid.NewGuid():N}");
        _configDir = Path.Combine(_tempRoot, "BepInEx", "config");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "plugins"));
        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "patchers"));
        _prefsStore = new PrefsStore(_configDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void PrefsStore_WritesExactSharedSchemaAndReloadsCleanly()
    {
        _prefsStore.SavePrefs(new ClientPrefs
        {
            ServerUrl = "https://127.0.0.1:6969/",
            ProfileId = "670000000000000000000001",
            UploadLogs = true,
            EnabledOptionalMods = ["opt-b", "opt-a", "opt-b"]
        });

        using (var raw = JsonDocument.Parse(File.ReadAllText(_prefsStore.PrefsPath)))
        {
            Assert.Equal(["serverUrl", "profileId", "uploadLogs", "enabledOptionalMods"], raw.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal("https://127.0.0.1:6969", raw.RootElement.GetProperty("serverUrl").GetString());
        }

        var loaded = _prefsStore.LoadPrefs();
        Assert.Equal("670000000000000000000001", loaded.ProfileId);
        Assert.True(loaded.UploadLogs);
        Assert.Equal(string.Empty, loaded.UploadToken);
        Assert.Equal(["opt-a", "opt-b"], loaded.EnabledOptionalMods);

        // Non-empty uploadToken persists and round-trips cleanly
        loaded.UploadToken = "  my-upload-token  ";
        _prefsStore.SavePrefs(loaded);
        using (var rawWithToken = JsonDocument.Parse(File.ReadAllText(_prefsStore.PrefsPath)))
        {
            Assert.Equal("my-upload-token", rawWithToken.RootElement.GetProperty("uploadToken").GetString());
        }
        Assert.Equal("my-upload-token", _prefsStore.LoadPrefs().UploadToken);
    }

    [Fact]
    public async Task SyncEngine_HandlesEnforcedOptionalHeadlessSeedIfMissingLedgerCleanupAndUnmanagedSafety()
    {
        // Pre-existing unmanaged user mod, user-customized .cfg, and plugin-local .json options file
        string unmanagedPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "UserOwnMod.dll");
        await File.WriteAllTextAsync(unmanagedPath, "hands-off");
        string existingCfgPath = Path.Combine(_configDir, "enforced.cfg");
        await File.WriteAllTextAsync(existingCfgPath, "user-custom=true");
        string existingPluginJsonPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "BotTraversal", "Data", "bottraversal.options.json");
        Directory.CreateDirectory(Path.GetDirectoryName(existingPluginJsonPath)!);
        await File.WriteAllTextAsync(existingPluginJsonPath, "{\"custom\":true}");
        string existingPluginJsoncPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "BotTraversal", "Data", "settings.jsonc");
        await File.WriteAllTextAsync(existingPluginJsoncPath, "// user comment\n{\"enabled\":true}");

        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BepInEx/plugins/CoreMod.dll"] = Encoding.UTF8.GetBytes("core-dll-v1"),
            ["BepInEx/config/enforced.cfg"] = Encoding.UTF8.GetBytes("default=false"),
            ["BepInEx/plugins/BotTraversal/Data/bottraversal.options.json"] = Encoding.UTF8.GetBytes("{\"custom\":false}"),
            ["BepInEx/plugins/BotTraversal/Data/settings.jsonc"] = Encoding.UTF8.GetBytes("// default\n{\"enabled\":false}"),
            ["BepInEx/plugins/OptMod/OptMod.dll"] = Encoding.UTF8.GetBytes("opt-dll-v1"),
            ["BepInEx/plugins/HeadlessOnly.dll"] = Encoding.UTF8.GetBytes("headless-ignored")
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["core"] = new()
                {
                    Name = "Core",
                    Tier = "enforced",
                    Version = "1.0.0",
                    ConfigPolicy = "seed_if_missing",
                    Files =
                    [
                        MakeFile("BepInEx/plugins/CoreMod.dll", serverFiles["BepInEx/plugins/CoreMod.dll"], "client"),
                        MakeFile("BepInEx/config/enforced.cfg", serverFiles["BepInEx/config/enforced.cfg"], "client"),
                        MakeFile("BepInEx/plugins/BotTraversal/Data/bottraversal.options.json", serverFiles["BepInEx/plugins/BotTraversal/Data/bottraversal.options.json"], "client"),
                        MakeFile("BepInEx/plugins/BotTraversal/Data/settings.jsonc", serverFiles["BepInEx/plugins/BotTraversal/Data/settings.jsonc"], "client"),
                        MakeFile("SPT_Runtime/user/mods/Core/Server.dll", Encoding.UTF8.GetBytes("srv"), "server")
                    ]
                },
                ["opt-1"] = new()
                {
                    Name = "Optional One",
                    Tier = "optional",
                    Version = "1.0.0",
                    Files =
                    [
                        MakeFile("BepInEx/plugins/OptMod/OptMod.dll", serverFiles["BepInEx/plugins/OptMod/OptMod.dll"], "client")
                    ]
                },
                ["headless-1"] = new()
                {
                    Name = "Headless Mod",
                    Tier = "headless",
                    Version = "1.0.0",
                    Files =
                    [
                        MakeFile("BepInEx/plugins/HeadlessOnly.dll", serverFiles["BepInEx/plugins/HeadlessOnly.dll"], "client")
                    ]
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);

        // Run 1: opt-1 enabled
        var prefs = new ClientPrefs
        {
            ServerUrl = "https://127.0.0.1:6969",
            EnabledOptionalMods = ["opt-1"]
        };

        var r1 = await engine.SyncAsync(prefs);
        Assert.Equal(2, r1.Added);
        Assert.Equal(0, r1.Updated);
        Assert.Equal(0, r1.Removed);
        Assert.Equal(3, r1.SkippedConfig);
        Assert.True(r1.RestartRequired);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "CoreMod.dll")));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "OptMod", "OptMod.dll")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "HeadlessOnly.dll")));
        // Pre-existing user configs (.cfg and plugin-local .json/.jsonc) preserved by seed_if_missing!
        Assert.Equal("user-custom=true", await File.ReadAllTextAsync(existingCfgPath));
        Assert.Equal("{\"custom\":true}", await File.ReadAllTextAsync(existingPluginJsonPath));
        Assert.Equal("// user comment\n{\"enabled\":true}", await File.ReadAllTextAsync(existingPluginJsoncPath));

        // Run 2: opt-1 disabled -> OptMod.dll removed & folder pruned; UserOwnMod.dll and enforced.cfg untouched!
        prefs.EnabledOptionalMods = [];
        var r2 = await engine.SyncAsync(prefs);
        Assert.Equal(0, r2.Added);
        Assert.Equal(0, r2.Updated);
        Assert.Equal(1, r2.Removed);
        Assert.True(r2.RestartRequired);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "OptMod", "OptMod.dll")));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "OptMod")));
        Assert.True(File.Exists(unmanagedPath));
        Assert.Equal("user-custom=true", await File.ReadAllTextAsync(existingCfgPath));
    }

    [Fact]
    public async Task SyncEngine_StrictPruning_RemovesUnmanagedModsWhileProtectingCoreAndRuntimeData()
    {
        // Protected SPT core + EbiFetch + user config
        string sptCore = Path.Combine(_tempRoot, "BepInEx", "plugins", "spt", "spt-core.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(sptCore)!);
        await File.WriteAllTextAsync(sptCore, "spt-core");
        string sptPrepatch = Path.Combine(_tempRoot, "BepInEx", "patchers", "spt-prepatch.dll");
        await File.WriteAllTextAsync(sptPrepatch, "prepatch");
        string selfDll = Path.Combine(_tempRoot, "BepInEx", "plugins", "EbiFetch.dll");
        await File.WriteAllTextAsync(selfDll, "ebifetch");
        string userCfg = Path.Combine(_configDir, "player.cfg");
        await File.WriteAllTextAsync(userCfg, "keep=1");

        // Approved mod with runtime JSON + rogue DLL dropped inside its folder
        byte[] approvedBytes = Encoding.UTF8.GetBytes("approved-mod-v1");
        string approvedDir = Path.Combine(_tempRoot, "BepInEx", "plugins", "ApprovedMod");
        Directory.CreateDirectory(approvedDir);
        string runtimeJson = Path.Combine(approvedDir, "presets.json");
        await File.WriteAllTextAsync(runtimeJson, "{}");
        string rogueInsideApproved = Path.Combine(approvedDir, "Cheat.dll");
        await File.WriteAllTextAsync(rogueInsideApproved, "cheat");

        // Unmanaged loose DLL + unmanaged mod folder + unmanaged patcher
        string looseCheat = Path.Combine(_tempRoot, "BepInEx", "plugins", "Wallhack.dll");
        await File.WriteAllTextAsync(looseCheat, "wallhack");
        string unmanagedDir = Path.Combine(_tempRoot, "BepInEx", "plugins", "UnapprovedPack");
        Directory.CreateDirectory(unmanagedDir);
        string unmanagedNestedDll = Path.Combine(unmanagedDir, "Pack.dll");
        string unmanagedNestedAsset = Path.Combine(unmanagedDir, "assets.bundle");
        await File.WriteAllTextAsync(unmanagedNestedDll, "pack");
        await File.WriteAllTextAsync(unmanagedNestedAsset, "bundle");
        string roguePatcher = Path.Combine(_tempRoot, "BepInEx", "patchers", "RoguePatcher.dll");
        await File.WriteAllTextAsync(roguePatcher, "patcher");
        string leftoverOldDir = Path.Combine(_tempRoot, "BepInEx", "plugins", "OldLockedMod");
        Directory.CreateDirectory(leftoverOldDir);
        await File.WriteAllTextAsync(Path.Combine(leftoverOldDir, "Old.dll.abc.ebifetch-old"), "old");
        string emptyRemnantDir = Path.Combine(_tempRoot, "BepInEx", "plugins", "EmptyRemnant", "Sub");
        Directory.CreateDirectory(emptyRemnantDir);

        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BepInEx/plugins/ApprovedMod/Approved.dll"] = approvedBytes
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            StrictPruning = true,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["approved"] = new()
                {
                    Name = "Approved",
                    Tier = "enforced",
                    Version = "1.0.0",
                    Files = [MakeFile("BepInEx/plugins/ApprovedMod/Approved.dll", approvedBytes, "client")]
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);

        var res = await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });

        Assert.Equal(1, res.Added);
        Assert.Equal(5, res.Removed); // Cheat.dll, Wallhack.dll, Pack.dll, assets.bundle, RoguePatcher.dll
        Assert.True(res.RestartRequired);

        // Unmanaged files and empty remnant folders removed
        Assert.False(File.Exists(rogueInsideApproved));
        Assert.False(File.Exists(looseCheat));
        Assert.False(Directory.Exists(unmanagedDir));
        Assert.False(File.Exists(roguePatcher));
        Assert.False(Directory.Exists(leftoverOldDir));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "EmptyRemnant")));

        // Protected core, self, config, and runtime data inside approved folder preserved
        Assert.True(File.Exists(sptCore));
        Assert.True(File.Exists(sptPrepatch));
        Assert.True(File.Exists(selfDll));
        Assert.True(File.Exists(userCfg));
        Assert.True(File.Exists(runtimeJson));
    }

    [Fact]
    public async Task SyncEngine_HeadlessMode_SyncsOnlyHeadlessTaggedEnforcedModsAndProtectsFikaHeadless()
    {
        string fikaHeadless = Path.Combine(_tempRoot, "BepInEx", "plugins", "Fika", "Fika.Headless.dll");
        string fikaCore = Path.Combine(_tempRoot, "BepInEx", "plugins", "Fika", "Fika.Core.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(fikaHeadless)!);
        await File.WriteAllTextAsync(fikaHeadless, "fika-headless");
        await File.WriteAllTextAsync(fikaCore, "fika-core");

        byte[] sharedBytes = Encoding.UTF8.GetBytes("sain-shared");
        byte[] uiOnlyBytes = Encoding.UTF8.GetBytes("ui-only");
        byte[] optBytes = Encoding.UTF8.GetBytes("opt-fx");

        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BepInEx/plugins/SAIN/SAIN.dll"] = sharedBytes,
            ["BepInEx/plugins/UIFixes.dll"] = uiOnlyBytes,
            ["BepInEx/plugins/OptFX.dll"] = optBytes
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            StrictPruning = true,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["sain"] = new()
                {
                    Name = "SAIN",
                    Tier = "enforced",
                    SyncToHeadless = true,
                    Files = [MakeFile("BepInEx/plugins/SAIN/SAIN.dll", sharedBytes, "client")]
                },
                ["uifixes"] = new()
                {
                    Name = "UI Fixes",
                    Tier = "enforced",
                    SyncToHeadless = false,
                    Files = [MakeFile("BepInEx/plugins/UIFixes.dll", uiOnlyBytes, "client")]
                },
                ["optfx"] = new()
                {
                    Name = "Opt FX",
                    Tier = "optional",
                    Files = [MakeFile("BepInEx/plugins/OptFX.dll", optBytes, "client")]
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);

        // Auto-detects headless from Fika.Headless.dll
        Assert.True(SyncEngine.DetectHeadless(_tempRoot));
        var res = await engine.SyncAsync(new ClientPrefs
        {
            ServerUrl = "https://127.0.0.1:6969",
            EnabledOptionalMods = ["optfx"]
        });

        Assert.Equal(1, res.Added);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "SAIN", "SAIN.dll")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "UIFixes.dll")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "OptFX.dll")));
        Assert.True(File.Exists(fikaHeadless));
        Assert.True(File.Exists(fikaCore));
    }

    [Fact]
    public async Task SyncEngine_SyncServerModsToClients_RespectsToggleAndCleansUpOnDisable()
    {
        byte[] srvBytes = Encoding.UTF8.GetBytes("server-mod-dll");
        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["SPT_Runtime/user/mods/MyServerMod/Server.dll"] = srvBytes
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            SyncServerModsToClients = true,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["srv-mod"] = new()
                {
                    Name = "My Server Mod",
                    Tier = "enforced",
                    Files = [MakeFile("SPT_Runtime/user/mods/MyServerMod/Server.dll", srvBytes, "server")]
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);

        var r1 = await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });
        Assert.Equal(1, r1.Added);
        Assert.False(r1.RestartRequired); // server-side DLLs don't require BepInEx client restart
        string expectedPath = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "MyServerMod", "Server.dll");
        Assert.True(File.Exists(expectedPath));

        // Turn toggle off -> ledger removes the synced server mod file & empty parent dir
        manifest.SyncServerModsToClients = false;
        var r2 = await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });
        Assert.Equal(1, r2.Removed);
        Assert.False(File.Exists(expectedPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(expectedPath)!));
    }

    [Fact]
    public async Task SyncEngine_AbortsOnSha256Mismatch()
    {
        var serverFiles = new Dictionary<string, byte[]>
        {
            ["BepInEx/plugins/Corrupt.dll"] = Encoding.UTF8.GetBytes("corrupted-bytes")
        };

        var manifest = new ManifestDto
        {
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["bad"] = new()
                {
                    Name = "Bad",
                    Tier = "enforced",
                    Files =
                    [
                        new ManifestFileDto
                        {
                            RelativePath = "BepInEx/plugins/Corrupt.dll",
                            Sha256 = "0000000000000000000000000000000000000000000000000000000000000000",
                            Side = "client"
                        }
                    ]
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" }));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "Corrupt.dll")));
    }

    [Fact]
    public async Task SyncAsync_SyncsEscapeFromTarkovData_TriggersRestart_NeverStrictPrunesVanilla()
    {
        string vanillaManagedDir = Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "Managed");
        Directory.CreateDirectory(vanillaManagedDir);
        string vanillaAssembly = Path.Combine(vanillaManagedDir, "Assembly-CSharp.dll");
        await File.WriteAllTextAsync(vanillaAssembly, "vanilla-eft");

        byte[] vecBytes = Encoding.UTF8.GetBytes("vector-graphics-dll");
        byte[] bundleBytes = Encoding.UTF8.GetBytes("custom-bundle");
        var serverFiles = new Dictionary<string, byte[]>
        {
            ["EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll"] = vecBytes,
            ["EscapeFromTarkov_Data/StreamingAssets/CustomPack/map.bundle"] = bundleBytes
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            StrictPruning = true,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["dynamic-maps"] = new()
                {
                    Name = "Dynamic Maps",
                    Tier = "enforced",
                    Files =
                    [
                        MakeFile("EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll", vecBytes, "client"),
                        MakeFile("EscapeFromTarkov_Data/StreamingAssets/CustomPack/map.bundle", bundleBytes, "client")
                    ]
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var prefs = new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" };

        var r1 = await engine.SyncAsync(prefs);
        Assert.Equal(2, r1.Added);
        Assert.Equal(0, r1.Removed);
        Assert.True(r1.RestartRequired);
        Assert.Contains("EscapeFromTarkov_Data/Managed/Unity.VectorGraphics.dll", r1.RestartTriggerFiles);

        string modDll = Path.Combine(vanillaManagedDir, "Unity.VectorGraphics.dll");
        string modBundle = Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "StreamingAssets", "CustomPack", "map.bundle");
        Assert.True(File.Exists(modDll));
        Assert.True(File.Exists(modBundle));
        Assert.True(File.Exists(vanillaAssembly));

        // Remove mod from manifest: ledger cleans up mod files, while vanilla EscapeFromTarkov_Data stays intact.
        manifest.Mods.Clear();
        var r2 = await engine.SyncAsync(prefs);
        Assert.Equal(2, r2.Removed);
        Assert.True(r2.RestartRequired);
        Assert.False(File.Exists(modDll));
        Assert.False(File.Exists(modBundle));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "StreamingAssets", "CustomPack")));
        Assert.True(File.Exists(vanillaAssembly));
        Assert.True(Directory.Exists(vanillaManagedDir));
        Assert.True(Directory.Exists(Path.Combine(_tempRoot, "EscapeFromTarkov_Data", "StreamingAssets")));
    }

    [Fact]
    public async Task LogUploader_ResolvesWindowsAndProtonPlayerLogAndUploadsGzippedMultipart()
    {
        // Case 1: Native Windows AppData\LocalLow layout
        string winUser = Path.Combine(_tempRoot, "winuser");
        string localAppData = Path.Combine(winUser, "AppData", "Local");
        string winPlayerLog = Path.Combine(winUser, "AppData", "LocalLow", "Battlestate Games", "EscapeFromTarkov", "Player.log");
        Directory.CreateDirectory(localAppData);
        Directory.CreateDirectory(Path.GetDirectoryName(winPlayerLog)!);
        await File.WriteAllTextAsync(winPlayerLog, "win-player-log");

        string? resolvedWin = LogUploader.ResolvePlayerLogPath(_tempRoot, null, localAppData, _ => null);
        Assert.Equal(Path.GetFullPath(winPlayerLog), resolvedWin);

        // Case 2: Linux/Proton prefix relative to SPT root (pfx/drive_c/users/steamuser/...)
        string protonBase = Path.Combine(_tempRoot, "proton-game");
        string sptDir = Path.Combine(protonBase, "SPT");
        string protonPlayerLog = Path.Combine(
            protonBase, "pfx", "drive_c", "users", "steamuser",
            "AppData", "LocalLow", "Battlestate Games", "EscapeFromTarkov", "Player.log");
        Directory.CreateDirectory(sptDir);
        Directory.CreateDirectory(Path.GetDirectoryName(protonPlayerLog)!);
        await File.WriteAllTextAsync(protonPlayerLog, "proton-player-log");

        string? resolvedProton = LogUploader.ResolvePlayerLogPath(sptDir, null, null, _ => null);
        Assert.Equal(Path.GetFullPath(protonPlayerLog), resolvedProton);

        // Case 3: Snapshot LogOutput.log -> LogOutput-prev.log and upload current + previous logs gzipped with token header
        string bepRoot = Path.Combine(_tempRoot, "BepInEx");
        await File.WriteAllTextAsync(Path.Combine(bepRoot, "LogOutput.log"), "bepinex-log-contents");
        Assert.True(LogUploader.SnapshotLogOutput(bepRoot));
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(protonPlayerLog)!, "Player-prev.log"), "prev-crash-log");

        string? capturedToken = null;
        string? capturedPath = null;
        byte[]? capturedBody = null;

        using var http = new HttpClient(new CaptureHandler((req, body) =>
        {
            capturedPath = req.RequestUri!.AbsolutePath;
            capturedToken = req.Headers.TryGetValues("X-EbiFetch-Token", out var vals) ? vals.FirstOrDefault() : null;
            capturedBody = body;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var uploader = new LogUploader(http);
        var uploaded = await uploader.UploadAsync(
            "https://127.0.0.1:6969",
            "670000000000000000000001",
            "my-secret",
            sptDir,
            bepRoot,
            protonPlayerLog);

        Assert.Equal("/ebifetch/api/logs/670000000000000000000001", capturedPath);
        Assert.Equal("my-secret", capturedToken);
        Assert.Contains("LogOutput.log.gz", uploaded);
        Assert.Contains("LogOutput-prev.log.gz", uploaded);
        Assert.Contains("Player.log.gz", uploaded);
        Assert.Contains("Player-prev.log.gz", uploaded);
        Assert.NotNull(capturedBody);
        Assert.True(capturedBody!.Length > 0);
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("BepInEx/plugins/../../evil.dll")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    [InlineData("BepInEx/plugins/Mod.dll:ads")]
    public void SyncEngine_IsAllowedClientRelativePath_RejectsTraversalDriveAndAds(string badPath)
    {
        Assert.False(SyncEngine.IsAllowedClientRelativePath(badPath, allowServerMods: true));
    }

    [Fact]
    public async Task SyncEngine_ComputesDeterministicFingerprintAndPostsStatusReport()
    {
        byte[] dllBytes = Encoding.UTF8.GetBytes("core-dll-v1");
        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BepInEx/plugins/CoreMod.dll"] = dllBytes
        };
        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["core"] = new()
                {
                    Name = "Core",
                    Tier = "enforced",
                    Files = [MakeFile("BepInEx/plugins/CoreMod.dll", dllBytes, "client")]
                }
            }
        };

        // Drop an unmanaged DLL while StrictPruning is false so UnmanagedCount is reported
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "BepInEx", "plugins", "UserOwn.dll"), "user-mod");

        using var syncHttp = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, syncHttp);
        var res = await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });

        Assert.Equal(64, res.SyncFingerprint.Length);
        Assert.Equal(1, res.UnmanagedCount);

        string? capturedPath = null;
        string? capturedBody = null;
        using var reportHttp = new HttpClient(new CaptureHandler((req, body) =>
        {
            capturedPath = req.RequestUri!.AbsolutePath;
            capturedBody = Encoding.UTF8.GetString(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var reportEngine = new SyncEngine(_tempRoot, _prefsStore, reportHttp);
        await reportEngine.ReportStatusAsync("https://127.0.0.1:6969", "670000000000000000000001", new ClientStatusPayload
        {
            ClientType = "player",
            ClientVersion = "1.2.0",
            Outcome = "compliant",
            SyncFingerprint = res.SyncFingerprint,
            UnmanagedCount = res.UnmanagedCount
        });

        Assert.Equal("/ebifetch/api/status/670000000000000000000001", capturedPath);
        Assert.Contains(res.SyncFingerprint, capturedBody!);
    }

    [Fact]
    public async Task SyncEngine_AutoUpdatesExistingClientHelperOnly_NeverDropsMissingOsBinaryOrTriggersRestart()
    {
        // Only Linux ebifetch-ui exists locally (not ebifetch-ui.exe)
        string localLinuxHelper = Path.Combine(_tempRoot, "ebifetch-ui");
        string localWinHelper = Path.Combine(_tempRoot, "ebifetch-ui.exe");
        await File.WriteAllTextAsync(localLinuxHelper, "old-linux-helper");

        byte[] newLinuxBytes = Encoding.UTF8.GetBytes("new-linux-helper-v1.2.0");
        byte[] newWinBytes = Encoding.UTF8.GetBytes("new-win-helper-v1.2.0");
        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ebifetch-ui"] = newLinuxBytes,
            ["ebifetch-ui.exe"] = newWinBytes
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            ClientHelpers =
            [
                new ClientHelperDto
                {
                    RelativePath = "ebifetch-ui",
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(newLinuxBytes)),
                    Size = newLinuxBytes.Length
                },
                new ClientHelperDto
                {
                    RelativePath = "ebifetch-ui.exe",
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(newWinBytes)),
                    Size = newWinBytes.Length
                }
            ]
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var res = await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });

        Assert.Equal(1, res.Updated);
        Assert.False(res.RestartRequired);
        Assert.Equal("new-linux-helper-v1.2.0", await File.ReadAllTextAsync(localLinuxHelper));
        Assert.False(File.Exists(localWinHelper));
    }

    [Fact]
    public async Task SyncEngine_AutoFetchesBothClientHelpersWhenNeitherExistsLocally()
    {
        string localLinuxHelper = Path.Combine(_tempRoot, "ebifetch-ui");
        string localWinHelper = Path.Combine(_tempRoot, "ebifetch-ui.exe");

        byte[] linuxBytes = Encoding.UTF8.GetBytes("linux-helper-v2.0.0");
        byte[] winBytes = Encoding.UTF8.GetBytes("win-helper-v2.0.0");
        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ebifetch-ui"] = linuxBytes,
            ["ebifetch-ui.exe"] = winBytes
        };

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            ClientHelpers =
            [
                new ClientHelperDto
                {
                    RelativePath = "ebifetch-ui",
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(linuxBytes)),
                    Size = linuxBytes.Length
                },
                new ClientHelperDto
                {
                    RelativePath = "ebifetch-ui.exe",
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(winBytes)),
                    Size = winBytes.Length
                }
            ]
        };

        using var http = new HttpClient(new StubHandler(manifest, serverFiles));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var res = await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });

        Assert.Equal(2, res.Updated);
        Assert.False(res.RestartRequired);
        Assert.Equal("linux-helper-v2.0.0", await File.ReadAllTextAsync(localLinuxHelper));
        Assert.Equal("win-helper-v2.0.0", await File.ReadAllTextAsync(localWinHelper));
    }

    [Fact]
    public async Task LogUploader_CapsOversizedLogsUnderTwoMiBCompressedBudget()
    {
        string bepRoot = Path.Combine(_tempRoot, "BepInEx");
        Directory.CreateDirectory(bepRoot);

        // Write 3 MiB of incompressible random bytes + a recognizable tail marker.
        byte[] noisy = new byte[3 * 1024 * 1024];
        new Random(42).NextBytes(noisy);
        byte[] tailMarker = Encoding.UTF8.GetBytes("\n[END-OF-SESSION-MARKER]\n");
        Buffer.BlockCopy(tailMarker, 0, noisy, noisy.Length - tailMarker.Length, tailMarker.Length);
        await File.WriteAllBytesAsync(Path.Combine(bepRoot, "LogOutput.log"), noisy);

        byte[]? capturedBody = null;
        using var http = new HttpClient(new CaptureHandler((_, body) =>
        {
            capturedBody = body;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var uploader = new LogUploader(http);
        var uploaded = await uploader.UploadAsync(
            "https://127.0.0.1:6969",
            "670000000000000000000001",
            uploadToken: null,
            sptRoot: _tempRoot,
            bepInExRoot: bepRoot,
            unityConsoleLogPath: null);

        Assert.Contains("LogOutput.log.gz", uploaded);
        Assert.NotNull(capturedBody);
        Assert.True(capturedBody!.Length < 2 * 1024 * 1024, $"Expected compressed payload < 2 MiB, got {capturedBody.Length}");
    }

    private static ManifestFileDto MakeFile(string relPath, byte[] bytes, string side) => new()
    {
        RelativePath = relPath,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        Size = bytes.Length,
        Side = side
    };

    private sealed class StubHandler(ManifestDto manifest, Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/ebifetch/api/manifest")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(manifest), Encoding.UTF8, "application/json")
                });
            }

            const string prefix = "/ebifetch/api/files/";
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                string rel = Uri.UnescapeDataString(path[prefix.Length..]);
                if (files.TryGetValue(rel, out byte[]? data))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(data)
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return handler(request, body);
        }
    }

    [Fact]
    public async Task SyncEngine_ReportsFileCheckProgressEvenWhenAllFilesAreUpToDate()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var manifestFiles = new List<ManifestFileDto>();
        for (int i = 1; i <= 25; i++)
        {
            string rel = $"BepInEx/plugins/Pack/File{i:D2}.dll";
            byte[] content = Encoding.UTF8.GetBytes($"dll-bytes-{i}");
            files[rel] = content;
            manifestFiles.Add(MakeFile(rel, content, "client"));

            string full = Path.Combine(_tempRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllBytesAsync(full, content);
        }

        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            Mods = new Dictionary<string, ManifestModDto>
            {
                ["pack"] = new()
                {
                    Name = "Pack",
                    Tier = "enforced",
                    Version = "1.0.0",
                    Files = manifestFiles
                }
            }
        };

        using var http = new HttpClient(new StubHandler(manifest, files));
        var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var reported = new List<SyncProgress>();
        var progress = new TestProgress(reported.Add);

        var result = await engine.SyncAsync(
            new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" },
            progress,
            isHeadless: false);

        Assert.Equal(25, result.CheckedFiles);
        Assert.Equal(0, result.Added + result.Updated + result.Removed);
        var checkEvents = reported.Where(p => p.Phase == "Checking local files...").ToList();
        Assert.Contains(checkEvents, p => p.Completed == 10 && p.Total == 25);
        Assert.Contains(checkEvents, p => p.Completed == 20 && p.Total == 25);
        Assert.Contains(checkEvents, p => p.Completed == 25 && p.Total == 25);
    }

    [Fact]
    public async Task SyncEngine_BacksUpRemovedFiles_SendsProfileCookie_AndProtectsSpt5Prepatcher()
    {
        // Pre-existing SPT 5.0 core prepatcher + unmanaged file
        string spt5Prepatch = Path.Combine(_tempRoot, "BepInEx", "patchers", "sptushonka-prepatch.dll");
        await File.WriteAllTextAsync(spt5Prepatch, "spt5-core-prepatch");
        string unmanaged = Path.Combine(_tempRoot, "BepInEx", "plugins", "OldMod", "OldMod.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(unmanaged)!);
        await File.WriteAllTextAsync(unmanaged, "old-mod-bytes");

        // Pre-seed 5 older backup folders so pruning to 5 newest is also verified
        string backupsRoot = Path.Combine(_configDir, ".ebifetch-backups");
        for (int i = 1; i <= 5; i++)
        {
            Directory.CreateDirectory(Path.Combine(backupsRoot, $"20250101-00000{i}-000"));
        }

        var manifest = new ManifestDto { SchemaVersion = 1, StrictPruning = true, Mods = new() };
        var seenCookies = new List<string>();
        using var http = new HttpClient(new CaptureHandler((req, _) =>
        {
            if (req.Headers.TryGetValues("Cookie", out var vals))
            {
                seenCookies.AddRange(vals);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(manifest), Encoding.UTF8, "application/json")
            };
        }));

        var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var res = await engine.SyncAsync(
            new ClientPrefs { ServerUrl = "https://127.0.0.1:6969", ProfileId = "670000000000000000000001" },
            isHeadless: false);

        Assert.Contains("PHPSESSID=670000000000000000000001", seenCookies);
        Assert.Equal(1, res.Removed);
        Assert.True(File.Exists(spt5Prepatch));
        Assert.False(File.Exists(unmanaged));

        var backupDirs = Directory.EnumerateDirectories(backupsRoot).OrderBy(d => d, StringComparer.Ordinal).ToList();
        Assert.Equal(5, backupDirs.Count); // oldest pruned; 5 newest kept
        Assert.DoesNotContain(backupDirs, d => d.EndsWith("20250101-000001-000", StringComparison.Ordinal));
        string newestBackupFile = Path.Combine(backupDirs[^1], "BepInEx", "plugins", "OldMod", "OldMod.dll");
        Assert.True(File.Exists(newestBackupFile));
        Assert.Equal("old-mod-bytes", await File.ReadAllTextAsync(newestBackupFile));
    }

    private sealed class TestProgress(Action<SyncProgress> onReport) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => onReport(value);
    }
    [Fact]
    public async Task AuditUnmanagedIdenticalFileRemainsAfterOptOut()
    {
        const string rel = "BepInEx/plugins/MyPlugin.dll";
        byte[] data = Encoding.UTF8.GetBytes("preexisting");
        string path = Path.Combine(_tempRoot, rel);
        await File.WriteAllBytesAsync(path, data);
        var manifest = new ManifestDto { SchemaVersion = 1, StrictPruning = false,
            Mods = new() { ["x"] = new() { Tier = "optional", Files = [MakeFile(rel, data, "client")] } } };
        using var http = new HttpClient(new StubHandler(manifest, new() { [rel] = data }));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var prefs = new ClientPrefs { ServerUrl = "https://127.0.0.1:6969", EnabledOptionalMods = ["x"] };
        var first = await engine.SyncAsync(prefs);
        Assert.Equal(0, first.Added + first.Updated);
        prefs.EnabledOptionalMods = [];
        await engine.SyncAsync(prefs);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptOutRestoresOriginalUnlessLocallyEdited(bool edited)
    {
        const string rel = "BepInEx/plugins/Local.dll";
        string path = Path.Combine(_tempRoot, rel);
        File.WriteAllText(path, "original");
        var data = Encoding.UTF8.GetBytes("installed");
        var manifest = new ManifestDto { SchemaVersion = 1,
            Mods = new() { ["x"] = new() { Tier = "optional", Files = [MakeFile(rel, data, "client")] } } };
        using var http = new HttpClient(new StubHandler(manifest, new() { [rel] = data }));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var prefs = new ClientPrefs { ServerUrl = "https://127.0.0.1:6969", EnabledOptionalMods = ["x"] };
        await engine.SyncAsync(prefs);
        Assert.Equal("installed", File.ReadAllText(path));
        Assert.Equal(2, _prefsStore.LoadLedger().SchemaVersion);
        Assert.Single(_prefsStore.LoadLedger().OriginalHashes);
        await engine.SyncAsync(prefs);
        if (edited) File.WriteAllText(path, "edited");
        prefs.EnabledOptionalMods = [];
        await engine.SyncAsync(prefs);
        Assert.Equal(edited ? "edited" : "original", File.ReadAllText(path));
        Assert.Empty(_prefsStore.LoadLedger().ManagedFiles);
    }

    [Fact]
    public async Task LegacyLedgerDoesNotProveOwnership()
    {
        const string rel = "BepInEx/plugins/legacy.dll";
        File.WriteAllText(Path.Combine(_tempRoot, rel), "legacy");
        File.WriteAllText(_prefsStore.LedgerPath, """{"schemaVersion":1,"managedFiles":["BepInEx/plugins/legacy.dll"]}""");
        using var http = new HttpClient(new StubHandler(new ManifestDto { SchemaVersion = 1, Mods = new() }, new()));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        await engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" });
        Assert.True(File.Exists(Path.Combine(_tempRoot, rel)));
        Assert.False(SyncEngine.IsAllowedClientRelativePath("BepInEx/config/.ebifetch-originals/abc"));
    }

    [Fact]
    public async Task GoHelperCanUpdatePluginOwnedFileAndPluginCanRestoreOriginal()
    {
        const string rel = "BepInEx/plugins/Handoff.dll";
        string path = Path.Combine(_tempRoot, rel);
        File.WriteAllText(path, "local");
        var data = Encoding.UTF8.GetBytes("plugin");
        var manifest = new ManifestDto { SchemaVersion = 1,
            Mods = new() { ["x"] = new() { Tier = "optional", Files = [MakeFile(rel, data, "client")] } } };
        using var http = new HttpClient(new StubHandler(manifest, new() { [rel] = data }));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var prefs = new ClientPrefs { ServerUrl = "https://127.0.0.1:6969", EnabledOptionalMods = ["x"] };
        await engine.SyncAsync(prefs);
        Assert.Equal("plugin", File.ReadAllText(path));
        var helperTest = Environment.GetEnvironmentVariable("EBIFETCH_HELPER_TEST");
        if (!string.IsNullOrEmpty(helperTest))
        {
            var psi = new System.Diagnostics.ProcessStartInfo(helperTest, "-test.run=^TestPluginHandoff$");
            psi.Environment["EBIFETCH_HANDOFF_ROOT"] = _tempRoot;
            using var proc = System.Diagnostics.Process.Start(psi)!;
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
            Assert.Equal("helper", File.ReadAllText(path));
        }
        prefs.EnabledOptionalMods = [];
        await engine.SyncAsync(prefs);
        Assert.Equal("local", File.ReadAllText(path));
    }

    [Fact]
    public async Task BadDownloadLeavesLiveFilesAndLedgerUntouched()
    {
        const string a = "BepInEx/plugins/a.dll", b = "BepInEx/plugins/b.dll";
        var path = Path.Combine(_tempRoot, a);
        File.WriteAllText(path, "original");
        var data = Encoding.UTF8.GetBytes("new");
        var manifest = new ManifestDto { SchemaVersion = 1,
            Mods = new() { ["x"] = new() { Tier = "enforced", Files = [MakeFile(a, data, "client"), MakeFile(b, data, "client")] } } };
        using var http = new HttpClient(new StubHandler(manifest, new() { [a] = data, [b] = [0] }));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var ex = await Record.ExceptionAsync(() => engine.SyncAsync(new ClientPrefs { ServerUrl = "https://127.0.0.1:6969" }));
        Assert.Contains("SHA-256 mismatch", ex?.Message);
        Assert.Equal("original", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(_tempRoot, b)));
        Assert.False(File.Exists(_prefsStore.LedgerPath));
    }

    [Fact]
    public async Task FailedActivationUpdatePreservesPriorInstalledHashAndRestoresOriginalOnOptOut()
    {
        const string blocked = "BepInEx/plugins/AaaBlocked.dll";
        const string local = "BepInEx/plugins/Local.dll";
        string localPath = Path.Combine(_tempRoot, local);
        File.WriteAllText(localPath, "orig");

        var v1 = Encoding.UTF8.GetBytes("v1");
        var v2 = Encoding.UTF8.GetBytes("v2");
        var m1 = new ManifestDto
        {
            SchemaVersion = 1,
            Mods = new() { ["x"] = new() { Tier = "optional", Files = [MakeFile(local, v1, "client")] } }
        };
        var prefs = new ClientPrefs { ServerUrl = "https://127.0.0.1:6969", EnabledOptionalMods = ["x"] };
        using (var http1 = new HttpClient(new StubHandler(m1, new() { [local] = v1 })))
        using (var engine1 = new SyncEngine(_tempRoot, _prefsStore, http1))
        {
            await engine1.SyncAsync(prefs);
        }
        Assert.Equal("v1", File.ReadAllText(localPath));

        // Block activation of the first file in the v2 batch with a directory at the destination path.
        Directory.CreateDirectory(Path.Combine(_tempRoot, blocked));
        var m2 = new ManifestDto
        {
            SchemaVersion = 1,
            Mods = new()
            {
                ["x"] = new()
                {
                    Tier = "optional",
                    Files = [MakeFile(blocked, v2, "client"), MakeFile(local, v2, "client")]
                }
            }
        };
        using (var http2 = new HttpClient(new StubHandler(m2, new() { [blocked] = v2, [local] = v2 })))
        using (var engine2 = new SyncEngine(_tempRoot, _prefsStore, http2))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => engine2.SyncAsync(prefs));
        }

        // Local.dll was never moved to v2; opting out must still recognize v1 as ours and restore "orig".
        prefs.EnabledOptionalMods = [];
        using (var http3 = new HttpClient(new StubHandler(m2, new())))
        using (var engine3 = new SyncEngine(_tempRoot, _prefsStore, http3))
        {
            await engine3.SyncAsync(prefs);
        }
        Assert.Equal("orig", File.ReadAllText(localPath));
        Assert.Empty(_prefsStore.LoadLedger().ManagedFiles);
    }

    [Fact]
    public async Task StrictPruningRemovesLocallyEditedPreviouslyManagedDllOnFirstRun()
    {
        const string rel = "BepInEx/plugins/Edited.dll";
        string path = Path.Combine(_tempRoot, rel);
        var data = Encoding.UTF8.GetBytes("v1");
        var manifest = new ManifestDto
        {
            SchemaVersion = 1,
            StrictPruning = true,
            Mods = new() { ["x"] = new() { Tier = "optional", Files = [MakeFile(rel, data, "client")] } }
        };
        using var http = new HttpClient(new StubHandler(manifest, new() { [rel] = data }));
        using var engine = new SyncEngine(_tempRoot, _prefsStore, http);
        var prefs = new ClientPrefs { ServerUrl = "https://127.0.0.1:6969", EnabledOptionalMods = ["x"] };
        await engine.SyncAsync(prefs);

        File.WriteAllText(path, "tampered");
        prefs.EnabledOptionalMods = [];
        var res = await engine.SyncAsync(prefs);
        Assert.False(File.Exists(path));
        Assert.Equal(0, res.UnmanagedCount);
    }
}
