using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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

        var raw = JObject.Parse(File.ReadAllText(_prefsStore.PrefsPath));
        Assert.Equal(["serverUrl", "profileId", "uploadLogs", "enabledOptionalMods"], raw.Properties().Select(p => p.Name));
        Assert.Equal("https://127.0.0.1:6969", (string?)raw["serverUrl"]);

        var loaded = _prefsStore.LoadPrefs();
        Assert.Equal("670000000000000000000001", loaded.ProfileId);
        Assert.True(loaded.UploadLogs);
        Assert.Equal(["opt-a", "opt-b"], loaded.EnabledOptionalMods);
    }

    [Fact]
    public async Task SyncEngine_HandlesEnforcedOptionalHeadlessSeedIfMissingLedgerCleanupAndUnmanagedSafety()
    {
        // Pre-existing unmanaged user mod and user-customized .cfg
        string unmanagedPath = Path.Combine(_tempRoot, "BepInEx", "plugins", "UserOwnMod.dll");
        await File.WriteAllTextAsync(unmanagedPath, "hands-off");
        string existingCfgPath = Path.Combine(_configDir, "enforced.cfg");
        await File.WriteAllTextAsync(existingCfgPath, "user-custom=true");

        var serverFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BepInEx/plugins/CoreMod.dll"] = Encoding.UTF8.GetBytes("core-dll-v1"),
            ["BepInEx/config/enforced.cfg"] = Encoding.UTF8.GetBytes("default=false"),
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
        Assert.Equal(1, r1.SkippedConfig);
        Assert.True(r1.RestartRequired);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "CoreMod.dll")));
        Assert.True(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "OptMod", "OptMod.dll")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "BepInEx", "plugins", "HeadlessOnly.dll")));
        // Pre-existing user config preserved by seed_if_missing!
        Assert.Equal("user-custom=true", await File.ReadAllTextAsync(existingCfgPath));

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

        // Case 3: Upload both LogOutput.log and Player.log gzipped with token header
        string bepRoot = Path.Combine(_tempRoot, "BepInEx");
        await File.WriteAllTextAsync(Path.Combine(bepRoot, "LogOutput.log"), "bepinex-log-contents");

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
        Assert.Contains("Player.log.gz", uploaded);
        Assert.NotNull(capturedBody);
        Assert.True(capturedBody!.Length > 0);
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
                    Content = new StringContent(JsonConvert.SerializeObject(manifest), Encoding.UTF8, "application/json")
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
}
