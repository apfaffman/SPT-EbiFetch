using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Servers.Http;
using SPTarkov.Server.Core.Utils;

namespace EbiFetch.Server.Web;

/// <summary>
/// Handles client-facing sync and log upload endpoints under /ebifetch/api/*.
/// Leaves /ebifetch (SIC Blazor UI) and /ebifetch/admin/* untouched so they flow through SPT's
/// Blazor authentication pipeline.
/// </summary>
[Injectable(InjectionType.Singleton, TypePriority = OnLoadOrder.Preload + 1)]
public sealed class EbiFetchHttpListener : IHttpListener
{
    public const string ApiPrefix = "/ebifetch/api/";
    public const string ClientPluginRelativePath = "BepInEx/plugins/EbiFetch.dll";
    public const string VirtualClientPluginModId = "ebifetch-client";
    private static readonly string[] BundledHelperNames = ["ebifetch-ui.exe", "ebifetch-ui"];
    public const long MaxCompressedLogRequestBytes = 2L * 1024 * 1024; // 2 MiB compressed multipart cap
    public const int MaxStatusReportBytes = 16 * 1024; // 16 KiB JSON status check-in cap
    private const int MaxLogUploadsPerWindow = 6;
    private const int MaxStatusReportsPerWindow = 20;
    private static readonly TimeSpan LogUploadRateWindow = TimeSpan.FromMinutes(1);
    private const string FilesPrefix = "/ebifetch/api/files/";
    private const string LogsPrefix = "/ebifetch/api/logs/";
    private const string StatusPrefix = "/ebifetch/api/status/";

