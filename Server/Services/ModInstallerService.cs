using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using EbiFetch.Server.Models;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public sealed record ModInstallRequest
{
    public required string ModId { get; init; }
    public required string Name { get; init; }
    public string Tier { get; init; } = ModTiers.Enforced;
    public bool SyncToHeadless { get; init; }
    public string Version { get; init; } = "0.0.0";
    public int? ForgeId { get; init; }
    public string? ForgeUrl { get; init; }
    public string Description { get; init; } = string.Empty;
    public string ConfigPolicy { get; init; } = ConfigPolicies.SeedIfMissing;
    public bool PreserveExistingConfigs { get; init; }
}

public sealed record ModInstallProgress(
    string Phase,
    int Completed,
    int Total,
    string CurrentFile,
    long BytesWritten,
    bool IsPercentage = false);

public sealed record ModInstallResult(
    string ModId,
    ModEntry Entry,
    int AddedOrUpdatedCount,
    int RemovedOrphanCount,
    int DiscardedClutterCount,
    bool RestartRequired,
    int PreservedConfigCount = 0);

public sealed record ModDeleteResult(
    string ModId,
    int DeletedCount,
    int StagedForRestartCount,
    bool RestartRequired);

/// <summary>
/// Stages mod archives, computes SHA-256 hashes, diffs updates against manifest.json,
/// applies files atomically, removes orphaned files, and handles clean mod deletion.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed partial class ModInstallerService(
    ServerPathService paths,
    ManifestStore manifestStore,
    ILogger<ModInstallerService> logger,
    ActivityLogService? activityLog = null,
    ServerConfigService? configService = null)
{
    private const int IoBufferBytes = 256 * 1024;
    private readonly SemaphoreSlim _opGate = new(1, 1);

    [GeneratedRegex(@"^[a-zA-Z0-9._-]{1,128}$")]
    private static partial Regex ValidModIdRegex();

    public void SweepStartupDebris()
    {
        SweepDirectory(paths.StagingRoot, "staging");
        SweepDirectory(paths.PendingDeleteRoot, "pending-delete");
    }

    public async Task<ModInstallResult> InstallOrUpdateFromArchiveAsync(
        string archivePath,
        ModInstallRequest request,
        CancellationToken cancellationToken = default,
        IProgress<ModInstallProgress>? progress = null)
    {
        ValidateRequest(request);
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("Archive file not found.", archivePath);
        }

        var sw = Stopwatch.StartNew();
        string archiveName = Path.GetFileName(archivePath);
        progress?.Report(new ModInstallProgress($"Inspecting {archiveName}...", 0, 0, string.Empty, 0));
        logger.LogInformation("EbiFetch: inspecting archive '{Archive}' for mod '{ModId}' ({Name} {Version})",
            archiveName, request.ModId, request.Name, request.Version);

        var plan = await Task.Run(() =>
        {
            var entries = ArchiveNormalizer.ListEntries(archivePath);
            string? refusal = ArchiveNormalizer.BuildPlan(entries, paths.IsProtectedSelfPath, out var built);
            if (refusal is not null || built is null)
            {
                throw new InvalidDataException(refusal ?? "Archive validation failed.");
            }
            return built;
        }, cancellationToken);

        logger.LogInformation(
            "EbiFetch: extracting '{ModId}' — {FileCount} file(s) planned ({ClutterCount} clutter discarded)",
            request.ModId, plan.Files.Count, plan.DiscardedClutter.Count);

        string stagingDir = Path.Combine(paths.StagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);

        try
        {
            // Extract into staging and hash every file on a background thread
            // so Blazor SignalR stays responsive and live progress updates reach the browser.
            var stagedFiles = await ExtractAndHashToStagingAsync(
                archivePath, plan, stagingDir, request.ModId, progress, cancellationToken);

            logger.LogInformation(
                "EbiFetch: extracted & hashed {Count} file(s) for '{ModId}' in {Sec:F1}s; applying to disk...",
                stagedFiles.Count, request.ModId, sw.Elapsed.TotalSeconds);
            progress?.Report(new ModInstallProgress("Installing files to SPT directories...", 0, stagedFiles.Count, string.Empty, 0));

            await _opGate.WaitAsync(cancellationToken);
            try
            {
                var snapshot = manifestStore.GetSnapshot();
                EnsureNoOwnershipConflict(snapshot, request.ModId, stagedFiles.Select(f => f.Entry.RelativePath));

                snapshot.Mods.TryGetValue(request.ModId, out var existing);

                var newPaths = new HashSet<string>(
                    stagedFiles.Select(f => f.Entry.RelativePath),
                    StringComparer.OrdinalIgnoreCase);

                var orphans = existing?.Files
                    .Where(f => !newPaths.Contains(f.RelativePath))
                    .ToList() ?? [];

                bool serverTouched = stagedFiles.Any(f => f.Entry.Side == FileSides.Server) ||
                                     orphans.Any(f => f.Side == FileSides.Server);

                // 1. Place new / updated files from staging into live SPT directories.
                int placed = 0;
                int preservedConfigs = 0;
                var finalFiles = new List<ModFileEntry>(stagedFiles.Count);
                foreach (var (entry, stagedFullPath) in stagedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string destPath = paths.ResolveSafeFullPath(entry.RelativePath);
                    if (request.PreserveExistingConfigs &&
                        IsConfigLikePath(entry.RelativePath) &&
                        File.Exists(destPath))
                    {
                        var diskInfo = new FileInfo(destPath);
                        string diskSha = ComputeDiskFileSha256(destPath);
                        finalFiles.Add(entry with { Sha256 = diskSha, Size = diskInfo.Length });
                        preservedConfigs++;
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                        MoveIntoPlace(stagedFullPath, destPath);
                        finalFiles.Add(entry);
                    }

                    placed++;
                    if (placed == stagedFiles.Count || placed % 50 == 0)
                    {
                        progress?.Report(new ModInstallProgress("Installing files to SPT directories...", placed, stagedFiles.Count, entry.RelativePath, 0));
                    }
                }

                // 2. Delete orphaned files from the previous version and prune empty parent directories.
                foreach (var orphan in orphans)
                {
                    RemoveOrStageFile(orphan.RelativePath);
                }

                var newModEntry = new ModEntry
                {
                    Name = request.Name.Trim(),
                    Tier = request.Tier,
                    SyncToHeadless = request.Tier == ModTiers.Enforced && request.SyncToHeadless,
                    Version = request.Version.Trim(),
                    ForgeId = request.ForgeId,
                    ForgeUrl = string.IsNullOrWhiteSpace(request.ForgeUrl) ? null : request.ForgeUrl.Trim(),
                    Description = request.Description.Trim(),
                    ConfigPolicy = request.ConfigPolicy,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Files = [.. finalFiles.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)]
                };

                // 3. Commit unified mod entry atomically to manifest.json.
                await manifestStore.UpdateAsync(doc =>
                {
                    doc.Mods[request.ModId] = newModEntry;
                    return doc;
                }, cancellationToken);

                if (serverTouched)
                {
                    manifestStore.MarkRestartRequired();
                }

                logger.LogInformation(
                    "EbiFetch: installed/updated mod '{ModId}' ({Version}): {Files} file(s), {Orphans} orphan(s) removed, {Preserved} config(s) preserved, serverRestart={Restart}",
                    request.ModId, newModEntry.Version, newModEntry.Files.Count, orphans.Count, preservedConfigs, serverTouched);

                bool isUpdate = existing is not null;
                string summary = isUpdate
                    ? $"Updated {newModEntry.Name}: {existing!.Version} → {newModEntry.Version}"
                    : $"Installed {newModEntry.Name} ({newModEntry.Version})";
                var detailParts = new List<string>
                {
                    $"{newModEntry.Files.Count} file(s)",
                    $"tier: {newModEntry.Tier}"
                };
                if (orphans.Count > 0) detailParts.Add($"{orphans.Count} orphan(s) removed");
                if (preservedConfigs > 0) detailParts.Add($"{preservedConfigs} config(s) preserved");
                if (plan.DiscardedClutter.Count > 0) detailParts.Add($"{plan.DiscardedClutter.Count} clutter discarded");
                if (serverTouched) detailParts.Add("server restart required");
                activityLog?.Record(
                    isUpdate ? ActivityActions.Update : ActivityActions.Install,
                    request.ModId,
                    newModEntry.Name,
                    summary,
                    string.Join(" · ", detailParts));

                return new ModInstallResult(
                    request.ModId,
                    newModEntry,
                    newModEntry.Files.Count - preservedConfigs,
                    orphans.Count,
                    plan.DiscardedClutter.Count,
                    serverTouched,
                    preservedConfigs);
            }
            finally
            {
                _opGate.Release();
            }
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    public async Task<ModDeleteResult> DeleteModAsync(string modId, CancellationToken cancellationToken = default)
    {
        await _opGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = manifestStore.GetSnapshot();
            if (!snapshot.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not installed.");
            }

            int deleted = 0;
            int staged = 0;
            bool serverTouched = false;

            foreach (var file in mod.Files)
            {
                if (file.Side == FileSides.Server)
                {
                    serverTouched = true;
                }

                if (RemoveOrStageFile(file.RelativePath))
                {
                    staged++;
                }
                else
                {
                    deleted++;
                }
            }

            await manifestStore.UpdateAsync(doc =>
            {
                doc.Mods.Remove(modId);
                return doc;
            }, cancellationToken);

            if (serverTouched)
            {
                manifestStore.MarkRestartRequired();
            }

            logger.LogInformation(
                "EbiFetch: deleted mod '{ModId}' ({Deleted} deleted, {Staged} staged for restart, serverRestart={Restart})",
                modId, deleted, staged, serverTouched);

            var delDetails = new List<string> { $"{deleted} file(s) deleted" };
            if (staged > 0) delDetails.Add($"{staged} staged for restart");
            if (serverTouched) delDetails.Add("server restart required");
            activityLog?.Record(
                ActivityActions.Delete,
                modId,
                mod.Name,
                $"Deleted {mod.Name} ({mod.Version})",
                string.Join(" · ", delDetails));

            return new ModDeleteResult(modId, deleted, staged, serverTouched);
        }
        finally
        {
            _opGate.Release();
        }
    }

    /// <summary>
    /// Checks whether all expected files of an exported mod already exist on disk with matching SHA-256 hashes
    /// (allowing config-like files to differ so server customizations are preserved). If so, adopts the mod
    /// directly into manifest.json without downloading or touching disk. Returns null if a Forge download is needed.
    /// </summary>
    public async Task<ModInstallResult?> TryAdoptFromDiskAsync(
        ModInstallRequest request,
        IReadOnlyList<ModFileEntry> expectedFiles,
        CancellationToken cancellationToken = default,
        IProgress<ModInstallProgress>? progress = null)
    {
        ValidateRequest(request);
        if (expectedFiles.Count == 0)
        {
            return null;
        }

        // Fast existence check before hashing anything.
        var resolved = new List<(ModFileEntry Expected, string FullPath, bool IsConfig)>(expectedFiles.Count);
        foreach (var file in expectedFiles)
        {
            if (paths.IsProtectedSelfPath(file.RelativePath))
            {
                return null;
            }

            string fullPath;
            try
            {
                fullPath = paths.ResolveSafeFullPath(file.RelativePath);
            }
            catch
            {
                return null;
            }

            if (!File.Exists(fullPath))
            {
                return null;
            }

            bool isConfig = IsConfigLikePath(file.RelativePath);
            if (!isConfig && file.Size > 0 && new FileInfo(fullPath).Length != file.Size)
            {
                return null;
            }

            resolved.Add((file, fullPath, isConfig));
        }

        var verified = new ModFileEntry[resolved.Count];
        int matched = 0;
        int preservedConfigs = 0;
        bool mismatch = false;
        long bytesHashed = 0;
        var sw = Stopwatch.StartNew();
        long lastUiMs = 0;

        await Task.Run(() =>
        {
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                CancellationToken = cancellationToken
            };

            Parallel.For(0, resolved.Count, opts, (i, loopState) =>
            {
                if (Volatile.Read(ref mismatch))
                {
                    loopState.Stop();
                    return;
                }

                var (expected, fullPath, isConfig) = resolved[i];
                var fi = new FileInfo(fullPath);
                string actualSha = ComputeDiskFileSha256(fullPath);

                if (!string.IsNullOrEmpty(expected.Sha256) &&
                    !string.Equals(actualSha, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    if (!isConfig)
                    {
                        Volatile.Write(ref mismatch, true);
                        loopState.Stop();
                        return;
                    }

                    Interlocked.Increment(ref preservedConfigs);
                }

                verified[i] = expected with { Sha256 = actualSha, Size = fi.Length };
                int done = Interlocked.Increment(ref matched);
                long totalBytes = Interlocked.Add(ref bytesHashed, fi.Length);
                long elapsed = sw.ElapsedMilliseconds;
                long prev = Volatile.Read(ref lastUiMs);
                if (done == resolved.Count || (elapsed - prev >= 250 && Interlocked.CompareExchange(ref lastUiMs, elapsed, prev) == prev))
                {
                    progress?.Report(new ModInstallProgress(
                        "Verifying existing files on disk...", done, resolved.Count, expected.RelativePath, totalBytes));
                }
            });
        }, cancellationToken);

        if (mismatch)
        {
            return null;
        }

        return await CommitAdoptedEntriesAsync(request, verified, preservedConfigs, "Adopted from disk (verified)", cancellationToken);
    }

    /// <summary>
    /// Hashes an explicit list of existing untracked files on disk and registers them as a unified managed mod
    /// in manifest.json without modifying or moving any files on disk.
    /// </summary>
    public async Task<ModInstallResult> AdoptFilesFromDiskAsync(
        ModInstallRequest request,
        IReadOnlyList<(string RelativePath, string Side)> files,
        CancellationToken cancellationToken = default,
        IProgress<ModInstallProgress>? progress = null)
    {
        ValidateRequest(request);
        if (files.Count == 0)
        {
            throw new ArgumentException("At least one file is required to adopt a mod.", nameof(files));
        }

        var distinct = new List<(string RelativePath, string Side, string FullPath)>(files.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, side) in files)
        {
            string norm = rel.Replace('\\', '/').TrimStart('/');
            if (!seen.Add(norm))
            {
                continue;
            }

            if (paths.IsProtectedSelfPath(norm))
            {
                throw new InvalidOperationException($"Refusing to adopt protected EbiFetch path '{norm}'.");
            }

            if (!FileSides.IsValid(side))
            {
                throw new ArgumentException($"Invalid file side '{side}' for '{norm}'.", nameof(files));
            }

            string fullPath = paths.ResolveSafeFullPath(norm);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"File to adopt does not exist on disk: '{norm}'.", fullPath);
            }

            distinct.Add((norm, side, fullPath));
        }

        var hashed = new ModFileEntry[distinct.Count];
        int completed = 0;
        long bytesHashed = 0;
        var sw = Stopwatch.StartNew();
        long lastUiMs = 0;

        await Task.Run(() =>
        {
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                CancellationToken = cancellationToken
            };

            Parallel.For(0, distinct.Count, opts, i =>
            {
                var (rel, side, fullPath) = distinct[i];
                var fi = new FileInfo(fullPath);
                string sha = ComputeDiskFileSha256(fullPath);
                hashed[i] = new ModFileEntry
                {
                    RelativePath = rel,
                    Sha256 = sha,
                    Size = fi.Length,
                    Side = side
                };

                int done = Interlocked.Increment(ref completed);
                long totalBytes = Interlocked.Add(ref bytesHashed, fi.Length);
                long elapsed = sw.ElapsedMilliseconds;
                long prev = Volatile.Read(ref lastUiMs);
                if (done == distinct.Count || (elapsed - prev >= 250 && Interlocked.CompareExchange(ref lastUiMs, elapsed, prev) == prev))
                {
                    progress?.Report(new ModInstallProgress(
                        "Hashing existing files on disk...", done, distinct.Count, rel, totalBytes));
                }
            });
        }, cancellationToken);

        return await CommitAdoptedEntriesAsync(request, hashed, 0, "Adopted from disk", cancellationToken);
    }

    public static bool IsConfigLikePath(string canonicalRelativePath)
    {
        string norm = (canonicalRelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        if (norm.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string fileName = Path.GetFileName(norm);
        if (norm.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith(".toml", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (norm.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase) &&
            (norm.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
             norm.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) ||
             norm.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (norm.StartsWith($"{ServerPathService.CanonicalServerDir}/user/mods/", StringComparison.OrdinalIgnoreCase) &&
            (norm.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
             norm.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase)) &&
            (norm.Contains("/config/", StringComparison.OrdinalIgnoreCase) ||
             norm.Contains("/configs/", StringComparison.OrdinalIgnoreCase) ||
             fileName.Contains("config", StringComparison.OrdinalIgnoreCase) ||
             fileName.Contains("settings", StringComparison.OrdinalIgnoreCase) ||
             fileName.Contains("options", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private async Task<ModInstallResult> CommitAdoptedEntriesAsync(
        ModInstallRequest request,
        IReadOnlyList<ModFileEntry> entries,
        int preservedConfigs,
        string actionLabel,
        CancellationToken cancellationToken)
    {
        await _opGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = manifestStore.GetSnapshot();
            EnsureNoOwnershipConflict(snapshot, request.ModId, entries.Select(f => f.RelativePath));

            var newModEntry = new ModEntry
            {
                Name = request.Name.Trim(),
                Tier = request.Tier,
                SyncToHeadless = request.Tier == ModTiers.Enforced && request.SyncToHeadless,
                Version = request.Version.Trim(),
                ForgeId = request.ForgeId,
                ForgeUrl = string.IsNullOrWhiteSpace(request.ForgeUrl) ? null : request.ForgeUrl.Trim(),
                Description = request.Description.Trim(),
                ConfigPolicy = request.ConfigPolicy,
                UpdatedAt = DateTimeOffset.UtcNow,
                Files = [.. entries.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)]
            };

            await manifestStore.UpdateAsync(doc =>
            {
                doc.Mods[request.ModId] = newModEntry;
                return doc;
            }, cancellationToken);

            var detailParts = new List<string>
            {
                $"{newModEntry.Files.Count} file(s)",
                $"tier: {newModEntry.Tier}"
            };
            if (preservedConfigs > 0) detailParts.Add($"{preservedConfigs} config(s) preserved");

            logger.LogInformation(
                "EbiFetch: {Action} mod '{ModId}' ({Version}): {Files} file(s), {Preserved} config(s) preserved",
                actionLabel, request.ModId, newModEntry.Version, newModEntry.Files.Count, preservedConfigs);

            activityLog?.Record(
                ActivityActions.Install,
                request.ModId,
                newModEntry.Name,
                $"{actionLabel}: {newModEntry.Name} ({newModEntry.Version})",
                string.Join(" · ", detailParts));

            return new ModInstallResult(
                request.ModId,
                newModEntry,
                newModEntry.Files.Count,
                RemovedOrphanCount: 0,
                DiscardedClutterCount: 0,
                RestartRequired: false,
                PreservedConfigCount: preservedConfigs);
        }
        finally
        {
            _opGate.Release();
        }
    }

    private static string ComputeDiskFileSha256(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static void ValidateRequest(ModInstallRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ModId) || !ValidModIdRegex().IsMatch(request.ModId))
        {
            throw new ArgumentException("ModId must be 1-128 characters using letters, digits, '.', '_', or '-'.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Mod name must not be empty.", nameof(request));
        }

        if (!ModTiers.IsValid(request.Tier))
        {
            throw new ArgumentException($"Invalid tier '{request.Tier}'.", nameof(request));
        }

        if (!ConfigPolicies.IsValid(request.ConfigPolicy))
        {
            throw new ArgumentException($"Invalid configPolicy '{request.ConfigPolicy}'.", nameof(request));
        }
    }

    private async Task<List<(ModFileEntry Entry, string StagedPath)>> ExtractAndHashToStagingAsync(
        string archivePath,
        NormalizedArchivePlan plan,
        string stagingDir,
        string modId,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var format = ArchiveNormalizer.GetArchiveFormat(archivePath);

        if (format == ArchiveNormalizer.ArchiveFormat.SevenZip)
        {
            string? sevenZipExe = ArchiveNormalizer.FindSevenZipExecutable(
                paths.ModFolder,
                configService?.Current.SevenZipPath);

            if (sevenZipExe is not null)
            {
                try
                {
                    return await ExtractSevenZipNativeAndHashAsync(
                        sevenZipExe, archivePath, plan, stagingDir, modId, progress, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not InvalidDataException)
                {
                    logger.LogWarning(
                        ex,
                        "EbiFetch: native 7-Zip ('{Exe}') unavailable or failed to launch; falling back to managed SharpCompress.",
                        sevenZipExe);
                }
            }
        }

        if (format == ArchiveNormalizer.ArchiveFormat.Zip && plan.Files.Count > 1)
        {
            return await Task.Run(
                () => ExtractZipParallelAndHash(archivePath, plan, stagingDir, modId, progress, cancellationToken),
                cancellationToken);
        }

        return await Task.Run(
            () => ExtractAndHashStreaming(archivePath, plan, stagingDir, modId, progress, cancellationToken),
            cancellationToken);
    }

    private async Task<List<(ModFileEntry Entry, string StagedPath)>> ExtractSevenZipNativeAndHashAsync(
        string sevenZipExe,
        string archivePath,
        NormalizedArchivePlan plan,
        string stagingDir,
        string modId,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        string rawDir = Path.Combine(stagingDir, "_raw");
        var sw = Stopwatch.StartNew();
        long lastLogMs = 0;

        logger.LogInformation(
            "EbiFetch: extracting '{ModId}' using native 7-Zip ({Exe})...",
            modId, Path.GetFileName(sevenZipExe));
        string archiveName = Path.GetFileName(archivePath);
        progress?.Report(new ModInstallProgress("Extracting .7z (native 7-Zip)...", 0, 100, archiveName, 0, IsPercentage: true));

        await ArchiveNormalizer.ExtractSevenZipNativeAsync(
            sevenZipExe,
            archivePath,
            rawDir,
            pct =>
            {
                progress?.Report(new ModInstallProgress("Extracting .7z (native 7-Zip)...", pct, 100, archiveName, 0, IsPercentage: true));
                long now = sw.ElapsedMilliseconds;
                if (now - lastLogMs >= 5000)
                {
                    lastLogMs = now;
                    logger.LogInformation("EbiFetch: native 7-Zip extracting '{ModId}' — {Pct}%", modId, pct);
                }
            },
            cancellationToken);

        logger.LogInformation(
            "EbiFetch: native 7-Zip extracted '{ModId}' in {Sec:F1}s; hashing {Count} file(s) in parallel...",
            modId, sw.Elapsed.TotalSeconds, plan.Files.Count);

        return await Task.Run(() => HashAndStageExtractedFiles(rawDir, plan, stagingDir, progress, cancellationToken), cancellationToken);
    }

    private List<(ModFileEntry Entry, string StagedPath)> HashAndStageExtractedFiles(
        string rawDir,
        NormalizedArchivePlan plan,
        string stagingDir,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        string rawRoot = Path.GetFullPath(rawDir) + Path.DirectorySeparatorChar;
        int totalFiles = plan.Files.Count;
        var results = new (ModFileEntry Entry, string StagedPath)[totalFiles];
        long totalBytes = 0;
        int completed = 0;
        long lastUiMs = -1000;
        var sw = Stopwatch.StartNew();

        progress?.Report(new ModInstallProgress("Hashing extracted files...", 0, totalFiles, string.Empty, 0));

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = cancellationToken
        };

        Parallel.For(0, totalFiles, parallelOpts, i =>
        {
            var planned = plan.Files[i];
            string rawRelative = planned.RawPath.Replace('\\', '/').TrimStart('/');
            string rawFullPath = Path.GetFullPath(Path.Combine(rawDir, rawRelative.Replace('/', Path.DirectorySeparatorChar)));
            if (!rawFullPath.StartsWith(rawRoot, StringComparison.Ordinal) || !File.Exists(rawFullPath))
            {
                throw new InvalidDataException($"Expected extracted entry '{planned.RawPath}' was not found in staging.");
            }

            string stagedPath = Path.Combine(stagingDir, planned.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);

            long fileBytes;
            string sha256;
            using (var fs = new FileStream(rawFullPath, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferBytes, FileOptions.SequentialScan))
            {
                fileBytes = fs.Length;
                long runningTotal = Interlocked.Add(ref totalBytes, fileBytes);
                if (runningTotal > ArchiveNormalizer.MaxUnpackedBytes)
                {
                    throw new InvalidDataException("Archive unpacked stream exceeded safety size limit.");
                }

                sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
            }

            File.Move(rawFullPath, stagedPath, overwrite: true);
            results[i] = (new ModFileEntry
            {
                RelativePath = planned.RelativePath,
                Sha256 = sha256,
                Size = fileBytes,
                Side = planned.Side
            }, stagedPath);

            int done = Interlocked.Increment(ref completed);
            long now = sw.ElapsedMilliseconds;
            if (done == totalFiles || now - Interlocked.Read(ref lastUiMs) >= 200)
            {
                Interlocked.Exchange(ref lastUiMs, now);
                progress?.Report(new ModInstallProgress(
                    "Hashing extracted files...", done, totalFiles, planned.RelativePath, Interlocked.Read(ref totalBytes)));
            }
        });

        return [.. results];
    }

    private List<(ModFileEntry Entry, string StagedPath)> ExtractZipParallelAndHash(
        string archivePath,
        NormalizedArchivePlan plan,
        string stagingDir,
        string modId,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        int totalFiles = plan.Files.Count;
        var results = new (ModFileEntry Entry, string StagedPath)[totalFiles];
        long totalWritten = 0;
        int completed = 0;
        long lastUiMs = -1000;
        long lastLogMs = 0;
        var sw = Stopwatch.StartNew();

        progress?.Report(new ModInstallProgress("Extracting & hashing .zip in parallel...", 0, totalFiles, string.Empty, 0));

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = cancellationToken
        };

        // Each worker holds its own ZipArchive handle and 256 KiB buffer for safe parallel decompression.
        Parallel.For(
            0,
            totalFiles,
            parallelOpts,
            () => (Zip: ZipFile.OpenRead(archivePath), Buffer: new byte[IoBufferBytes]),
            (i, _, local) =>
            {
                var planned = plan.Files[i];
                var zipEntry = local.Zip.GetEntry(planned.RawPath)
                               ?? throw new InvalidDataException($"Archive entry '{planned.RawPath}' not found.");

                string stagedPath = Path.Combine(stagingDir, planned.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long fileBytes = 0;

                using (var src = zipEntry.Open())
                using (var dst = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, IoBufferBytes, FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = src.Read(local.Buffer, 0, local.Buffer.Length)) > 0)
                    {
                        fileBytes += read;
                        if (Interlocked.Add(ref totalWritten, read) > ArchiveNormalizer.MaxUnpackedBytes)
                        {
                            throw new InvalidDataException("Archive unpacked stream exceeded safety size limit.");
                        }

                        hasher.AppendData(local.Buffer, 0, read);
                        dst.Write(local.Buffer, 0, read);
                    }
                }

                results[i] = (new ModFileEntry
                {
                    RelativePath = planned.RelativePath,
                    Sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset()),
                    Size = fileBytes,
                    Side = planned.Side
                }, stagedPath);

                int done = Interlocked.Increment(ref completed);
                long now = sw.ElapsedMilliseconds;
                if (done == totalFiles || now - Interlocked.Read(ref lastUiMs) >= 200)
                {
                    Interlocked.Exchange(ref lastUiMs, now);
                    progress?.Report(new ModInstallProgress(
                        "Extracting & hashing .zip in parallel...", done, totalFiles, planned.RelativePath, Interlocked.Read(ref totalWritten)));
                }

                if (now - Interlocked.Read(ref lastLogMs) >= 5000)
                {
                    Interlocked.Exchange(ref lastLogMs, now);
                    logger.LogInformation(
                        "EbiFetch: extracting '{ModId}' — {Done}/{Total} files ({Size:F1} MiB unpacked)",
                        modId, done, totalFiles, Interlocked.Read(ref totalWritten) / (1024.0 * 1024.0));
                }

                return local;
            },
            local => local.Zip.Dispose());

        return [.. results];
    }

    private List<(ModFileEntry Entry, string StagedPath)> ExtractAndHashStreaming(
        string archivePath,
        NormalizedArchivePlan plan,
        string stagingDir,
        string modId,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var results = new List<(ModFileEntry, string)>(plan.Files.Count);
        long totalWritten = 0;
        int completed = 0;
        int totalFiles = plan.Files.Count;
        var buffer = new byte[IoBufferBytes];
        var sw = Stopwatch.StartNew();
        long lastUiMs = -1000;
        long lastLogMs = 0;

        progress?.Report(new ModInstallProgress("Extracting & hashing archive...", 0, totalFiles, string.Empty, 0));

        ArchiveNormalizer.ForEachPlannedFile(archivePath, plan, (planned, stream) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string stagedPath = Path.Combine(stagingDir, planned.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long fileBytes = 0;

            using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, IoBufferBytes, FileOptions.SequentialScan))
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    fileBytes += read;
                    totalWritten += read;
                    if (totalWritten > ArchiveNormalizer.MaxUnpackedBytes)
                    {
                        throw new InvalidDataException("Archive unpacked stream exceeded safety size limit.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastUiMs >= 250)
                    {
                        lastUiMs = nowMs;
                        progress?.Report(new ModInstallProgress(
                            "Extracting & hashing archive...", completed, totalFiles, planned.RelativePath, totalWritten));
                    }
                }
            }

            string sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            var entry = new ModFileEntry
            {
                RelativePath = planned.RelativePath,
                Sha256 = sha256,
                Size = fileBytes,
                Side = planned.Side
            };
            results.Add((entry, stagedPath));
            completed++;

            long elapsedMs = sw.ElapsedMilliseconds;
            if (completed == totalFiles || elapsedMs - lastUiMs >= 250)
            {
                lastUiMs = elapsedMs;
                progress?.Report(new ModInstallProgress(
                    "Extracting & hashing archive...", completed, totalFiles, planned.RelativePath, totalWritten));
            }

            if (elapsedMs - lastLogMs >= 5000)
            {
                lastLogMs = elapsedMs;
                double pct = totalFiles > 0 ? completed * 100.0 / totalFiles : 0;
                logger.LogInformation(
                    "EbiFetch: extracting '{ModId}' — {Done}/{Total} files ({Pct:F0}%, {Size:F1} MiB unpacked)",
                    modId, completed, totalFiles, pct, totalWritten / (1024.0 * 1024.0));
            }
        });

        return results;
    }

    private static void EnsureNoOwnershipConflict(
        ManifestDocument snapshot,
        string incomingModId,
        IEnumerable<string> incomingPaths)
    {
        var incomingSet = new HashSet<string>(incomingPaths, StringComparer.OrdinalIgnoreCase);
        foreach (var (otherModId, otherMod) in snapshot.Mods)
        {
            if (otherModId.Equals(incomingModId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var file in otherMod.Files)
            {
                if (incomingSet.Contains(file.RelativePath))
                {
                    throw new InvalidOperationException(
                        $"File '{file.RelativePath}' is already managed by mod '{otherModId}' ({otherMod.Name}).");
                }
            }
        }
    }

    private void MoveIntoPlace(string stagedPath, string destPath)
    {
        try
        {
            File.Move(stagedPath, destPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Running server/game may hold a loaded DLL open on Windows: rename aside to pending-delete first.
            if (File.Exists(destPath))
            {
                StageAsideForPendingDelete(destPath);
            }

            File.Move(stagedPath, destPath, overwrite: true);
        }
    }

    /// <summary>
    /// Deletes a managed file immediately, or moves it into data/pending-delete if locked.
    /// Returns true if staged aside for next startup, false if deleted immediately (or already absent).
    /// </summary>
    private bool RemoveOrStageFile(string canonicalRelativePath)
    {
        string fullPath = paths.ResolveSafeFullPath(canonicalRelativePath);
        if (!File.Exists(fullPath))
        {
            PruneEmptyParents(Path.GetDirectoryName(fullPath));
            return false;
        }

        bool staged = false;
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StageAsideForPendingDelete(fullPath);
            staged = true;
        }

        PruneEmptyParents(Path.GetDirectoryName(fullPath));
        return staged;
    }

    private void StageAsideForPendingDelete(string fullPath)
    {
        Directory.CreateDirectory(paths.PendingDeleteRoot);
        string aside = Path.Combine(paths.PendingDeleteRoot, $"{Guid.NewGuid():N}_{Path.GetFileName(fullPath)}");
        File.Move(fullPath, aside, overwrite: true);
    }

    private void PruneEmptyParents(string? dirPath)
    {
        var protectedRoots = new HashSet<string>(
            [
                Path.GetFullPath(paths.GameRoot),
                Path.GetFullPath(Path.Combine(paths.GameRoot, paths.ActualServerDir)),
                Path.GetFullPath(Path.Combine(paths.GameRoot, paths.ActualServerDir, "user")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, paths.ActualServerDir, "user", "mods")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "BepInEx")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "BepInEx", "plugins")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "BepInEx", "config")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "BepInEx", "patchers")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "EscapeFromTarkov_Data")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "EscapeFromTarkov_Data", "Managed")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "EscapeFromTarkov_Data", "StreamingAssets")),
                Path.GetFullPath(Path.Combine(paths.GameRoot, "EscapeFromTarkov_Data", "Plugins"))
            ],
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        string? current = dirPath is null ? null : Path.GetFullPath(dirPath);
        while (!string.IsNullOrEmpty(current) && !protectedRoots.Contains(current))
        {
            if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
            {
                break;
            }

            try
            {
                Directory.Delete(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private void SweepDirectory(string dirPath, string label)
    {
        if (!Directory.Exists(dirPath))
        {
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(dirPath))
        {
            try
            {
                if (Directory.Exists(entry))
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("EbiFetch: could not sweep {Label} entry '{Entry}': {Message}", label, entry, ex.Message);
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup; SweepStartupDebris catches leftovers on next boot.
        }
    }
}
