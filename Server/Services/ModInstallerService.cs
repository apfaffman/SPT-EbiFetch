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
    public bool? PinVersion { get; init; }
    public int? ForgeId { get; init; }
    public string? ForgeUrl { get; init; }
    public string Description { get; init; } = string.Empty;
    public string ConfigPolicy { get; init; } = ConfigPolicies.SeedIfMissing;
    public bool PreserveExistingConfigs { get; init; }
    public bool IgnoreUntrackedFiles { get; init; }
    public IReadOnlyList<string> ReplaceConflictingModIds { get; init; } = [];
}

public sealed class ArchiveUntrackedFilesException : InvalidOperationException
{
    public IReadOnlyList<string> UntrackedFiles { get; }
    public int InstallableFileCount { get; }

    public ArchiveUntrackedFilesException(IReadOnlyList<string> untrackedFiles, int installableFileCount)
        : base(FormatMessage(untrackedFiles, installableFileCount))
    {
        UntrackedFiles = untrackedFiles;
        InstallableFileCount = installableFileCount;
    }

    private static string FormatMessage(IReadOnlyList<string> untrackedFiles, int installableFileCount)
    {
        string preview = string.Join(", ", untrackedFiles.Take(3));
        if (untrackedFiles.Count > 3)
        {
            preview += $" (+{untrackedFiles.Count - 3} more)";
        }

        return $"Archive contains {untrackedFiles.Count} file(s) outside tracked roots ({preview}) alongside {installableFileCount} installable file(s).";
    }
}

public sealed record ModOwnershipConflict(
    string ModId,
    string ModName,
    int OverlappingFileCount,
    int TotalOwnedFileCount,
    string SampleFile);

public sealed class ModOwnershipConflictException : InvalidOperationException
{
    public IReadOnlyList<ModOwnershipConflict> Conflicts { get; }

    public ModOwnershipConflictException(IReadOnlyList<ModOwnershipConflict> conflicts)
        : base(FormatMessage(conflicts))
    {
        Conflicts = conflicts;
    }

    private static string FormatMessage(IReadOnlyList<ModOwnershipConflict> conflicts)
    {
        if (conflicts.Count == 1)
        {
            var c = conflicts[0];
            return $"File '{c.SampleFile}' ({c.OverlappingFileCount} of {c.TotalOwnedFileCount} tracked file(s)) is already managed by mod '{c.ModId}' ({c.ModName}).";
        }

        string list = string.Join(", ", conflicts.Select(c => $"'{c.ModId}' ({c.ModName}: {c.OverlappingFileCount}/{c.TotalOwnedFileCount} files)"));
        return $"Incoming archive conflicts with {conflicts.Count} existing mod(s): {list}.";
    }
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
    int PreservedConfigCount = 0,
    IReadOnlyList<string>? ReplacedModIds = null);

public sealed record ModDeleteResult(
    string ModId,
    int DeletedCount,
    int StagedForRestartCount,
    bool RestartRequired);

public sealed record LegacyFileCleanupResult(
    bool Removed,
    bool StagedForRestart);

public sealed record BulkModDeleteResult(
    IReadOnlyList<string> DeletedModIds,
    int DeletedFileCount,
    int StagedForRestartCount,
    bool RestartRequired);

public sealed record BulkModUnmanageResult(
    IReadOnlyList<string> UnmanagedModIds,
    int UntrackedFileCount);

public sealed record ModAttributeUpdateRequest
{
    public required string ModId { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public int? ForgeId { get; init; }
    public string? ForgeUrl { get; init; }
    public string Description { get; init; } = string.Empty;
    public IReadOnlyList<string> AddPaths { get; init; } = [];
    public IReadOnlyList<string> RemovePaths { get; init; } = [];
}

public sealed record ModAttributeUpdateResult(
    string ModId,
    ModEntry Entry,
    int AddedPathCount,
    int RemovedPathCount);

public sealed record DiskPathSuggestion(
    string RelativePath,
    bool IsDirectory,
    string Side);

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

    public string? StartupCleanupNotice { get; private set; }

    public void SweepStartupDebris()
    {
        SweepDirectory(paths.StagingRoot, "staging");
        SweepDirectory(paths.PendingDeleteRoot, "pending-delete");
    }

    /// <summary>
    /// Returns true if a leftover top-level SharpCompress.dll from EbiFetch 2.0.x is still present
    /// in the mod folder, where SPT's Blazor assembly discovery can collide with other mods.
    /// </summary>
    public bool HasLegacyTopLevelSharpCompress() =>
        File.Exists(Path.Combine(paths.ModFolder, "SharpCompress.dll"));

    /// <summary>
    /// Removes a leftover top-level SharpCompress.dll (or stages it aside if locked by the running process)
    /// once the private ebi-lib/SharpCompress.dll copy is confirmed present.
    /// </summary>
    public async Task<LegacyFileCleanupResult> RemoveLegacyTopLevelSharpCompressAsync(
        CancellationToken cancellationToken = default)
    {
        string legacyFull = Path.Combine(paths.ModFolder, "SharpCompress.dll");
        if (!File.Exists(legacyFull))
        {
            return new LegacyFileCleanupResult(Removed: false, StagedForRestart: false);
        }

        string privateCopy = Path.Combine(paths.ModFolder, "ebi-lib", "SharpCompress.dll");
        if (!File.Exists(privateCopy))
        {
            throw new InvalidOperationException(
                "Cannot remove top-level SharpCompress.dll because ebi-lib/SharpCompress.dll is missing.");
        }

        await _opGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(legacyFull))
            {
                return new LegacyFileCleanupResult(Removed: false, StagedForRestart: false);
            }

