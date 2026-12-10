using System.Diagnostics;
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
}

public sealed record ModInstallProgress(
    string Phase,
    int Completed,
    int Total,
    string CurrentFile,
    long BytesWritten);

public sealed record ModInstallResult(
    string ModId,
    ModEntry Entry,
    int AddedOrUpdatedCount,
    int RemovedOrphanCount,
    int DiscardedClutterCount,
    bool RestartRequired);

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
    ActivityLogService? activityLog = null)
{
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
            // Extract into staging and hash every file in one streaming pass on a background thread
            // so Blazor SignalR stays responsive and live progress updates reach the browser.
            var stagedFiles = await Task.Run(
                () => ExtractAndHashToStaging(archivePath, plan, stagingDir, request.ModId, progress, cancellationToken),
                cancellationToken);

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
                foreach (var (entry, stagedFullPath) in stagedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string destPath = paths.ResolveSafeFullPath(entry.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    MoveIntoPlace(stagedFullPath, destPath);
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
                    Files = [.. stagedFiles.Select(f => f.Entry).OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)]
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
                    "EbiFetch: installed/updated mod '{ModId}' ({Version}): {Files} file(s), {Orphans} orphan(s) removed, serverRestart={Restart}",
                    request.ModId, newModEntry.Version, newModEntry.Files.Count, orphans.Count, serverTouched);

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
                    newModEntry.Files.Count,
                    orphans.Count,
                    plan.DiscardedClutter.Count,
                    serverTouched);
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

    private List<(ModFileEntry Entry, string StagedPath)> ExtractAndHashToStaging(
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
        var buffer = new byte[81920];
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

            using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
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
