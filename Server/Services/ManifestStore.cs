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
public sealed class ManifestStore(ServerPathService paths, ILogger<ManifestStore> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ManifestDocument _current = new();
    private volatile bool _restartRequired;

    public bool RestartRequired => _restartRequired;

    public void MarkRestartRequired() => _restartRequired = true;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(paths.DataDir);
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
                Mods = mods
            };

            logger.LogInformation("EbiFetch: loaded manifest with {Count} managed mod(s).", _current.Mods.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ManifestDocument GetSnapshot()
    {
        _gate.Wait();
        try
        {
            return Clone(_current);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ManifestDocument> UpdateAsync(
        Func<ManifestDocument, ManifestDocument> mutator,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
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

    public Task<ManifestDocument> SetModTierAsync(string modId, string tier, CancellationToken cancellationToken = default)
    {
        if (!ModTiers.IsValid(tier))
        {
            throw new ArgumentException($"Invalid tier '{tier}'.", nameof(tier));
        }

        return UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            doc.Mods[modId] = mod with
            {
                Tier = tier,
                SyncToHeadless = tier == ModTiers.Enforced && mod.SyncToHeadless
            };
            return doc;
        }, cancellationToken);
    }

    public Task<ManifestDocument> SetSyncToHeadlessAsync(string modId, bool syncToHeadless, CancellationToken cancellationToken = default) =>
        UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            doc.Mods[modId] = mod with
            {
                SyncToHeadless = mod.Tier == ModTiers.Enforced && syncToHeadless
            };
            return doc;
        }, cancellationToken);

    public Task<ManifestDocument> SetStrictPruningAsync(bool enabled, CancellationToken cancellationToken = default) =>
        UpdateAsync(doc => doc with { StrictPruning = enabled }, cancellationToken);

    public Task<ManifestDocument> SetSyncServerModsToClientsAsync(bool enabled, CancellationToken cancellationToken = default) =>
        UpdateAsync(doc => doc with { SyncServerModsToClients = enabled }, cancellationToken);

    public Task<ManifestDocument> SetConfigPolicyAsync(string modId, string policy, CancellationToken cancellationToken = default)
    {
        if (!ConfigPolicies.IsValid(policy))
        {
            throw new ArgumentException($"Invalid config policy '{policy}'.", nameof(policy));
        }

        return UpdateAsync(doc =>
        {
            if (!doc.Mods.TryGetValue(modId, out var mod))
            {
                throw new KeyNotFoundException($"Mod '{modId}' is not in manifest.");
            }

            doc.Mods[modId] = mod with { ConfigPolicy = policy };
            return doc;
        }, cancellationToken);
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

        _gate.Wait();
        try
        {
            bool allowServer = _current.SyncServerModsToClients;
            foreach (var mod in _current.Mods.Values)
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
        finally
        {
            _gate.Release();
        }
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
