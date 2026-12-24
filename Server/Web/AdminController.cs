using System.Text.Json;
using EbiFetch.Server.Models;
using EbiFetch.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace EbiFetch.Server.Web;

/// <summary>
/// Authorized admin endpoints complementing the Blazor SIC page:
/// - Streaming multipart .zip/.7z upload (avoids Blazor SignalR payload limits on multi-GB mods)
/// - Direct file download for retained client logs
/// </summary>
[ApiController]
[Authorize(Policy = "Administrator")]
[IgnoreAntiforgeryToken]
[Route("ebifetch/admin")]
public sealed class AdminController(
    ServerPathService paths,
    ManifestStore manifestStore,
    ModInstallerService installer,
    ForgeClient forgeClient,
    LogStoreService logStore,
    ILogger<AdminController> logger) : ControllerBase
{
    private const long MaxUploadBytes = 8L * 1024 * 1024 * 1024; // 8 GiB safety ceiling matching ForgeClient

    [HttpPost("upload")]
    [RequestSizeLimit(MaxUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes)]
    public async Task<IActionResult> UploadModArchiveAsync(
        [FromForm] IFormFile? file,
        [FromForm] string? modId,
        [FromForm] string? name,
        [FromForm] string? version,
        [FromForm] string? tier,
        [FromForm] bool syncToHeadless,
        [FromForm] string? configPolicy,
        [FromForm] string? forgeUrl,
        [FromForm] string? description,
        [FromForm] string? replaceConflictingModIds,
        [FromForm] bool ignoreUntrackedFiles,
        CancellationToken cancellationToken)
    {
        if (!IsSameOriginRequest())
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cross-origin upload request blocked." });
        }

        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "An archive file (.zip or .7z) is required." });
        }

        string safeFileName = Path.GetFileName(file.FileName.Trim());
        if (!ArchiveNormalizer.IsSupportedArchive(safeFileName))
        {
            return BadRequest(new { error = "Only .zip and .7z archives are supported." });
        }

        string resolvedModId = string.IsNullOrWhiteSpace(modId)
            ? SanitizeSlug(Path.GetFileNameWithoutExtension(safeFileName))
            : modId.Trim();
        string resolvedName = string.IsNullOrWhiteSpace(name) ? resolvedModId : name.Trim();
        int? parsedForgeId = ForgeClient.TryParseModId(forgeUrl, out int fid) ? fid : null;

        string uploadDir = Path.Combine(paths.StagingRoot, $"upload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(uploadDir);
        string archivePath = Path.Combine(uploadDir, safeFileName);

        try
        {
            await using (var fs = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await file.CopyToAsync(fs, cancellationToken);
            }

            string resolvedConfigPolicy = string.IsNullOrWhiteSpace(configPolicy) ? ConfigPolicies.SeedIfMissing : configPolicy.Trim();
            var replaceIds = string.IsNullOrWhiteSpace(replaceConflictingModIds)
                ? []
                : replaceConflictingModIds
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            var result = await installer.InstallOrUpdateFromArchiveAsync(
                archivePath,
                new ModInstallRequest
                {
                    ModId = resolvedModId,
                    Name = resolvedName,
                    Version = string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Trim(),
                    Tier = string.IsNullOrWhiteSpace(tier) ? ModTiers.Enforced : tier.Trim(),
                    SyncToHeadless = syncToHeadless,
                    ConfigPolicy = resolvedConfigPolicy,
                    ForgeId = parsedForgeId,
                    ForgeUrl = string.IsNullOrWhiteSpace(forgeUrl) ? null : forgeUrl.Trim(),
                    Description = description?.Trim() ?? string.Empty,
                    PreserveExistingConfigs = replaceIds.Count > 0 && resolvedConfigPolicy == ConfigPolicies.SeedIfMissing,
                    IgnoreUntrackedFiles = ignoreUntrackedFiles,
                    ReplaceConflictingModIds = replaceIds
                },
                cancellationToken);

            forgeClient.InvalidateUpdateCache();
            return Ok(result);
        }
        catch (ModOwnershipConflictException ex)
        {
            return Conflict(new { error = ex.Message, conflicts = ex.Conflicts });
        }
        catch (ArchiveUntrackedFilesException ex)
        {
            return UnprocessableEntity(new
            {
                error = ex.Message,
                untrackedFiles = ex.UntrackedFiles,
                installableFileCount = ex.InstallableFileCount
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "EbiFetch admin upload failed for '{FileName}'.", safeFileName);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Unexpected error while installing archive." });
        }
        finally
        {
            try { Directory.Delete(uploadDir, recursive: true); } catch { /* swept on next boot */ }
        }
    }

    [HttpGet("export")]
    public IActionResult ExportConfig()
    {
        var export = ServerConfigExport.FromManifest(manifestStore.GetSnapshot());
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(export, ManifestDocument.JsonOptions);
        string fileName = $"ebifetch-config-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json";
        return File(bytes, "application/json; charset=utf-8", fileName);
    }

    [HttpGet("logs/{profileId}/{timestamp}/{fileName}")]
    public IActionResult DownloadLog(string profileId, string timestamp, string fileName)
    {
        string? fullPath = logStore.TryResolveLogPath(profileId, timestamp, fileName);
        if (fullPath is null)
        {
            return NotFound(new { error = "Log file not found." });
        }

        string downloadName = $"{profileId}_{timestamp}_{Path.GetFileName(fullPath)}";
        return PhysicalFile(fullPath, "text/plain; charset=utf-8", downloadName);
    }

    private bool IsSameOriginRequest()
    {
        if (Request is null) return true;

        string secFetchSite = Request.Headers["Sec-Fetch-Site"].ToString();
        if (!string.IsNullOrEmpty(secFetchSite) &&
            !secFetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase) &&
            !secFetchSite.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string origin = Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
            {
                return false;
            }

            if (Request.Host.HasValue &&
                !string.Equals(originUri.Authority, Request.Host.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string SanitizeSlug(string raw)
    {
        var chars = raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')
            .ToArray();
        string slug = new string(chars).Trim('-');
        return string.IsNullOrEmpty(slug) ? $"mod-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}" : slug[..Math.Min(slug.Length, 128)];
    }
}
