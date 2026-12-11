using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.AspNetCore.Http;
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
    private const string FilesPrefix = "/ebifetch/api/files/";
    private const string LogsPrefix = "/ebifetch/api/logs/";

    private static readonly HashSet<string> AlreadyCompressedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".gz", ".png", ".jpg", ".jpeg", ".webp", ".ogg", ".mp3", ".mp4", ".bundle"
    };

    private readonly ServerPathService _paths;
    private readonly ManifestStore _manifestStore;
    private readonly LogStoreService _logStore;
    private readonly ServerConfigService _configService;
    private readonly Func<string, bool> _profileExists;
    private readonly Func<string> _sptVersionProvider;
    private readonly ILogger<EbiFetchHttpListener> _logger;

    public EbiFetchHttpListener(
        ServerPathService paths,
        ManifestStore manifestStore,
        LogStoreService logStore,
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
            logger)
    {
    }

    internal EbiFetchHttpListener(
        ServerPathService paths,
        ManifestStore manifestStore,
        LogStoreService logStore,
        ServerConfigService configService,
        Func<string, bool> profileExists,
        Func<string> sptVersionProvider,
        ILogger<EbiFetchHttpListener> logger)
    {
        _paths = paths;
        _manifestStore = manifestStore;
        _logStore = logStore;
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
        var payload = new
        {
            serverVersion = typeof(ModMetadata).Assembly.GetName().Version?.ToString(3) ?? "1.0.2",
            sptVersion = _sptVersionProvider(),
            modCount = manifest.Mods.Count
        };

        await WriteJsonAsync(context, StatusCodes.Status200OK, payload, cancellationToken);
    }

    private async Task HandleManifestAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var manifest = await _manifestStore.RehashModifiedFilesAsync(cancellationToken);
        context.Response.Headers["X-EbiFetch-Spt-Version"] = _sptVersionProvider();
        await WriteJsonAsync(context, StatusCodes.Status200OK, manifest, cancellationToken);
    }

    private async Task HandleFileDownloadAsync(
        HttpContext context,
        string encodedRelativePath,
        CancellationToken cancellationToken)
    {
        string relativePath = Uri.UnescapeDataString(encodedRelativePath).Replace('\\', '/').TrimStart('/');

        // Strict allowlist: serve ONLY client-side files tracked in manifest.json.
        var entry = _manifestStore.FindClientFile(relativePath);
        if (entry is null)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "File is not in client manifest.", cancellationToken);
            return;
        }

        string fullPath = _paths.ResolveSafeFullPath(entry.RelativePath);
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
        string configuredToken = _configService.Current.UploadToken;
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

        if (!context.Request.HasFormContentType)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status400BadRequest, "Expected multipart/form-data upload.", cancellationToken);
            return;
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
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
