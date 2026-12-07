using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public sealed record UploadedLogPart(string FileName, Stream Content, bool IsGzipped);

public sealed record LogBatchInfo(string ProfileId, string Timestamp, IReadOnlyList<LogFileInfo> Files);

public sealed record LogFileInfo(string FileName, long SizeBytes);

/// <summary>
/// Stores uploaded client logs under data/logs/&lt;profileId&gt;/&lt;timestamp&gt;/ and retains only the
/// most recent N batches per profile (default 5).
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed partial class LogStoreService(
    ServerPathService paths,
    ServerConfigService configService,
    ILogger<LogStoreService> logger)
{
    private static readonly IReadOnlyDictionary<string, string> AllowedLogNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["LogOutput.log"] = "LogOutput.log",
            ["LogOutput.log.gz"] = "LogOutput.log",
            ["LogOutput-prev.log"] = "LogOutput-prev.log",
            ["LogOutput-prev.log.gz"] = "LogOutput-prev.log",
            ["Player.log"] = "Player.log",
            ["Player.log.gz"] = "Player.log",
            ["Player-prev.log"] = "Player-prev.log",
            ["Player-prev.log.gz"] = "Player-prev.log"
        };

    private readonly SemaphoreSlim _gate = new(1, 1);

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex SafeIdRegex();

    [GeneratedRegex(@"^[0-9]{8}-[0-9]{6}-[0-9]{3}$")]
    private static partial Regex SafeTimestampRegex();

    public static bool IsSafeProfileId(string? profileId) =>
        !string.IsNullOrWhiteSpace(profileId) && SafeIdRegex().IsMatch(profileId);

    public async Task<LogBatchInfo> SaveBatchAsync(
        string profileId,
        IReadOnlyList<UploadedLogPart> parts,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeProfileId(profileId))
        {
            throw new ArgumentException("Invalid profileId.", nameof(profileId));
        }

        if (parts.Count == 0)
        {
            throw new ArgumentException("At least one log file is required.", nameof(parts));
        }

        long maxBytes = Math.Max(1, configService.Current.MaxLogUploadMb) * 1024L * 1024L;
        int keepCount = Math.Max(1, configService.Current.MaxRetainedLogsPerProfile);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            string profileDir = Path.Combine(paths.LogsRoot, profileId);
            Directory.CreateDirectory(profileDir);

            string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
            string batchDir = Path.Combine(profileDir, timestamp);
            while (Directory.Exists(batchDir))
            {
                await Task.Delay(2, cancellationToken);
                timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
                batchDir = Path.Combine(profileDir, timestamp);
            }

            Directory.CreateDirectory(batchDir);
            var savedFiles = new List<LogFileInfo>();

            try
            {
                foreach (var part in parts)
                {
                    string baseName = Path.GetFileName(part.FileName.Trim());
                    if (!AllowedLogNames.TryGetValue(baseName, out string? canonicalName))
                    {
                        throw new InvalidDataException(
                            $"Log filename '{baseName}' is not allowed. Only LogOutput.log and Player.log are accepted.");
                    }

                    bool isGzip = part.IsGzipped || baseName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
                    string destPath = Path.Combine(batchDir, canonicalName);
                    long written = await CopyWithLimitAsync(part.Content, destPath, isGzip, maxBytes, cancellationToken);
                    savedFiles.Add(new LogFileInfo(canonicalName, written));
                }

                PruneOldBatches(profileDir, keepCount);
                logger.LogInformation(
                    "EbiFetch: saved {Count} client log(s) for profile '{ProfileId}' ({Timestamp}).",
                    savedFiles.Count, profileId, timestamp);

                return new LogBatchInfo(profileId, timestamp, savedFiles);
            }
            catch
            {
                try { Directory.Delete(batchDir, recursive: true); } catch { /* best effort */ }
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<string> ListProfiles()
    {
        if (!Directory.Exists(paths.LogsRoot))
        {
            return [];
        }

        return Directory.EnumerateDirectories(paths.LogsRoot)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && SafeIdRegex().IsMatch(name!))
            .Cast<string>()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<LogBatchInfo> ListBatches(string profileId)
    {
        if (!IsSafeProfileId(profileId))
        {
            return [];
        }

        string profileDir = Path.Combine(paths.LogsRoot, profileId);
        if (!Directory.Exists(profileDir))
        {
            return [];
        }

        var batches = new List<LogBatchInfo>();
        foreach (string dir in Directory.EnumerateDirectories(profileDir)
                     .OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            string ts = Path.GetFileName(dir);
            if (!SafeTimestampRegex().IsMatch(ts))
            {
                continue;
            }

            var files = Directory.EnumerateFiles(dir)
                .Select(f => new FileInfo(f))
                .Where(fi => AllowedLogNames.ContainsKey(fi.Name))
                .OrderBy(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
                .Select(fi => new LogFileInfo(fi.Name, fi.Length))
                .ToList();

            batches.Add(new LogBatchInfo(profileId, ts, files));
        }

        return batches;
    }

    public string? TryResolveLogPath(string profileId, string timestamp, string fileName)
    {
        if (!IsSafeProfileId(profileId) ||
            !SafeTimestampRegex().IsMatch(timestamp) ||
            !AllowedLogNames.TryGetValue(fileName, out string? canonicalName) ||
            !canonicalName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string full = Path.GetFullPath(Path.Combine(paths.LogsRoot, profileId, timestamp, canonicalName));
        string root = Path.GetFullPath(paths.LogsRoot) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.Ordinal) || !File.Exists(full))
        {
            return null;
        }

        return full;
    }

    private static async Task<long> CopyWithLimitAsync(
        Stream source,
        string destPath,
        bool decompressGzip,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using Stream reader = decompressGzip
            ? new GZipStream(source, CompressionMode.Decompress, leaveOpen: true)
            : source;

        await using var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Decompressed log exceeded {maxBytes / (1024 * 1024)} MiB limit.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return total;
    }

    private void PruneOldBatches(string profileDir, int keepCount)
    {
        var dirs = Directory.EnumerateDirectories(profileDir)
            .Select(d => (Path: d, Name: Path.GetFileName(d)))
            .Where(x => SafeTimestampRegex().IsMatch(x.Name))
            .OrderByDescending(x => x.Name, StringComparer.Ordinal)
            .Skip(keepCount)
            .ToList();

        foreach (var old in dirs)
        {
            try
            {
                Directory.Delete(old.Path, recursive: true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "EbiFetch: failed to prune old log batch '{Dir}'.", old.Path);
            }
        }
    }
}