            string legacyRel = paths.ModFolderCanonicalRelative.TrimEnd('/') + "/SharpCompress.dll";
            bool staged = RemoveOrStageFile(legacyRel);
            manifestStore.MarkRestartRequired();
            activityLog?.Record(
                ActivityActions.Config,
                ForgeClient.EbiFetchForgeModId.ToString(),
                "EbiFetch",
                "Removed legacy top-level SharpCompress.dll",
                staged
                    ? "Staged for deletion on next server restart (file was locked by running process)"
                    : "Deleted from EbiFetch mod folder (restart server to clear loaded assembly)");
            logger.LogInformation(
                "EbiFetch: removed legacy top-level SharpCompress.dll (stagedForRestart={Staged}). Restart server to complete cleanup.",
                staged);
            return new LegacyFileCleanupResult(Removed: true, StagedForRestart: staged);
        }
        finally
        {
            _opGate.Release();
        }
    }

    /// <summary>
    /// Automatically removes a leftover 2.0.x top-level SharpCompress.dll during server startup
    /// so admins do not have to approve cleanup manually. Never throws on startup failure.
    /// </summary>
    public async Task<LegacyFileCleanupResult> CleanupLegacyTopLevelSharpCompressOnStartupAsync(
        CancellationToken cancellationToken = default)
    {
        StartupCleanupNotice = null;
        if (!HasLegacyTopLevelSharpCompress())
        {
            return new LegacyFileCleanupResult(Removed: false, StagedForRestart: false);
        }

        try
        {
            var res = await RemoveLegacyTopLevelSharpCompressAsync(cancellationToken);
            if (res.Removed)
            {
                StartupCleanupNotice = res.StagedForRestart
                    ? "EbiFetch automatically staged a leftover 2.0.x top-level SharpCompress.dll for deletion. Restart the SPT server to finish cleanup."
                    : "EbiFetch automatically removed a leftover 2.0.x top-level SharpCompress.dll to prevent Blazor mod conflicts. Restart the SPT server to finish cleanup.";
            }

            return res;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                "EbiFetch: detected legacy top-level SharpCompress.dll in '{ModFolder}' but could not remove it automatically: {Message}",
                paths.ModFolder, ex.Message);
            StartupCleanupNotice =
                $"Detected leftover top-level SharpCompress.dll in user/mods/EbiFetch/, but automatic removal failed ({ex.Message}). Delete it manually and restart the server.";
            return new LegacyFileCleanupResult(Removed: false, StagedForRestart: false);
        }
    }

    /// <summary>
    /// Scans all tracked files in manifest.json and returns any relative paths that no longer exist on server disk,
    /// grouped by modId. Uses lightweight File.Exists checks without hashing.
    /// </summary>
    public Dictionary<string, HashSet<string>> FindMissingFilesOnDisk(ManifestDocument manifest)
    {
        var missing = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (modId, mod) in manifest.Mods)
        {
            HashSet<string>? modMissing = null;
            foreach (var file in mod.Files)
            {
                string fullPath;
                try
                {
                    fullPath = paths.ResolveSafeFullPath(file.RelativePath);
                }
                catch
                {
                    modMissing ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    modMissing.Add(file.RelativePath);
                    continue;
                }

                if (!File.Exists(fullPath))
                {
                    modMissing ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    modMissing.Add(file.RelativePath);
                }
            }

            if (modMissing is { Count: > 0 })
            {
                missing[modId] = modMissing;
            }
        }

        return missing;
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
            string? refusal = ArchiveNormalizer.BuildPlan(
                entries,
                p => paths.IsProtectedSelfPath(p) || ProtectedEditablePaths.Contains(p),
                request.IgnoreUntrackedFiles,
                out var built,
                out var untrackedFiles,
                out int installableCount);
            if (refusal is not null || built is null)
            {
                if (!request.IgnoreUntrackedFiles && untrackedFiles.Count > 0 && installableCount > 0)
                {
                    throw new ArchiveUntrackedFilesException(untrackedFiles, installableCount);
                }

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
                var replaceSet = new HashSet<string>(
                    request.ReplaceConflictingModIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()),
                    StringComparer.OrdinalIgnoreCase);

                EnsureNoOwnershipConflict(snapshot, request.ModId, stagedFiles.Select(f => f.Entry.RelativePath), replaceSet);

                snapshot.Mods.TryGetValue(request.ModId, out var existing);
                var replacedMods = snapshot.Mods
                    .Where(kv => !kv.Key.Equals(request.ModId, StringComparison.OrdinalIgnoreCase) && replaceSet.Contains(kv.Key))
                    .ToList();

                var newPaths = new HashSet<string>(
                    stagedFiles.Select(f => f.Entry.RelativePath),
                    StringComparer.OrdinalIgnoreCase);

                var orphanCandidates = new Dictionary<string, ModFileEntry>(StringComparer.OrdinalIgnoreCase);
                if (existing is not null)
                {
                    foreach (var f in existing.Files)
                    {
                        if (!newPaths.Contains(f.RelativePath))
                        {
                            orphanCandidates.TryAdd(f.RelativePath, f);
                        }
                    }
                }
                foreach (var (_, replacedMod) in replacedMods)
                {
                    foreach (var f in replacedMod.Files)
                    {
                        if (!newPaths.Contains(f.RelativePath))
                        {
                            orphanCandidates.TryAdd(f.RelativePath, f);
                        }
                    }
                }
                var orphans = orphanCandidates.Values.ToList();

                bool serverTouched = stagedFiles.Any(f => f.Entry.Side == FileSides.Server) ||
                                     orphans.Any(f => f.Side == FileSides.Server);

                // Final check before touching any live SPT directory: once we start moving staged files
                // into place, commit atomically to manifest.json without mid-move cancellation.
                cancellationToken.ThrowIfCancellationRequested();

                // 1. Place new / updated files from staging into live SPT directories.
                int placed = 0;
                int preservedConfigs = 0;
                var finalFiles = new List<ModFileEntry>(stagedFiles.Count);
                foreach (var (entry, stagedFullPath) in stagedFiles)
                {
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
                var excludedForOrphans = new HashSet<string>(replaceSet, StringComparer.OrdinalIgnoreCase) { request.ModId };
                foreach (var orphan in orphans)
                {
                    if (IsPathOwnedByOtherMod(snapshot, excludedForOrphans, orphan.RelativePath))
                    {
                        continue;
                    }

                    RemoveOrStageFile(orphan.RelativePath);
                }

                var newModEntry = new ModEntry
                {
                    Name = request.Name.Trim(),
                    Tier = request.Tier,
                    SyncToHeadless = request.Tier == ModTiers.Enforced && request.SyncToHeadless,
                    Version = request.Version.Trim(),
                    PinVersion = request.PinVersion ?? existing?.PinVersion ?? false,
                    ForgeId = request.ForgeId,
                    ForgeUrl = string.IsNullOrWhiteSpace(request.ForgeUrl) ? null : request.ForgeUrl.Trim(),
                    Description = request.Description.Trim(),
                    ConfigPolicy = request.ConfigPolicy,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Files = [.. finalFiles.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)]
                };

                // 3. Commit unified mod entry atomically to manifest.json (uninterruptible after disk moves).
                var replacedIds = replacedMods.Select(kv => kv.Key).ToList();
                await manifestStore.UpdateAsync(doc =>
                {
                    foreach (string oldId in replacedIds)
                    {
                        doc.Mods.Remove(oldId);
                    }
                    doc.Mods[request.ModId] = newModEntry;
                    SyncCoOwnedLicenseEntries(doc, request.ModId, newModEntry.Files);
                    return doc;
                }, CancellationToken.None);

                if (serverTouched)
                {
                    manifestStore.MarkRestartRequired();
                }

                logger.LogInformation(
                    "EbiFetch: installed/updated mod '{ModId}' ({Version}): {Files} file(s), {Orphans} orphan(s) removed, {Preserved} config(s) preserved, replaced=[{Replaced}], serverRestart={Restart}",
                    request.ModId, newModEntry.Version, newModEntry.Files.Count, orphans.Count, preservedConfigs, string.Join(",", replacedIds), serverTouched);

                bool isUpdate = existing is not null;
                string summary = isUpdate
                    ? $"Updated {newModEntry.Name}: {existing!.Version} → {newModEntry.Version}"
                    : replacedIds.Count > 0
                        ? $"Installed {newModEntry.Name} ({newModEntry.Version}), replacing {string.Join(", ", replacedIds)}"
                        : $"Installed {newModEntry.Name} ({newModEntry.Version})";
                var detailParts = new List<string>
                {
                    $"{newModEntry.Files.Count} file(s)",
                    $"tier: {newModEntry.Tier}"
                };
                if (replacedIds.Count > 0) detailParts.Add($"replaced: {string.Join(", ", replacedIds)}");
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
                    preservedConfigs,
                    replacedIds.Count > 0 ? replacedIds : null);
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

            var deletingSelf = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
            foreach (var file in mod.Files)
            {
                if (IsPathOwnedByOtherMod(snapshot, deletingSelf, file.RelativePath))
                {
                    continue;
                }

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
            }, CancellationToken.None);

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
    /// Deletes multiple managed mods' files from server disk and removes them in a single atomic manifest commit.
    /// </summary>
    public async Task<BulkModDeleteResult> DeleteModsAsync(
        IReadOnlyList<string> modIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modIds);

        await _opGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = manifestStore.GetSnapshot();
            var targets = new List<(string Id, ModEntry Mod)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawId in modIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string trimmed = rawId.Trim();
                if (!seen.Add(trimmed)) continue;
                if (snapshot.Mods.TryGetValue(trimmed, out var mod))
                {
                    targets.Add((trimmed, mod));
                }
            }

            if (targets.Count == 0)
            {
                return new BulkModDeleteResult([], 0, 0, false);
            }

            int deleted = 0;
            int staged = 0;
            bool serverTouched = false;

            var deletedSet = new HashSet<string>(targets.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
            var handledPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, mod) in targets)
            {
                foreach (var file in mod.Files)
                {
                    if (!handledPaths.Add(file.RelativePath))
                    {
                        continue;
                    }
                    if (IsPathOwnedByOtherMod(snapshot, deletedSet, file.RelativePath))
                    {
                        continue;
                    }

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
            }

            var deletedIds = targets.Select(t => t.Id).ToList();
            await manifestStore.UpdateAsync(doc =>
            {
                foreach (string id in deletedIds)
                {
                    doc.Mods.Remove(id);
                }
                return doc;
            }, CancellationToken.None);

            if (serverTouched)
            {
                manifestStore.MarkRestartRequired();
            }

            logger.LogInformation(
                "EbiFetch: bulk-deleted {Count} mod(s) [{Mods}] ({Deleted} deleted, {Staged} staged for restart, serverRestart={Restart})",
                deletedIds.Count, string.Join(", ", deletedIds), deleted, staged, serverTouched);

            var details = new List<string> { $"{deleted} file(s) deleted" };
            if (staged > 0) details.Add($"{staged} staged for restart");
            if (serverTouched) details.Add("server restart required");
            if (targets.Count == 1)
            {
                var (id, mod) = targets[0];
                activityLog?.Record(
                    ActivityActions.Delete,
                    id,
                    mod.Name,
                    $"Deleted {mod.Name} ({mod.Version})",
                    string.Join(" · ", details));
            }
            else
            {
                details.Add(string.Join(", ", targets.Select(t => t.Mod.Name)));
                activityLog?.Record(
                    ActivityActions.Delete,
                    null,
                    null,
                    $"Deleted {targets.Count} mod(s)",
                    string.Join(" · ", details));
            }

            return new BulkModDeleteResult(deletedIds, deleted, staged, serverTouched);
        }
        finally
        {
            _opGate.Release();
        }
    }

    public Task<BulkModUnmanageResult> UnmanageModAsync(string modId, CancellationToken cancellationToken = default) =>
        UnmanageModsAsync([modId], cancellationToken);

    /// <summary>
    /// Removes one or more mods from manifest.json without deleting any files on server disk.
    /// Synced clients that previously installed client files from these mods will prune them on next sync.
    /// </summary>
    public async Task<BulkModUnmanageResult> UnmanageModsAsync(
        IReadOnlyList<string> modIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modIds);

        await _opGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = manifestStore.GetSnapshot();
            var targets = new List<(string Id, ModEntry Mod)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawId in modIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string trimmed = rawId.Trim();
                if (!seen.Add(trimmed)) continue;
                if (snapshot.Mods.TryGetValue(trimmed, out var mod))
                {
                    targets.Add((trimmed, mod));
                }
            }

            if (targets.Count == 0)
            {
                return new BulkModUnmanageResult([], 0);
            }

            var unmanagedIds = targets.Select(t => t.Id).ToList();
            int untrackedFiles = targets.Sum(t => t.Mod.Files.Count);

            await manifestStore.UpdateAsync(doc =>
            {
                foreach (string id in unmanagedIds)
                {
                    doc.Mods.Remove(id);
                }
                return doc;
            }, CancellationToken.None);

            logger.LogInformation(
                "EbiFetch: unmanaged {Count} mod(s) [{Mods}] ({Files} file(s) kept on server disk)",
                unmanagedIds.Count, string.Join(", ", unmanagedIds), untrackedFiles);

            if (targets.Count == 1)
            {
                var (id, mod) = targets[0];
                activityLog?.Record(
                    ActivityActions.Config,
                    id,
                    mod.Name,
                    $"Unmanaged {mod.Name} ({mod.Version})",
                    $"{mod.Files.Count} file(s) left on server disk");
            }
            else
            {
                activityLog?.Record(
                    ActivityActions.Config,
                    null,
                    null,
                    $"Unmanaged {targets.Count} mod(s)",
                    $"{untrackedFiles} file(s) left on server disk · {string.Join(", ", targets.Select(t => t.Mod.Name))}");
            }

            return new BulkModUnmanageResult(unmanagedIds, untrackedFiles);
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

    private static readonly HashSet<string> ProtectedEditablePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx/plugins/EbiFetch.dll",
        "BepInEx/config/BepInEx.cfg",
        "BepInEx/config/ebifetch-prefs.json",
        "BepInEx/config/.ebifetch-ledger.json",
        "BepInEx/config/com.pfaffo.ebifetch.cfg",
        "BepInEx/config/PFAFFO.EbiFetch.cfg"
    };

    /// <summary>
    /// Validates a user-supplied file or folder path against tracked SPT/BepInEx roots and expands
    /// directories into trackable non-clutter files existing on server disk.
    /// </summary>
    public IReadOnlyList<(string RelativePath, string Side)> ExpandDiskPath(string rawPath)
    {
        if (!ArchiveNormalizer.TryCleanArchivePath(rawPath, out string cleaned) || string.IsNullOrEmpty(cleaned))
        {
            throw new InvalidOperationException($"Path '{rawPath}' is invalid or unsafe.");
        }

        if (!ArchiveNormalizer.TryNormalizeTrackedPath(cleaned, out string canonical, out string side))
        {
            throw new InvalidOperationException(
                $"Path '{rawPath}' must be inside a tracked root (SPT_Runtime/user/mods, BepInEx/plugins, BepInEx/patchers, BepInEx/config, or EscapeFromTarkov_Data).");
        }

        if (paths.IsProtectedSelfPath(canonical) || ProtectedEditablePaths.Contains(canonical))
        {
            throw new InvalidOperationException($"Refusing to track protected EbiFetch/core path '{canonical}'.");
        }

        string fullPath = paths.ResolveSafeFullPath(canonical);
        if (File.Exists(fullPath))
        {
            var fi = new FileInfo(fullPath);
            if (fi.LinkTarget is not null)
            {
                throw new InvalidOperationException($"Refusing symbolic link '{canonical}'.");
            }

            return [(canonical, side)];
        }

        if (Directory.Exists(fullPath))
        {
            var di = new DirectoryInfo(fullPath);
            if (di.LinkTarget is not null)
            {
                throw new InvalidOperationException($"Refusing symbolic link directory '{canonical}'.");
            }

            var results = new List<(string RelativePath, string Side)>();
            foreach (string childFull in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
            {
                var childInfo = new FileInfo(childFull);
                if (childInfo.LinkTarget is not null)
                {
                    continue;
                }

                string relFromDir = Path.GetRelativePath(fullPath, childFull).Replace('\\', '/').TrimStart('/');
                string childCanonical = $"{canonical.TrimEnd('/')}/{relFromDir}";
                if (ArchiveNormalizer.IsClutterPath(childCanonical) ||
                    paths.IsProtectedSelfPath(childCanonical) ||
                    ProtectedEditablePaths.Contains(childCanonical))
                {
                    continue;
                }

                results.Add((childCanonical, side));
            }

            if (results.Count == 0)
            {
                throw new InvalidOperationException($"Directory '{canonical}' contains no trackable files.");
            }

            results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
            return results;
        }

        throw new FileNotFoundException($"Path '{canonical}' does not exist on server disk.", fullPath);
    }

    /// <summary>
    /// Lists existing untracked files and folders on server disk under tracked roots so the Edit Mod
    /// autocomplete can suggest valid paths without typos. Excludes protected EbiFetch/SPT core files,
    /// clutter, and files already owned by any managed mod.
    /// </summary>
    public IReadOnlyList<DiskPathSuggestion> ListAvailableDiskPaths(string modId)
    {
        var snapshot = manifestStore.GetSnapshot();
        var ownedByAny = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedByOthers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (id, mod) in snapshot.Mods)
        {
            bool isOther = !string.Equals(id, modId, StringComparison.OrdinalIgnoreCase);
            foreach (var f in mod.Files)
            {
                ownedByAny.Add(f.RelativePath);
                if (isOther)
                {
                    ownedByOthers.Add(f.RelativePath);
                }
            }
        }

        var suggestions = new List<DiskPathSuggestion>();
        var buckets = new (string DiskRel, string CanonicalPrefix, string Side, int MaxDepth)[]
        {
            ($"{paths.ActualServerDir}/user/mods", $"{ServerPathService.CanonicalServerDir}/user/mods", FileSides.Server, 6),
            ("BepInEx/plugins", "BepInEx/plugins", FileSides.Client, 6),
            ("BepInEx/patchers", "BepInEx/patchers", FileSides.Client, 6),
            ("BepInEx/config", "BepInEx/config", FileSides.Client, 6),
            ("EscapeFromTarkov_Data", "EscapeFromTarkov_Data", FileSides.Client, 6)
        };

        foreach (var (diskRel, canonicalPrefix, side, maxDepth) in buckets)
        {
            string rootFull = Path.Combine(paths.GameRoot, diskRel.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(rootFull))
            {
                continue;
            }

            var dirsWithUntracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirsWithOtherOwner = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fileSuggestions = new List<DiskPathSuggestion>();

            ScanAvailableBucket(
                rootFull,
                rootFull,
                canonicalPrefix,
                side,
                depth: 0,
                maxDepth: maxDepth,
                ownedByAny: ownedByAny,
                ownedByOthers: ownedByOthers,
                dirsWithUntracked: dirsWithUntracked,
                dirsWithOtherOwner: dirsWithOtherOwner,
                fileSuggestions: fileSuggestions);

            foreach (string dirPath in dirsWithUntracked.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (!dirsWithOtherOwner.Contains(dirPath))
                {
                    suggestions.Add(new DiskPathSuggestion(dirPath, IsDirectory: true, side));
                }
            }

            suggestions.AddRange(fileSuggestions.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase));
        }

        return suggestions
            .OrderByDescending(s => s.IsDirectory)
            .ThenBy(s => s.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ScanAvailableBucket(
        string bucketRootFull,
        string currentDirFull,
        string canonicalPrefix,
        string side,
        int depth,
        int maxDepth,
        HashSet<string> ownedByAny,
        HashSet<string> ownedByOthers,
        HashSet<string> dirsWithUntracked,
        HashSet<string> dirsWithOtherOwner,
        List<DiskPathSuggestion> fileSuggestions)
    {
        if (depth > maxDepth || fileSuggestions.Count >= 4000)
        {
            return;
        }

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(currentDirFull); }
        catch { return; }

        foreach (string fileFull in files)
        {
            var fi = new FileInfo(fileFull);
            if (fi.LinkTarget is not null) continue;

            string relFromBucket = Path.GetRelativePath(bucketRootFull, fileFull).Replace('\\', '/').TrimStart('/');
            string canonical = $"{canonicalPrefix}/{relFromBucket}";

            if (ArchiveNormalizer.IsClutterPath(canonical) ||
                paths.IsProtectedSelfPath(canonical) ||
                ProtectedEditablePaths.Contains(canonical) ||
                canonical.StartsWith("BepInEx/plugins/spt/", StringComparison.OrdinalIgnoreCase) ||
                canonical.StartsWith("BepInEx/plugins/sptushonka/", StringComparison.OrdinalIgnoreCase) ||
                canonical.Equals("BepInEx/patchers/spt-prepatch.dll", StringComparison.OrdinalIgnoreCase) ||
                canonical.Equals("BepInEx/patchers/sptushonka-prepatch.dll", StringComparison.OrdinalIgnoreCase) ||
                canonical.StartsWith("BepInEx/config/.ebifetch-backups/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ownedByOthers.Contains(canonical))
            {
                MarkAncestorDirs(canonicalPrefix, relFromBucket, dirsWithOtherOwner);
                continue;
            }

            if (!ownedByAny.Contains(canonical))
            {
                fileSuggestions.Add(new DiskPathSuggestion(canonical, IsDirectory: false, side));
                MarkAncestorDirs(canonicalPrefix, relFromBucket, dirsWithUntracked);
            }
        }

        if (depth >= maxDepth)
        {
            return;
        }

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(currentDirFull); }
        catch { return; }

        foreach (string subDir in subDirs)
        {
            var di = new DirectoryInfo(subDir);
            if (di.LinkTarget is not null) continue;

            string relFromBucket = Path.GetRelativePath(bucketRootFull, subDir).Replace('\\', '/').TrimStart('/');
            string canonicalDir = $"{canonicalPrefix}/{relFromBucket}";

            if (paths.IsProtectedSelfPath(canonicalDir) ||
                canonicalDir.Equals("BepInEx/plugins/spt", StringComparison.OrdinalIgnoreCase) ||
                canonicalDir.Equals("BepInEx/plugins/sptushonka", StringComparison.OrdinalIgnoreCase) ||
                canonicalDir.Equals("BepInEx/config/.ebifetch-backups", StringComparison.OrdinalIgnoreCase) ||
                di.Name.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase) ||
                di.Name.StartsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ScanAvailableBucket(
                bucketRootFull,
                subDir,
                canonicalPrefix,
                side,
                depth + 1,
                maxDepth,
                ownedByAny,
                ownedByOthers,
                dirsWithUntracked,
                dirsWithOtherOwner,
                fileSuggestions);
        }
    }

    private static void MarkAncestorDirs(string canonicalPrefix, string relFromBucket, HashSet<string> targetSet)
    {
        int slash = relFromBucket.LastIndexOf('/');
        while (slash > 0)
        {
            string parentRel = relFromBucket[..slash];
            targetSet.Add($"{canonicalPrefix}/{parentRel}");
            slash = parentRel.LastIndexOf('/');
        }
    }

    /// <summary>
    /// Updates a managed mod's metadata (name, version, Forge link, description) and tracked file list
    /// without deleting untracked files from disk. Newly added paths are validated and hashed from disk.
    /// </summary>
    public async Task<ModAttributeUpdateResult> UpdateModAttributesAsync(
        ModAttributeUpdateRequest request,
        CancellationToken cancellationToken = default,
        IProgress<ModInstallProgress>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(request.ModId))
        {
            throw new ArgumentException("ModId is required.", nameof(request));
        }

        string nextName = (request.Name ?? string.Empty).Trim();
        if (nextName.Length == 0)
        {
            throw new ArgumentException("Mod name cannot be empty.", nameof(request));
        }

        string nextVersion = (request.Version ?? string.Empty).Trim();
        if (nextVersion.Length == 0)
        {
            throw new ArgumentException("Version cannot be empty.", nameof(request));
        }

        string nextDescription = (request.Description ?? string.Empty).Trim();
        string? nextForgeUrl = string.IsNullOrWhiteSpace(request.ForgeUrl) ? null : request.ForgeUrl.Trim();
        int? nextForgeId = request.ForgeId is > 0 ? request.ForgeId : null;

        var snapshot = manifestStore.GetSnapshot();
        if (!snapshot.Mods.TryGetValue(request.ModId, out var existing))
        {
            throw new KeyNotFoundException($"Mod '{request.ModId}' is not in manifest.");
        }

        var ownedByOthers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (otherId, otherMod) in snapshot.Mods)
        {
            if (string.Equals(otherId, request.ModId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var f in otherMod.Files)
            {
                ownedByOthers[f.RelativePath] = otherMod.Name;
            }
        }

        var removeSet = new HashSet<string>(
            request.RemovePaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Replace('\\', '/').TrimStart('/')),
            StringComparer.OrdinalIgnoreCase);

        var remainingFiles = existing.Files
            .Where(f => !removeSet.Contains(f.RelativePath))
            .ToList();
        int removedCount = existing.Files.Count - remainingFiles.Count;

        var remainingSet = new HashSet<string>(
            remainingFiles.Select(f => f.RelativePath),
            StringComparer.OrdinalIgnoreCase);

        var toHash = new List<(string RelativePath, string Side, string FullPath)>();
        var seenAdd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawAdd in request.AddPaths)
        {
            if (string.IsNullOrWhiteSpace(rawAdd))
            {
                continue;
            }

            foreach (var (canonical, side) in ExpandDiskPath(rawAdd))
            {
                if (ownedByOthers.TryGetValue(canonical, out string? ownerName))
                {
                    throw new InvalidOperationException(
                        $"Path '{canonical}' is already tracked by another mod ('{ownerName}').");
                }

                if (remainingSet.Contains(canonical) || !seenAdd.Add(canonical))
                {
                    continue;
                }

                toHash.Add((canonical, side, paths.ResolveSafeFullPath(canonical)));
            }
        }

        if (remainingFiles.Count + toHash.Count == 0)
        {
            throw new InvalidOperationException(
                "A mod must track at least one file. Use the Delete button to remove a mod.");
        }

        var addedEntries = new ModFileEntry[toHash.Count];
        if (toHash.Count > 0)
        {
            int doneCount = 0;
            await Task.Run(() =>
            {
                var opts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                    CancellationToken = cancellationToken
                };
                Parallel.For(0, toHash.Count, opts, i =>
                {
                    var (rel, side, full) = toHash[i];
                    var fi = new FileInfo(full);
                    addedEntries[i] = new ModFileEntry
                    {
                        RelativePath = rel,
                        Sha256 = ComputeDiskFileSha256(full),
                        Size = fi.Length,
                        Side = side
                    };
                    int done = Interlocked.Increment(ref doneCount);
                    progress?.Report(new ModInstallProgress("Hashing added paths...", done, toHash.Count, rel, fi.Length));
                });
            }, cancellationToken);
        }

        var finalFiles = remainingFiles
            .Concat(addedEntries)
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        await _opGate.WaitAsync(cancellationToken);
        try
        {
            ModEntry? savedEntry = null;
            List<string> changes = [];

            await manifestStore.UpdateAsync(doc =>
            {
                if (!doc.Mods.TryGetValue(request.ModId, out var current))
                {
                    throw new KeyNotFoundException($"Mod '{request.ModId}' is not in manifest.");
                }

                if (!string.Equals(current.Name, nextName, StringComparison.Ordinal))
                    changes.Add($"name '{current.Name}' → '{nextName}'");
                if (!string.Equals(current.Version, nextVersion, StringComparison.Ordinal))
                    changes.Add($"version {current.Version} → {nextVersion}");
                if (current.ForgeId != nextForgeId || !string.Equals(current.ForgeUrl, nextForgeUrl, StringComparison.OrdinalIgnoreCase))
                    changes.Add(nextForgeUrl is null && nextForgeId is null ? "Forge link cleared" : "Forge link updated");
                if (!string.Equals(current.Description, nextDescription, StringComparison.Ordinal))
                    changes.Add("description updated");
                if (addedEntries.Length > 0)
                    changes.Add($"+{addedEntries.Length} path(s)");
                if (removedCount > 0)
                    changes.Add($"-{removedCount} path(s)");

                bool bumpUpdatedAt = addedEntries.Length > 0 || removedCount > 0 ||
                                     !string.Equals(current.Version, nextVersion, StringComparison.Ordinal);

                savedEntry = current with
                {
                    Name = nextName,
                    Version = nextVersion,
                    ForgeId = nextForgeId,
                    ForgeUrl = nextForgeUrl,
                    Description = nextDescription,
                    Files = finalFiles,
                    UpdatedAt = bumpUpdatedAt ? DateTimeOffset.UtcNow : current.UpdatedAt
                };

                doc.Mods[request.ModId] = savedEntry;
                return doc;
            }, cancellationToken);

            if (changes.Count > 0)
            {
                activityLog?.Record(
                    ActivityActions.Config,
                    request.ModId,
                    nextName,
                    $"Edited mod attributes ({string.Join(", ", changes)})");
            }

            logger.LogInformation(
                "EbiFetch: updated attributes for '{ModId}' ({Added} added, {Removed} untracked).",
                request.ModId, addedEntries.Length, removedCount);

            return new ModAttributeUpdateResult(request.ModId, savedEntry!, addedEntries.Length, removedCount);
        }
        finally
        {
            _opGate.Release();
        }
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
                PinVersion = request.PinVersion ?? false,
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

    private static bool IsCoOwnableLicensePath(string relativePath)
    {
        int slash = relativePath.LastIndexOf('/');
        string fileName = slash >= 0 ? relativePath[(slash + 1)..] : relativePath;
        return fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathOwnedByOtherMod(
        ManifestDocument snapshot,
        IReadOnlySet<string> excludedModIds,
        string relativePath)
    {
        foreach (var (otherModId, otherMod) in snapshot.Mods)
        {
            if (excludedModIds.Contains(otherModId))
            {
                continue;
            }

            foreach (var file in otherMod.Files)
            {
                if (file.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void SyncCoOwnedLicenseEntries(
        ManifestDocument doc,
        string incomingModId,
        IReadOnlyList<ModFileEntry> incomingFiles)
    {
        Dictionary<string, ModFileEntry>? licenseByPath = null;
        foreach (var file in incomingFiles)
        {
            if (IsCoOwnableLicensePath(file.RelativePath))
            {
                licenseByPath ??= new Dictionary<string, ModFileEntry>(StringComparer.OrdinalIgnoreCase);
                licenseByPath[file.RelativePath] = file;
            }
        }

        if (licenseByPath is null)
        {
            return;
        }

        foreach (var modId in doc.Mods.Keys.ToList())
        {
            if (modId.Equals(incomingModId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var other = doc.Mods[modId];
            bool changed = false;
            var updatedFiles = new List<ModFileEntry>(other.Files.Count);
            foreach (var f in other.Files)
            {
                if (licenseByPath.TryGetValue(f.RelativePath, out var diskEntry) &&
                    (!string.Equals(f.Sha256, diskEntry.Sha256, StringComparison.OrdinalIgnoreCase) || f.Size != diskEntry.Size))
                {
                    updatedFiles.Add(f with { Sha256 = diskEntry.Sha256, Size = diskEntry.Size });
                    changed = true;
                }
                else
                {
                    updatedFiles.Add(f);
                }
            }

            if (changed)
            {
                doc.Mods[modId] = other with { Files = updatedFiles };
            }
        }
    }

    private static void EnsureNoOwnershipConflict(
        ManifestDocument snapshot,
        string incomingModId,
        IEnumerable<string> incomingPaths,
        HashSet<string>? replaceModIds = null)
    {
        var incomingSet = new HashSet<string>(incomingPaths, StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<ModOwnershipConflict>();

        foreach (var (otherModId, otherMod) in snapshot.Mods)
        {
            if (otherModId.Equals(incomingModId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (replaceModIds is not null && replaceModIds.Contains(otherModId))
            {
                continue;
            }

            int overlapCount = 0;
            string? sampleFile = null;
            foreach (var file in otherMod.Files)
            {
                if (!IsCoOwnableLicensePath(file.RelativePath) && incomingSet.Contains(file.RelativePath))
                {
                    overlapCount++;
                    sampleFile ??= file.RelativePath;
                }
            }

            if (overlapCount > 0 && sampleFile is not null)
            {
                conflicts.Add(new ModOwnershipConflict(
                    otherModId,
                    otherMod.Name,
                    overlapCount,
                    otherMod.Files.Count,
                    sampleFile));
            }
        }

        if (conflicts.Count > 0)
        {
            throw new ModOwnershipConflictException(conflicts);
        }
    }

    public sealed record SelfUpdateResult(string Version, int UpdatedFileCount, bool PreservedConfig);

    /// <summary>
    /// Applies a verified EbiFetch release archive to EbiFetch's own server folder and client plugin path,
    /// preserving data/ and any existing config.json, cleaning up legacy EbiFetch.dll, and marking restart required.
    /// </summary>
    public async Task<SelfUpdateResult> ApplySelfUpdateFromArchiveAsync(
        string archivePath,
        string targetVersion,
        IProgress<ModInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string selfPrefix = paths.ModFolderCanonicalRelative.TrimEnd('/') + "/";
        string selfServerDll = selfPrefix + "EbiFetchServer.dll";
        string selfConfig = selfPrefix + "config.json";
        string selfDataPrefix = selfPrefix + "data/";
        const string clientPluginPath = "BepInEx/plugins/EbiFetch.dll";

        progress?.Report(new ModInstallProgress($"Inspecting EbiFetch v{targetVersion} archive...", 0, 0, string.Empty, 0));
        var plan = await Task.Run(() =>
        {
            var entries = ArchiveNormalizer.ListEntries(archivePath);
            string? refusal = ArchiveNormalizer.BuildPlan(entries, _ => false, out var built);
            if (refusal is not null || built is null)
            {
                throw new InvalidDataException(refusal ?? "EbiFetch self-update archive validation failed.");
            }
            return built;
        }, cancellationToken);

        bool hasServerDll = false;
        bool hasClientDll = false;
        foreach (var f in plan.Files)
        {
            if (f.RelativePath.StartsWith(selfDataPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Refusing self-update archive containing runtime data path '{f.RelativePath}'.");
            }

            bool inSelfFolder = f.RelativePath.StartsWith(selfPrefix, StringComparison.OrdinalIgnoreCase);
            bool isClientPlugin = f.RelativePath.Equals(clientPluginPath, StringComparison.OrdinalIgnoreCase);
            if (!inSelfFolder && !isClientPlugin)
            {
                throw new InvalidDataException($"Refusing self-update archive touching non-EbiFetch path '{f.RelativePath}'.");
            }

            if (f.RelativePath.Equals(selfServerDll, StringComparison.OrdinalIgnoreCase)) hasServerDll = true;
            if (isClientPlugin) hasClientDll = true;
        }

        if (!hasServerDll || !hasClientDll)
        {
            throw new InvalidDataException("Self-update archive is missing EbiFetchServer.dll or BepInEx/plugins/EbiFetch.dll.");
        }

        string stagingDir = Path.Combine(paths.StagingRoot, "self-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        try
        {
            var stagedFiles = await ExtractAndHashToStagingAsync(
                archivePath, plan, stagingDir, "ebifetch-self", progress, cancellationToken);

            await _opGate.WaitAsync(cancellationToken);
            try
            {
                int updatedCount = 0;
                bool preservedConfig = false;

                foreach (var (entry, stagedPath) in stagedFiles)
                {
                    string destFull = paths.ResolveSafeFullPath(entry.RelativePath);
                    if (entry.RelativePath.Equals(selfConfig, StringComparison.OrdinalIgnoreCase) && File.Exists(destFull))
                    {
                        preservedConfig = true;
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
                    MoveIntoPlace(stagedPath, destFull);
                    updatedCount++;

                    if (!OperatingSystem.IsWindows() &&
                        (entry.RelativePath.EndsWith("/client/ebifetch-ui", StringComparison.OrdinalIgnoreCase) ||
                         entry.RelativePath.EndsWith("/tools/linux-x64/7zzs", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            File.SetUnixFileMode(destFull,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                        }
                        catch { /* best-effort */ }
                    }
                }

                // Clean up legacy server DLL name, deprecated duplicate client DLL, or old top-level SharpCompress.dll.
                RemoveOrStageFile(selfPrefix + "EbiFetch.dll");
                RemoveOrStageFile(selfPrefix + "client/EbiFetch.dll");
                RemoveOrStageFile(selfPrefix + "SharpCompress.dll");

                manifestStore.MarkRestartRequired();
                activityLog?.Record(
                    ActivityActions.Update,
                    ForgeClient.EbiFetchForgeModId.ToString(),
                    "EbiFetch",
                    $"Updated EbiFetch → v{targetVersion} (server restart required)",
                    $"{updatedCount} file(s) updated{(preservedConfig ? " · config.json preserved" : string.Empty)}");

                logger.LogInformation(
                    "EbiFetch: self-updated to v{Version} ({Count} file(s), configPreserved={Cfg}). Restart required.",
                    targetVersion, updatedCount, preservedConfig);

                return new SelfUpdateResult(targetVersion, updatedCount, preservedConfig);
            }
            finally
            {
                _opGate.Release();
            }
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { /* ignore */ }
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
