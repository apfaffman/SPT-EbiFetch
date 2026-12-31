using System.Security.Cryptography;
using System.Text.Json;
using EbiFetch.Server.Models;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

/// <summary>
/// Single source of truth for EbiFetch's server state.
/// All reads and atomic writes to data/manifest.json go through this service.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed partial class ManifestStore(
    ServerPathService paths,
    ILogger<ManifestStore> logger,
    ActivityLogService? activityLog = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (long Length, DateTime LastWriteUtc)> _lastStat = new(StringComparer.OrdinalIgnoreCase);
    private volatile ManifestDocument _current = new();
    private volatile bool _restartRequired;

    public bool RestartRequired => _restartRequired;

    public void MarkRestartRequired() => _restartRequired = true;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(paths.DataDir);
            RecoverInstall();
            if (!File.Exists(paths.ManifestPath))
            {
                _current = new ManifestDocument { UpdatedAt = DateTimeOffset.UtcNow };
                await WriteAtomicallyLockedAsync(_current, cancellationToken);
                logger.LogInformation("EbiFetch: initialized empty manifest at {Path}", paths.ManifestPath);
                return;
            }

            await using var stream = File.OpenRead(paths.ManifestPath);
            var loaded = await JsonSerializer.DeserializeAsync<ManifestDocument>(
                stream, ManifestDocument.JsonOptions, cancellationToken);

            var mods = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
            if (loaded?.Mods is not null)
            {
                foreach (var (id, mod) in loaded.Mods)
                {
                    mods[id] = mod;
                }
            }

            _current = new ManifestDocument
            {
                SchemaVersion = loaded?.SchemaVersion is > 0 ? loaded.SchemaVersion : 1,
                UpdatedAt = loaded?.UpdatedAt ?? DateTimeOffset.UtcNow,
                StrictPruning = loaded?.StrictPruning ?? false,
                SyncServerModsToClients = loaded?.SyncServerModsToClients ?? false,
                AutoSyncClientPlugin = loaded?.AutoSyncClientPlugin ?? true,
                RequireProfileAuthForSync = loaded?.RequireProfileAuthForSync ?? false,
                ClientLogUploadsEnabled = loaded?.ClientLogUploadsEnabled ?? false,
                LogUploadToken = string.IsNullOrWhiteSpace(loaded?.LogUploadToken) ? null : loaded.LogUploadToken.Trim(),
                DisplayTimeZone = TimeZoneHelper.NormalizeId(loaded?.DisplayTimeZone),
                Mods = mods
            };

            logger.LogInformation("EbiFetch: loaded manifest with {Count} managed mod(s).", _current.Mods.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ManifestDocument GetSnapshot() => Clone(_current);

    /// <summary>
    /// Recomputes SHA-256 and size for any tracked file modified on disk since last recorded
    /// (e.g., server-edited configs or co-located plugin runtime writes) so clients never hit stale-hash mismatches.
    /// </summary>
    public async Task<ManifestDocument> RehashModifiedFilesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureReady();
            int refreshed = 0;
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            DateTime manifestCutoff = _current.UpdatedAt.UtcDateTime.AddSeconds(1);
            Dictionary<string, ModEntry>? updatedMods = null;

            foreach (var (modId, mod) in _current.Mods)
            {
                List<ModFileEntry>? updatedFiles = null;
                for (int i = 0; i < mod.Files.Count; i++)
                {
                    var file = mod.Files[i];
                    string fullPath;
                    try
                    {
                        fullPath = paths.ResolveSafeFullPath(file.RelativePath);
                    }
                    catch
                    {
                        continue;
                    }

                    var fi = new FileInfo(fullPath);
                    if (!fi.Exists)
                    {
                        continue;
                    }

                    long diskLen = fi.Length;
                    DateTime diskWrite = fi.LastWriteTimeUtc;
                    bool hasCached = _lastStat.TryGetValue(file.RelativePath, out var prev);
                    bool changed = diskLen != file.Size ||
                                   (hasCached ? diskWrite != prev.LastWriteUtc : diskWrite > manifestCutoff);

                    if (!changed && !hashes.ContainsKey(file.RelativePath))
                    {
                        if (!hasCached)
                        {
                            _lastStat[file.RelativePath] = (diskLen, diskWrite);
                        }
                        continue;
                    }

                    string actualSha;
                    try
                    {
                        if (!hashes.TryGetValue(file.RelativePath, out var cachedHash))
                            hashes[file.RelativePath] = cachedHash = ComputeFileSha256(fullPath);
                        actualSha = cachedHash;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    _lastStat[file.RelativePath] = (diskLen, diskWrite);
                    if (!string.Equals(actualSha, file.Sha256, StringComparison.OrdinalIgnoreCase) || diskLen != file.Size)
                    {
                        updatedFiles ??= [.. mod.Files];
                        updatedFiles[i] = file with { Sha256 = actualSha, Size = diskLen };
                        refreshed++;
                    }
                }

                if (updatedFiles is not null)
                {
                    updatedMods ??= new Dictionary<string, ModEntry>(_current.Mods, StringComparer.OrdinalIgnoreCase);
                    updatedMods[modId] = mod with { Files = updatedFiles };
                }
            }

            if (updatedMods is not null)
            {
                var next = _current with { Mods = updatedMods, UpdatedAt = DateTimeOffset.UtcNow };
                await WriteAtomicallyLockedAsync(next, cancellationToken);
                _current = next;
                logger.LogInformation("EbiFetch: refreshed hashes for {Count} modified tracked file(s) on disk.", refreshed);
            }

            return Clone(_current);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ComputeFileSha256(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    public async Task<ManifestDocument> UpdateAsync(
        Func<ManifestDocument, ManifestDocument> mutator,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureReady();
            var next = mutator(Clone(_current)) with { UpdatedAt = DateTimeOffset.UtcNow };
            await WriteAtomicallyLockedAsync(next, cancellationToken);
            _current = next;
            return Clone(next);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ManifestDocument> SetModTierAsync(string modId, string tier, CancellationToken cancellationToken = default)
    {
        if (!ModTiers.IsValid(tier))
        {
            throw new ArgumentException($"Invalid tier '{tier}'.", nameof(tier));
        }

        string? oldTier = null;
        string? modName = null;
        var updated = await UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            oldTier = mod.Tier;
            modName = mod.Name;
            doc.Mods[modId] = mod with
            {
                Tier = tier,
                SyncToHeadless = tier == ModTiers.Enforced && mod.SyncToHeadless
            };
            return doc;
        }, cancellationToken);

        if (oldTier != tier)
        {
            activityLog?.Record(ActivityActions.Config, modId, modName, $"Sync type changed: {oldTier} → {tier}");
        }

        return updated;
    }

    public async Task<(ManifestDocument Manifest, int ChangedCount)> SetModsTierAsync(
        IReadOnlyList<string> modIds,
        string tier,
        CancellationToken cancellationToken = default)
    {
        if (!ModTiers.IsValid(tier))
        {
            throw new ArgumentException($"Invalid tier '{tier}'.", nameof(tier));
        }

        var changedNames = new List<string>();
        var updated = await UpdateAsync(doc =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawId in modIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string id = rawId.Trim();
                if (!seen.Add(id)) continue;
                if (!doc.Mods.TryGetValue(id, out var mod)) continue;

                bool clientSynced = doc.SyncServerModsToClients || mod.Files.Any(f => f.Side == FileSides.Client);
                if (!clientSynced) continue;
                if (string.Equals(mod.Tier, tier, StringComparison.OrdinalIgnoreCase)) continue;

                doc.Mods[id] = mod with
                {
                    Tier = tier,
                    SyncToHeadless = tier == ModTiers.Enforced && mod.SyncToHeadless
                };
                changedNames.Add(mod.Name);
            }
            return doc;
        }, cancellationToken);

        if (changedNames.Count > 0)
        {
            activityLog?.Record(
                ActivityActions.Config,
                null,
                null,
                $"Set sync type to '{tier}' for {changedNames.Count} mod(s)",
                string.Join(", ", changedNames));
        }

        return (updated, changedNames.Count);
    }

    public async Task<ManifestDocument> SetSyncToHeadlessAsync(string modId, bool syncToHeadless, CancellationToken cancellationToken = default)
    {
        bool prev = false;
        bool next = false;
        string? modName = null;
        var updated = await UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            prev = mod.SyncToHeadless;
            next = mod.Tier == ModTiers.Enforced && syncToHeadless;
            modName = mod.Name;
            doc.Mods[modId] = mod with { SyncToHeadless = next };
            return doc;
        }, cancellationToken);

        if (prev != next)
        {
            activityLog?.Record(ActivityActions.Config, modId, modName, $"Headless sync {(next ? "enabled" : "disabled")}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetPinVersionAsync(string modId, bool pinned, CancellationToken cancellationToken = default)
    {
        bool prev = false;
        string? modName = null;
        string modVersion = string.Empty;
        var updated = await UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            prev = mod.PinVersion;
            modName = mod.Name;
            modVersion = mod.Version;
            doc.Mods[modId] = mod with { PinVersion = pinned };
            return doc;
        }, cancellationToken);

        if (prev != pinned)
        {
            string summary = pinned
                ? $"Pinned {modName} to v{modVersion} (skipped by Update All)"
                : $"Unpinned {modName} v{modVersion}";
            activityLog?.Record(ActivityActions.Config, modId, modName, summary);
        }

        return updated;
    }

    public async Task<ManifestDocument> SetStrictPruningAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        bool prev = true;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.StrictPruning;
            return doc with { StrictPruning = enabled };
        }, cancellationToken);

        if (prev != enabled)
        {
            activityLog?.Record(ActivityActions.Config, null, "Server Options", $"Strict client pruning {(enabled ? "enabled" : "disabled")}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetSyncServerModsToClientsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        bool prev = false;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.SyncServerModsToClients;
            return doc with { SyncServerModsToClients = enabled };
        }, cancellationToken);

        if (prev != enabled)
        {
            activityLog?.Record(ActivityActions.Config, null, "Server Options", $"Sync server mods to clients {(enabled ? "enabled" : "disabled")}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetAutoSyncClientPluginAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        bool prev = true;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.AutoSyncClientPlugin;
            return doc with { AutoSyncClientPlugin = enabled };
        }, cancellationToken);

        if (prev != enabled)
        {
            activityLog?.Record(ActivityActions.Config, null, "Server Options", $"Auto-sync EbiFetch client plugin {(enabled ? "enabled" : "disabled")}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetRequireProfileAuthForSyncAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        bool prev = false;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.RequireProfileAuthForSync;
            return doc with { RequireProfileAuthForSync = enabled };
        }, cancellationToken);

        if (prev != enabled)
        {
            activityLog?.Record(ActivityActions.Config, null, "Server Options", $"Profile auth gate for mod sync {(enabled ? "enabled" : "disabled")}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetClientLogUploadsEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        bool prev = false;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.ClientLogUploadsEnabled;
            return doc with { ClientLogUploadsEnabled = enabled };
        }, cancellationToken);

        if (prev != enabled)
        {
            activityLog?.Record(ActivityActions.Config, null, "Server Options", $"Client log uploads {(enabled ? "enabled" : "disabled")}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetLogUploadTokenAsync(string? token, CancellationToken cancellationToken = default)
    {
        string? normalized = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        string? prev = null;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.LogUploadToken;
            return doc with { LogUploadToken = normalized };
        }, cancellationToken);

        if (!string.Equals(prev, normalized, StringComparison.Ordinal))
        {
            // Never log the raw secret value.
            string msg = normalized is null ? "Client log upload token cleared" : "Client log upload token updated";
            activityLog?.Record(ActivityActions.Config, null, "Server Options", msg);
        }

        return updated;
    }

    public async Task<ManifestDocument> SetDisplayTimeZoneAsync(string? timeZoneId, CancellationToken cancellationToken = default)
    {
        string? normalized = TimeZoneHelper.NormalizeId(timeZoneId);
        if (normalized is not null && !TimeZoneHelper.TryResolve(normalized, out _))
        {
            throw new ArgumentException($"Unknown timezone '{timeZoneId}'.", nameof(timeZoneId));
        }

        string? prev = null;
        var updated = await UpdateAsync(doc =>
        {
            prev = doc.DisplayTimeZone;
            return doc with { DisplayTimeZone = normalized };
        }, cancellationToken);

        if (!string.Equals(prev, normalized, StringComparison.OrdinalIgnoreCase))
        {
            string fromLabel = prev ?? TimeZoneHelper.UtcId;
            string toLabel = normalized ?? TimeZoneHelper.UtcId;
            activityLog?.Record(ActivityActions.Config, null, "Server Options", $"Display timezone changed: {fromLabel} → {toLabel}");
        }

        return updated;
    }

    public async Task<ManifestDocument> SetConfigPolicyAsync(string modId, string policy, CancellationToken cancellationToken = default)
    {
        if (!ConfigPolicies.IsValid(policy))
        {
            throw new ArgumentException($"Invalid config policy '{policy}'.", nameof(policy));
        }

        string? oldPolicy = null;
        string? modName = null;
        var updated = await UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            oldPolicy = mod.ConfigPolicy;
            modName = mod.Name;
            doc.Mods[modId] = mod with { ConfigPolicy = policy };
            return doc;
        }, cancellationToken);

        if (oldPolicy != policy)
        {
            activityLog?.Record(ActivityActions.Config, modId, modName, $"Config policy changed: {oldPolicy} → {policy}");
        }

        return updated;
    }

    /// <summary>
    /// Returns the matching ModFileEntry if it is tracked in manifest.json and allowed for client download
    /// (side == "client", or side == "server" when SyncServerModsToClients is enabled).
    /// </summary>
    public ModFileEntry? FindClientFile(string canonicalRelativePath)
    {
        string normalized = canonicalRelativePath.Replace('\\', '/').TrimStart('/');
        if (paths.IsProtectedSelfPath(normalized))
        {
            return null;
        }

        var current = _current;
        bool allowServer = current.SyncServerModsToClients;
        foreach (var mod in current.Mods.Values)
        {
            foreach (var file in mod.Files)
            {
                bool sideAllowed = file.Side == FileSides.Client ||
                                   (allowServer && file.Side == FileSides.Server);
                if (sideAllowed &&
                    file.RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }

        return null;
    }

    private async Task WriteAtomicallyLockedAsync(ManifestDocument document, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.DataDir);
        string tempPath = $"{paths.ManifestPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, document, ManifestDocument.JsonOptions, cancellationToken);
                await fs.FlushAsync(cancellationToken);
            }

            File.Move(tempPath, paths.ManifestPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }

    private static ManifestDocument Clone(ManifestDocument source)
    {
        var mods = new Dictionary<string, ModEntry>(source.Mods.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, mod) in source.Mods)
        {
            mods[id] = mod with { Files = [.. mod.Files] };
        }

        return source with { Mods = mods };
    }
}
