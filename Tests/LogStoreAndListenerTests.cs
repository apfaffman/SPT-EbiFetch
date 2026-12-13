using System.IO.Compression;
using System.Text;
using System.Text.Json;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using EbiFetch.Server.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SPTarkov.Server.Core.Models.Common;
using Xunit;

namespace EbiFetch.Tests;

public sealed class LogStoreAndListenerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ServerPathService _paths;
    private readonly ManifestStore _manifestStore;
    private readonly ModInstallerService _installer;

    public LogStoreAndListenerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ebifetch-p2-{Guid.NewGuid():N}");
        string modFolder = Path.Combine(_tempRoot, "SPT_Runtime", "user", "mods", "EbiFetch");
        Directory.CreateDirectory(modFolder);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "BepInEx", "plugins"));

        _paths = new ServerPathService(_tempRoot, "SPT_Runtime", modFolder);
        _manifestStore = new ManifestStore(_paths, NullLogger<ManifestStore>.Instance);
        _installer = new ModInstallerService(_paths, _manifestStore, NullLogger<ModInstallerService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task LogStore_DecompressesGzipRejectsUnknownNamesAndRetainsLast5()
    {
        var config = new ServerConfigService(new ServerConfig { MaxRetainedLogsPerProfile = 5, MaxLogUploadMb = 5 });
        var store = new LogStoreService(_paths, config, NullLogger<LogStoreService>.Instance);

        // Upload 7 batches -> only the 5 newest should remain
        for (int i = 1; i <= 7; i++)
        {
            using var gzStream = GzipString($"log-entry-{i}");
            var batch = await store.SaveBatchAsync("670000000000000000000001",
                [new UploadedLogPart("LogOutput.log.gz", gzStream, IsGzipped: true)]);
            Assert.Single(batch.Files);
            Assert.Equal("LogOutput.log", batch.Files[0].FileName);
            await Task.Delay(5);
        }

        var batches = store.ListBatches("670000000000000000000001");
        Assert.Equal(5, batches.Count);

        string? latestPath = store.TryResolveLogPath("670000000000000000000001", batches[0].Timestamp, "LogOutput.log");
        Assert.NotNull(latestPath);
        Assert.Equal("log-entry-7", await File.ReadAllTextAsync(latestPath!));

        // Previous-session rotated logs are also accepted
        using var prevOut = GzipString("prev-bepinex");
        using var prevPlayer = GzipString("prev-unity");
        var prevBatch = await store.SaveBatchAsync("670000000000000000000001",
        [
            new UploadedLogPart("LogOutput-prev.log.gz", prevOut, IsGzipped: true),
            new UploadedLogPart("Player-prev.log.gz", prevPlayer, IsGzipped: true)
        ]);
        Assert.Equal(["LogOutput-prev.log", "Player-prev.log"], prevBatch.Files.Select(f => f.FileName));

        // Disallowed filename rejected
        using var badStream = new MemoryStream(Encoding.UTF8.GetBytes("bad"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.SaveBatchAsync("670000000000000000000001", [new UploadedLogPart("evil.exe", badStream, false)]));
    }

    [Fact]
    public async Task HttpListener_ServesManifestAndAllowlistedClientFilesOnly_AndProtectsLogUploads()
    {
        await _manifestStore.LoadAsync();

        // Install a mixed mod with 1 server file + 1 client file
        string zipPath = Path.Combine(_tempRoot, "sample.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var utf8 = new UTF8Encoding(false);
            using (var w = new StreamWriter(zip.CreateEntry("SPT_Runtime/user/mods/Demo/server.dll").Open(), utf8))
                w.Write("server-secret");
            using (var w = new StreamWriter(zip.CreateEntry("BepInEx/plugins/Demo/client.dll").Open(), utf8))
                w.Write("client-payload-bytes");
        }

        await _installer.InstallOrUpdateFromArchiveAsync(zipPath, new ModInstallRequest
        {
            ModId = "demo",
            Name = "Demo",
            Tier = ModTiers.Enforced,
            Version = "1.0.0"
        });

        var config = new ServerConfigService(new ServerConfig { UploadToken = "secret-token" });
        var logStore = new LogStoreService(_paths, config, NullLogger<LogStoreService>.Instance);
        var listener = new EbiFetchHttpListener(
            _paths,
            _manifestStore,
            logStore,
            config,
            id => id == "670000000000000000000001",
            () => "4.1.6",
            NullLogger<EbiFetchHttpListener>.Instance);

        // Route isolation: handles /ebifetch/api/* only, leaves /ebifetch (SIC Blazor UI) alone
        Assert.True(listener.CanHandle(CreateContext("GET", "/ebifetch/api/manifest")));
        Assert.False(listener.CanHandle(CreateContext("GET", "/ebifetch")));
        Assert.False(listener.CanHandle(CreateContext("POST", "/ebifetch/admin/upload")));

        // GET /ebifetch/api/manifest
        var manifestCtx = CreateContext("GET", "/ebifetch/api/manifest");
        await listener.HandleAsync(MongoId.Empty(), manifestCtx);
        Assert.Equal(StatusCodes.Status200OK, manifestCtx.Response.StatusCode);
        var manifestJson = ReadResponseBody(manifestCtx);
        var parsed = JsonSerializer.Deserialize<ManifestDocument>(manifestJson, ManifestDocument.JsonOptions);
        Assert.NotNull(parsed);
        Assert.True(parsed!.Mods.ContainsKey("demo"));

        // GET /ebifetch/api/files/BepInEx/plugins/Demo/client.dll -> 200 OK
        var clientFileCtx = CreateContext("GET", "/ebifetch/api/files/BepInEx/plugins/Demo/client.dll");
        await listener.HandleAsync(MongoId.Empty(), clientFileCtx);
        Assert.Equal(StatusCodes.Status200OK, clientFileCtx.Response.StatusCode);
        Assert.Equal("client-payload-bytes", ReadResponseBody(clientFileCtx));
        Assert.False(string.IsNullOrEmpty(clientFileCtx.Response.Headers["X-File-Sha256"]));

        // GET server-side file -> 404 Not Found (never served to clients)
        var serverFileCtx = CreateContext("GET", "/ebifetch/api/files/SPT_Runtime/user/mods/Demo/server.dll");
        await listener.HandleAsync(MongoId.Empty(), serverFileCtx);
        Assert.Equal(StatusCodes.Status404NotFound, serverFileCtx.Response.StatusCode);

        // POST /ebifetch/api/logs/{profileId} is disabled by default -> 403
        var disabledLogCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000001", token: "secret-token");
        await listener.HandleAsync(MongoId.Empty(), disabledLogCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, disabledLogCtx.Response.StatusCode);

        // Enable client log uploads and set a manifest-level token (overrides config.UploadToken)
        await _manifestStore.SetClientLogUploadsEnabledAsync(true);
        await _manifestStore.SetLogUploadTokenAsync("manifest-secret");

        // Manifest endpoint must NEVER leak LogUploadToken
        var manifestAfterTokenCtx = CreateContext("GET", "/ebifetch/api/manifest");
        await listener.HandleAsync(MongoId.Empty(), manifestAfterTokenCtx);
        string manifestAfterTokenJson = ReadResponseBody(manifestAfterTokenCtx);
        Assert.DoesNotContain("manifest-secret", manifestAfterTokenJson, StringComparison.Ordinal);

        // POST /ebifetch/api/logs/{profileId} without token -> 401
        var noTokenCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000001", token: null);
        await listener.HandleAsync(MongoId.Empty(), noTokenCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, noTokenCtx.Response.StatusCode);

        // POST /ebifetch/api/logs/{unknown} with valid token -> 403
        var badProfileCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000999", token: "manifest-secret");
        await listener.HandleAsync(MongoId.Empty(), badProfileCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, badProfileCtx.Response.StatusCode);

        // POST /ebifetch/api/logs/{valid} with valid token -> 200 & saved
        var okLogCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000001", token: "manifest-secret");
        await listener.HandleAsync(MongoId.Empty(), okLogCtx);
        Assert.Equal(StatusCodes.Status200OK, okLogCtx.Response.StatusCode);
        Assert.Single(logStore.ListBatches("670000000000000000000001"));

        // POST exceeding 2 MiB compressed request cap -> 413 Payload Too Large
        var oversizedCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000001", token: "manifest-secret");
        oversizedCtx.Request.ContentLength = (2 * 1024 * 1024) + 1;
        await listener.HandleAsync(MongoId.Empty(), oversizedCtx);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, oversizedCtx.Response.StatusCode);

        // Rate limit: 6 uploads/min per IP+profile (2 slots already used above -> 4 more succeed, 7th returns 429)
        for (int i = 0; i < 4; i++)
        {
            var slotCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000001", token: "manifest-secret");
            await listener.HandleAsync(MongoId.Empty(), slotCtx);
            Assert.Equal(StatusCodes.Status200OK, slotCtx.Response.StatusCode);
        }

        var rateLimitedCtx = CreateMultipartLogContext("/ebifetch/api/logs/670000000000000000000001", token: "manifest-secret");
        await listener.HandleAsync(MongoId.Empty(), rateLimitedCtx);
        Assert.Equal(StatusCodes.Status429TooManyRequests, rateLimitedCtx.Response.StatusCode);
        Assert.Equal("60", rateLimitedCtx.Response.Headers["Retry-After"].ToString());
    }

    [Fact]
    public async Task HttpListener_AutoSyncsBundledClientPlugin_WhenEnabledAndHidesWhenDisabled()
    {
        await _manifestStore.LoadAsync();

        Directory.CreateDirectory(Path.GetDirectoryName(_paths.ClientPluginBundlePath)!);
        await File.WriteAllTextAsync(_paths.ClientPluginBundlePath, "bundled-client-dll-bytes");

        var config = new ServerConfigService(new ServerConfig());
        var logStore = new LogStoreService(_paths, config, NullLogger<LogStoreService>.Instance);
        var listener = new EbiFetchHttpListener(
            _paths,
            _manifestStore,
            logStore,
            config,
            _ => true,
            () => "4.1.6",
            NullLogger<EbiFetchHttpListener>.Instance);

        // Enabled by default: manifest advertises virtual ebifetch-client & file endpoint serves it
        var manifestCtx = CreateContext("GET", "/ebifetch/api/manifest");
        await listener.HandleAsync(MongoId.Empty(), manifestCtx);
        var parsed = JsonSerializer.Deserialize<ManifestDocument>(ReadResponseBody(manifestCtx), ManifestDocument.JsonOptions)!;
        Assert.True(parsed.AutoSyncClientPlugin);
        Assert.True(parsed.Mods.TryGetValue(EbiFetchHttpListener.VirtualClientPluginModId, out var clientMod));
        Assert.Equal(ModTiers.Enforced, clientMod!.Tier);
        Assert.True(clientMod.SyncToHeadless);
        Assert.Single(clientMod.Files);
        Assert.Equal(EbiFetchHttpListener.ClientPluginRelativePath, clientMod.Files[0].RelativePath);

        // Manifest on disk does NOT persist the virtual entry
        Assert.False(_manifestStore.GetSnapshot().Mods.ContainsKey(EbiFetchHttpListener.VirtualClientPluginModId));

        var fileCtx = CreateContext("GET", "/ebifetch/api/files/BepInEx/plugins/EbiFetch.dll");
        await listener.HandleAsync(MongoId.Empty(), fileCtx);
        Assert.Equal(StatusCodes.Status200OK, fileCtx.Response.StatusCode);
        Assert.Equal("bundled-client-dll-bytes", ReadResponseBody(fileCtx));

        // Disable AutoSyncClientPlugin -> removed from manifest and file download returns 404
        await _manifestStore.SetAutoSyncClientPluginAsync(false);

        var disabledManifestCtx = CreateContext("GET", "/ebifetch/api/manifest");
        await listener.HandleAsync(MongoId.Empty(), disabledManifestCtx);
        var disabledParsed = JsonSerializer.Deserialize<ManifestDocument>(ReadResponseBody(disabledManifestCtx), ManifestDocument.JsonOptions)!;
        Assert.False(disabledParsed.Mods.ContainsKey(EbiFetchHttpListener.VirtualClientPluginModId));

        var disabledFileCtx = CreateContext("GET", "/ebifetch/api/files/BepInEx/plugins/EbiFetch.dll");
        await listener.HandleAsync(MongoId.Empty(), disabledFileCtx);
        Assert.Equal(StatusCodes.Status404NotFound, disabledFileCtx.Response.StatusCode);
    }

    private static DefaultHttpContext CreateContext(string method, string path)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static DefaultHttpContext CreateMultipartLogContext(string path, string? token)
    {
        var ctx = CreateContext("POST", path);
        if (token is not null)
        {
            ctx.Request.Headers["X-EbiFetch-Token"] = token;
        }

        const string boundary = "----ebifetch-test-boundary";
        ctx.Request.ContentType = $"multipart/form-data; boundary={boundary}";

        byte[] gzBytes = GzipString("hello from client").ToArray();
        var body = new MemoryStream();
        void WriteAscii(string s) => body.Write(Encoding.ASCII.GetBytes(s));
        WriteAscii($"--{boundary}\r\n");
        WriteAscii("Content-Disposition: form-data; name=\"file\"; filename=\"LogOutput.log.gz\"\r\n");
        WriteAscii("Content-Type: application/gzip\r\n\r\n");
        body.Write(gzBytes);
        WriteAscii($"\r\n--{boundary}--\r\n");
        body.Position = 0;

        ctx.Request.Body = body;
        ctx.Request.ContentLength = body.Length;
        return ctx;
    }

    private static MemoryStream GzipString(string text)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            gz.Write(bytes, 0, bytes.Length);
        }
        ms.Position = 0;
        return ms;
    }

    private static string ReadResponseBody(HttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        using var reader = new StreamReader(ctx.Response.Body, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }
}