    private readonly object _clientPluginCacheLock = new();
    private (string FullPath, long Length, DateTime LastWriteUtc, string Sha256)? _clientPluginCache;
    private readonly Dictionary<string, (string FullPath, long Length, DateTime LastWriteUtc, string Sha256)> _helperCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rateLock = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _uploadRateWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<DateTimeOffset>> _statusRateWindows = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AlreadyCompressedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".gz", ".png", ".jpg", ".jpeg", ".webp", ".ogg", ".mp3", ".mp4", ".bundle"
    };

    private readonly ServerPathService _paths;
    private readonly ManifestStore _manifestStore;
    private readonly LogStoreService _logStore;
    private readonly ClientStatusService? _clientStatus;
    private readonly SptReleaseService? _sptReleaseService;
    private readonly ServerConfigService _configService;
    private readonly Func<string, bool> _profileExists;
    private readonly Func<string> _sptVersionProvider;
    private readonly ILogger<EbiFetchHttpListener> _logger;

    public EbiFetchHttpListener(
        ServerPathService paths,
        ManifestStore manifestStore,
        LogStoreService logStore,
        ClientStatusService clientStatus,
        SptReleaseService sptReleaseService,
        ServerConfigService configService,
        SaveServer saveServer,
        ILogger<EbiFetchHttpListener> logger)
        : this(
            paths,
            manifestStore,
            logStore,
            configService,
            id => MongoId.IsValidMongoId(id) && saveServer.ProfileExists(new MongoId(id)),
            () => ProgramStatics.SPT_VERSION().ToString(),
            logger,
            clientStatus,
            sptReleaseService)
    {
    }

    internal EbiFetchHttpListener(
        ServerPathService paths,
        ManifestStore manifestStore,
        LogStoreService logStore,
        ServerConfigService configService,
        Func<string, bool> profileExists,
        Func<string> sptVersionProvider,
        ILogger<EbiFetchHttpListener> logger,
        ClientStatusService? clientStatus = null,
        SptReleaseService? sptReleaseService = null)
    {
        _paths = paths;
        _manifestStore = manifestStore;
        _logStore = logStore;
        _clientStatus = clientStatus;
        _sptReleaseService = sptReleaseService;
        _configService = configService;
        _profileExists = profileExists;
        _sptVersionProvider = sptVersionProvider;
        _logger = logger;
    }

    public bool CanHandle(HttpContext context) =>
        context.Request.Path.Value is { } p &&
        p.StartsWith(ApiPrefix, StringComparison.OrdinalIgnoreCase);

    public async Task HandleAsync(MongoId sessionId, HttpContext context, CancellationToken cancellationToken = default)
    {
        if (_manifestStore.InstallPending)
        {
            context.Response.StatusCode = 503;
            return;
        }
        string path = context.Request.Path.Value ?? string.Empty;
        string method = context.Request.Method;

        try
        {
            if (HttpMethods.IsGet(method) && path.Equals("/ebifetch/api/health", StringComparison.OrdinalIgnoreCase))
            {
                await HandleHealthAsync(context, cancellationToken);
                return;
            }

            if (HttpMethods.IsGet(method) && path.Equals("/ebifetch/api/manifest", StringComparison.OrdinalIgnoreCase))
            {
                await HandleManifestAsync(context, cancellationToken);
                return;
            }

            if (HttpMethods.IsGet(method) && path.StartsWith(FilesPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string encodedRel = path[FilesPrefix.Length..];
                await HandleFileDownloadAsync(context, encodedRel, cancellationToken);
                return;
            }

            if (HttpMethods.IsPost(method) && path.StartsWith(LogsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string profileId = Uri.UnescapeDataString(path[LogsPrefix.Length..].Trim('/'));
                await HandleLogUploadAsync(context, profileId, cancellationToken);
                return;
            }

            if (HttpMethods.IsPost(method) && path.StartsWith(StatusPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string profileId = Uri.UnescapeDataString(path[StatusPrefix.Length..].Trim('/'));
                await HandleClientStatusAsync(context, profileId, cancellationToken);
                return;
            }

            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "Unknown EbiFetch API endpoint.", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EbiFetch API error handling {Method} {Path}", method, path);
            if (!context.Response.HasStarted)
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status500InternalServerError, "Internal server error.", cancellationToken);
            }
        }
    }

    private async Task HandleHealthAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var manifest = _manifestStore.GetSnapshot();
        string sptVersion = _sptVersionProvider();
        SptReleaseInfo? sptRelease = _sptReleaseService is not null
            ? await _sptReleaseService.GetReleaseAsync(sptVersion, cancellationToken)
            : null;
        var payload = new
        {
            serverVersion = new ModMetadata().Version.ToString(),
            sptVersion,
            modCount = manifest.Mods.Count,
            sptRelease
        };

        await WriteJsonAsync(context, StatusCodes.Status200OK, payload, cancellationToken);
    }

    private bool IsSyncRequestAuthorized(HttpContext context, ManifestDocument manifest)
    {
        if (!manifest.RequireProfileAuthForSync)
        {
            return true;
        }

        if (context.Request.Cookies.TryGetValue("PHPSESSID", out string? rawCookie) &&
            !string.IsNullOrWhiteSpace(rawCookie))
        {
            string profileId = rawCookie.Trim();
            if (_profileExists(profileId))
            {
                return true;
            }
        }

        return false;
    }

    private async Task HandleManifestAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var current = _manifestStore.GetSnapshot();
        if (!IsSyncRequestAuthorized(context, current))
        {
            await WriteJsonErrorAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "Server requires a valid SPT profile ID (PHPSESSID cookie) to sync.",
                cancellationToken);
            return;
        }

        try
        {
            await _manifestStore.RehashModifiedFilesAsync(cancellationToken);
        }
        catch (IOException) when (_manifestStore.InstallPending)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        using var read = _manifestStore.TryReadFiles();
        if (read is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var manifest = _manifestStore.GetSnapshot();

        // Never leak the server's secret LogUploadToken on the unauthenticated manifest endpoint.
        var publicMods = new Dictionary<string, ModEntry>(manifest.Mods, StringComparer.OrdinalIgnoreCase);
        if (manifest.AutoSyncClientPlugin &&
            !ContainsClientPath(publicMods, ClientPluginRelativePath) &&
            TryGetBundledClientPlugin(out _, out var clientEntry))
        {
            string version = new ModMetadata().Version.ToString();
            publicMods[VirtualClientPluginModId] = new ModEntry
            {
                Name = "EbiFetch Client Plugin",
                Tier = ModTiers.Enforced,
                SyncToHeadless = true,
                Version = version,
                Description = "Auto-synced EbiFetch client plugin.",
                ConfigPolicy = ConfigPolicies.SeedIfMissing,
                Files = [clientEntry]
            };
        }

        List<ClientHelperEntry>? helpers = null;
        if (manifest.AutoSyncClientPlugin)
        {
            var found = GetBundledClientHelpers();
            if (found.Count > 0)
            {
                helpers = found;
            }
        }

        var publicManifest = manifest with
        {
            LogUploadToken = null,
            ClientHelpers = helpers,
            Mods = publicMods
        };

        context.Response.Headers["X-EbiFetch-Spt-Version"] = _sptVersionProvider();
        await WriteJsonAsync(context, StatusCodes.Status200OK, publicManifest, cancellationToken);
    }

    private async Task HandleFileDownloadAsync(
        HttpContext context,
        string encodedRelativePath,
        CancellationToken cancellationToken)
    {
        using var read = _manifestStore.TryReadFiles();
        if (read is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var snapshot = _manifestStore.GetSnapshot();
        if (!IsSyncRequestAuthorized(context, snapshot))
        {
            await WriteJsonErrorAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "Server requires a valid SPT profile ID (PHPSESSID cookie) to download mod files.",
                cancellationToken);
            return;
        }

        string relativePath = Uri.UnescapeDataString(encodedRelativePath).Replace('\\', '/').TrimStart('/');

        // Strict allowlist: serve ONLY client-side files tracked in manifest.json
        // (plus the bundled EbiFetch client plugin when AutoSyncClientPlugin is enabled).
        string? fullPath = null;
        var entry = _manifestStore.FindClientFile(relativePath);
        if (entry is not null)
        {
            fullPath = _paths.ResolveSafeFullPath(entry.RelativePath);
        }
        else if (relativePath.Equals(ClientPluginRelativePath, StringComparison.OrdinalIgnoreCase) &&
                 _manifestStore.GetSnapshot().AutoSyncClientPlugin &&
                 TryGetBundledClientPlugin(out string bundledPath, out var bundledEntry))
        {
            entry = bundledEntry;
            fullPath = bundledPath;
        }
        else if (_manifestStore.GetSnapshot().AutoSyncClientPlugin &&
                 TryGetBundledHelper(relativePath, out string helperFullPath, out var helperEntry))
        {
            entry = new ModFileEntry
            {
                RelativePath = helperEntry.RelativePath,
                Sha256 = helperEntry.Sha256,
                Size = helperEntry.Size,
                Side = FileSides.Client
            };
            fullPath = helperFullPath;
        }

        if (entry is null || string.IsNullOrEmpty(fullPath))
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "File is not in client manifest.", cancellationToken);
            return;
        }

        if (!File.Exists(fullPath))
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "Tracked file is missing on server disk.", cancellationToken);
            return;
        }

        var fileInfo = new FileInfo(fullPath);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/octet-stream";
        context.Response.Headers.ETag = $"\"{entry.Sha256}\"";
        context.Response.Headers["X-File-Sha256"] = entry.Sha256;
        context.Response.Headers["X-Uncompressed-Length"] = fileInfo.Length.ToString();

        bool acceptsGzip = context.Request.Headers.AcceptEncoding.ToString()
            .Contains("gzip", StringComparison.OrdinalIgnoreCase);
        bool shouldGzip = acceptsGzip &&
                          fileInfo.Length >= 1024 &&
                          !AlreadyCompressedExts.Contains(fileInfo.Extension);

        if (shouldGzip)
        {
            context.Response.Headers.ContentEncoding = "gzip";
            await using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
            await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
            await fs.CopyToAsync(gzip, cancellationToken);
            return;
        }

        context.Response.ContentLength = fileInfo.Length;
        await using var rawStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        await rawStream.CopyToAsync(context.Response.Body, cancellationToken);
    }

    private async Task HandleLogUploadAsync(
        HttpContext context,
        string profileId,
        CancellationToken cancellationToken)
    {
        var manifest = _manifestStore.GetSnapshot();
        if (!manifest.ClientLogUploadsEnabled)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status403Forbidden, "Client log uploads are disabled on this server.", cancellationToken);
            return;
        }

        string configuredToken = !string.IsNullOrEmpty(manifest.LogUploadToken)
            ? manifest.LogUploadToken
            : _configService.Current.UploadToken;
        if (!string.IsNullOrEmpty(configuredToken))
        {
            string provided = context.Request.Headers["X-EbiFetch-Token"].ToString();
            if (!FixedTimeEquals(provided, configuredToken))
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status401Unauthorized, "Missing or invalid upload token.", cancellationToken);
                return;
            }
        }

        if (!LogStoreService.IsSafeProfileId(profileId) || !_profileExists(profileId))
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status403Forbidden, "Unknown or invalid profileId.", cancellationToken);
            return;
        }

        string remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "local";
        if (!TryAcquireLogUploadSlot($"{remoteIp}:{profileId}"))
        {
            context.Response.Headers["Retry-After"] = "60";
            await WriteJsonErrorAsync(context, StatusCodes.Status429TooManyRequests, "Too many log uploads. Please wait a minute and try again.", cancellationToken);
            return;
        }

        if (!context.Request.HasFormContentType)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, "Expected multipart/form-data upload.", cancellationToken);
            return;
        }

        if (context.Request.ContentLength is > MaxCompressedLogRequestBytes)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Log upload exceeds the 2 MiB compressed request size limit.", cancellationToken);
            return;
        }

        IFormCollection form;
        try
        {
            var formOptions = new FormOptions
            {
                MultipartBodyLengthLimit = MaxCompressedLogRequestBytes,
                ValueLengthLimit = 64 * 1024,
                MultipartHeadersLengthLimit = 16 * 1024
            };
            form = await new FormFeature(context.Request, formOptions).ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Log upload exceeds the 2 MiB compressed request size limit.", cancellationToken);
            return;
        }
        catch (InvalidDataException ex)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message, cancellationToken);
            return;
        }

        if (form.Files.Count == 0)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, "No log files attached.", cancellationToken);
            return;
        }

        var openStreams = new List<Stream>(form.Files.Count);
        var parts = new List<UploadedLogPart>(form.Files.Count);
        try
        {
            foreach (var file in form.Files)
            {
                var stream = file.OpenReadStream();
                openStreams.Add(stream);
                bool isGzip = file.FileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(file.ContentType, "application/gzip", StringComparison.OrdinalIgnoreCase);
                parts.Add(new UploadedLogPart(file.FileName, stream, isGzip));
            }

            var batch = await _logStore.SaveBatchAsync(profileId, parts, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, batch, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message, cancellationToken);
        }
        finally
        {
            foreach (var s in openStreams)
            {
                await s.DisposeAsync();
            }
        }
    }

    private async Task HandleClientStatusAsync(
        HttpContext context,
        string profileId,
        CancellationToken cancellationToken)
    {
        if (_clientStatus is null)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Client status tracking is not initialized.", cancellationToken);
            return;
        }

        if (!LogStoreService.IsSafeProfileId(profileId) || !_profileExists(profileId))
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status403Forbidden, "Unknown or invalid profileId.", cancellationToken);
            return;
        }

        string remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "local";
        if (!TryAcquireRateSlot(_statusRateWindows, $"{remoteIp}:{profileId}", MaxStatusReportsPerWindow))
        {
            context.Response.Headers["Retry-After"] = "60";
            await WriteJsonErrorAsync(context, StatusCodes.Status429TooManyRequests, "Too many status check-ins.", cancellationToken);
            return;
        }

        if (context.Request.ContentLength is > MaxStatusReportBytes)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Status report exceeds 16 KiB limit.", cancellationToken);
            return;
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int totalRead = 0;
        int n;
        while ((n = await context.Request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            totalRead += n;
            if (totalRead > MaxStatusReportBytes)
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Status report exceeds 16 KiB limit.", cancellationToken);
                return;
            }
            ms.Write(buffer, 0, n);
        }

        ClientStatusReport? report;
        try
        {
            ms.Position = 0;
            report = await JsonSerializer.DeserializeAsync<ClientStatusReport>(ms, ManifestDocument.JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid JSON status report.", cancellationToken);
            return;
        }

        if (report is null)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, "Empty status report.", cancellationToken);
            return;
        }

        var saved = await _clientStatus.RecordAsync(profileId, report, cancellationToken);
        await WriteJsonAsync(context, StatusCodes.Status200OK, new { ok = true, recordedAt = saved.LastSeenUtc }, cancellationToken);
    }

    public ModFileEntry? GetBundledClientPluginEntry() =>
        TryGetBundledClientPlugin(out _, out var entry) ? entry : null;

    private List<ClientHelperEntry> GetBundledClientHelpers()
    {
        var list = new List<ClientHelperEntry>();
        foreach (string name in BundledHelperNames)
        {
            if (TryGetBundledHelper(name, out _, out var helper))
            {
                list.Add(helper);
            }
        }
        return list;
    }

    private bool TryGetBundledHelper(string relativePath, out string fullPath, out ClientHelperEntry helper)
    {
        fullPath = string.Empty;
        helper = null!;

        string? canonicalName = Array.Find(
            BundledHelperNames,
            n => n.Equals(relativePath, StringComparison.OrdinalIgnoreCase));
        if (canonicalName is null)
        {
            return false;
        }

        string? candidate = null;
        string bundled = Path.Combine(_paths.ClientBundleDir, canonicalName);
        if (File.Exists(bundled))
        {
            candidate = bundled;
        }
        else
        {
            string fallback = Path.Combine(_paths.GameRoot, canonicalName);
            if (File.Exists(fallback))
            {
                candidate = fallback;
            }
        }

        if (candidate is null)
        {
            return false;
        }

        var fi = new FileInfo(candidate);
        lock (_clientPluginCacheLock)
        {
            if (_helperCache.TryGetValue(canonicalName, out var cached) &&
                string.Equals(cached.FullPath, candidate, StringComparison.OrdinalIgnoreCase) &&
                cached.Length == fi.Length &&
                cached.LastWriteUtc == fi.LastWriteTimeUtc)
            {
                fullPath = candidate;
                helper = new ClientHelperEntry
                {
                    RelativePath = canonicalName,
                    Sha256 = cached.Sha256,
                    Size = cached.Length
                };
                return true;
            }
        }

        string sha256;
        using (var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
        }

        lock (_clientPluginCacheLock)
        {
            _helperCache[canonicalName] = (candidate, fi.Length, fi.LastWriteTimeUtc, sha256);
        }

        fullPath = candidate;
        helper = new ClientHelperEntry
        {
            RelativePath = canonicalName,
            Sha256 = sha256,
            Size = fi.Length
        };
        return true;
    }

    private static bool ContainsClientPath(Dictionary<string, ModEntry> mods, string relativePath)
    {
        foreach (var mod in mods.Values)
        {
            foreach (var f in mod.Files)
            {
                if (f.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryGetBundledClientPlugin(out string fullPath, out ModFileEntry entry)
    {
        string candidate = Path.Combine(_paths.GameRoot, "BepInEx", "plugins", "EbiFetch.dll");
        if (!File.Exists(candidate))
        {
            string fallback = _paths.ClientPluginBundlePath;
            if (!File.Exists(fallback))
            {
                fullPath = string.Empty;
                entry = null!;
                return false;
            }

            candidate = fallback;
        }

        var fi = new FileInfo(candidate);
        lock (_clientPluginCacheLock)
        {
            if (_clientPluginCache is { } cached &&
                string.Equals(cached.FullPath, candidate, StringComparison.Ordinal) &&
                cached.Length == fi.Length &&
                cached.LastWriteUtc == fi.LastWriteTimeUtc)
            {
                fullPath = cached.FullPath;
                entry = new ModFileEntry
                {
                    RelativePath = ClientPluginRelativePath,
                    Sha256 = cached.Sha256,
                    Size = cached.Length,
                    Side = FileSides.Client
                };
                return true;
            }
        }

        string sha256;
        using (var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
        }

        lock (_clientPluginCacheLock)
        {
            _clientPluginCache = (candidate, fi.Length, fi.LastWriteTimeUtc, sha256);
        }

        fullPath = candidate;
        entry = new ModFileEntry
        {
            RelativePath = ClientPluginRelativePath,
            Sha256 = sha256,
            Size = fi.Length,
            Side = FileSides.Client
        };
        return true;
    }

    private bool TryAcquireLogUploadSlot(string key) =>
        TryAcquireRateSlot(_uploadRateWindows, key, MaxLogUploadsPerWindow);

    private bool TryAcquireRateSlot(Dictionary<string, Queue<DateTimeOffset>> windows, string key, int maxPerWindow)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset cutoff = now - LogUploadRateWindow;

        lock (_rateLock)
        {
            if (windows.Count > 512)
            {
                foreach (string k in windows.Keys.ToList())
                {
                    var q = windows[k];
                    while (q.Count > 0 && q.Peek() < cutoff) q.Dequeue();
                    if (q.Count == 0) windows.Remove(k);
                }
            }

            if (!windows.TryGetValue(key, out var timestamps))
            {
                timestamps = new Queue<DateTimeOffset>();
                windows[key] = timestamps;
            }

            while (timestamps.Count > 0 && timestamps.Peek() < cutoff)
            {
                timestamps.Dequeue();
            }

            if (timestamps.Count >= maxPerWindow)
            {
                return false;
            }

            timestamps.Enqueue(now);
            return true;
        }
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        byte[] aBytes = Encoding.UTF8.GetBytes(a);
        byte[] bBytes = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    private static Task WriteJsonAsync<T>(HttpContext context, int statusCode, T value, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, value, ManifestDocument.JsonOptions, cancellationToken);
    }

    private static Task WriteJsonErrorAsync(HttpContext context, int statusCode, string message, CancellationToken cancellationToken) =>
        WriteJsonAsync(context, statusCode, new { error = message }, cancellationToken);
}
