using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EbiFetch.Server.Models;
using EbiFetch.Server.Web;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public static class ClientTypes
{
    public const string Player = "player";
    public const string Headless = "headless";
    public const string PreFlight = "preflight";

    public static string Normalize(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Headless => Headless,
        PreFlight => PreFlight,
        _ => Player
    };
}

public static class SyncOutcomes
{
    public const string Compliant = "compliant";
    public const string RestartPending = "restart_pending";
    public const string Error = "error";

    public static string Normalize(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        RestartPending => RestartPending,
        Error => Error,
        _ => Compliant
    };
}

public static class ComplianceStates
{
    public const string Compliant = "compliant";
    public const string OutOfDate = "out_of_date";
    public const string RestartPending = "restart_pending";
    public const string Error = "error";
    public const string NeverCheckedIn = "never_checked_in";
}

/// <summary>JSON body posted by EbiFetch.dll or ebifetch-ui to POST /ebifetch/api/status/{profileId}.</summary>
public sealed record ClientStatusReport
{
    public string ClientType { get; init; } = ClientTypes.Player;
    public string ClientVersion { get; init; } = string.Empty;
    public string Outcome { get; init; } = SyncOutcomes.Compliant;
    public string SyncFingerprint { get; init; } = string.Empty;
    public DateTimeOffset? ManifestUpdatedAt { get; init; }
    public int Added { get; init; }
    public int Updated { get; init; }
    public int Removed { get; init; }
    public int SkippedConfig { get; init; }
    public int UnmanagedCount { get; init; }
    public List<string> EnabledOptionalMods { get; init; } = [];
    public string? ErrorMessage { get; init; }
}

/// <summary>Persisted per-profile latest sync status stored in data/client-status.json.</summary>
public sealed record ClientStatusRecord
{
    public required string ProfileId { get; init; }
    public string ClientType { get; init; } = ClientTypes.Player;
    public string ClientVersion { get; init; } = string.Empty;
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public string LastSyncOutcome { get; init; } = SyncOutcomes.Compliant;
    public string SyncFingerprint { get; init; } = string.Empty;
    public DateTimeOffset? ManifestUpdatedAt { get; init; }
    public int Added { get; init; }
    public int Updated { get; init; }
    public int Removed { get; init; }
    public int SkippedConfig { get; init; }
    public int UnmanagedCount { get; init; }
    public List<string> EnabledOptionalMods { get; init; } = [];
    public string? ErrorMessage { get; init; }
}

/// <summary>Evaluated compliance view row rendered in the SIC Clients tab.</summary>
public sealed record ClientComplianceView(
    string ProfileId,
    string Nickname,
    string ClientType,
    string ClientVersion,
    string ComplianceState,
    string Reason,
    DateTimeOffset? LastSeenUtc,
    int Added,
    int Updated,
    int Removed,
    int SkippedConfig,
    int UnmanagedCount,
    IReadOnlyList<string> EnabledOptionalMods,
    bool HasCheckedIn);

/// <summary>
/// Tracks per-profile client sync check-ins in data/client-status.json and evaluates live compliance
/// against the server's current manifest.json fingerprint.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ClientStatusService(
    ServerPathService paths,
    ILogger<ClientStatusService> logger)
{
    private const int MaxStoredClients = 500;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, ClientStatusRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyList<ClientStatusRecord> _snapshot = [];
    private readonly object _pluginCacheLock = new();
    private (string FullPath, long Length, DateTime LastWriteUtc, string Sha256)? _pluginCache;

    public ModFileEntry? GetBundledClientPluginEntry()
    {
        string? candidate = null;
        if (File.Exists(paths.ClientPluginBundlePath))
        {
            candidate = paths.ClientPluginBundlePath;
        }
        else
        {
            string fallback = Path.Combine(paths.GameRoot, "BepInEx", "plugins", "EbiFetch.dll");
            if (File.Exists(fallback)) candidate = fallback;
        }

        if (candidate is null) return null;

        var fi = new FileInfo(candidate);
        lock (_pluginCacheLock)
        {
            if (_pluginCache is { } cached &&
                string.Equals(cached.FullPath, candidate, StringComparison.OrdinalIgnoreCase) &&
                cached.Length == fi.Length &&
                cached.LastWriteUtc == fi.LastWriteTimeUtc)
            {
                return new ModFileEntry
                {
                    RelativePath = EbiFetchHttpListener.ClientPluginRelativePath,
                    Sha256 = cached.Sha256,
                    Size = cached.Length,
                    Side = FileSides.Client
                };
            }
        }

        string sha256;
        using (var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
        }

        lock (_pluginCacheLock)
        {
            _pluginCache = (candidate, fi.Length, fi.LastWriteTimeUtc, sha256);
        }

        return new ModFileEntry
        {
            RelativePath = EbiFetchHttpListener.ClientPluginRelativePath,
            Sha256 = sha256,
            Size = fi.Length,
            Side = FileSides.Client
        };
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _records.Clear();
            _snapshot = [];
            if (!File.Exists(paths.ClientStatusPath))
            {
                return;
            }

            try
            {
                await using var fs = new FileStream(paths.ClientStatusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var loaded = await JsonSerializer.DeserializeAsync<List<ClientStatusRecord>>(
                    fs, ManifestDocument.JsonOptions, cancellationToken);
                if (loaded is not null)
                {
                    foreach (var rec in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(rec.ProfileId))
                        {
                            _records[rec.ProfileId] = rec;
                        }
                    }
                }
                _snapshot = _records.Values.ToList();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "EbiFetch: failed to load client-status.json; starting fresh.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ClientStatusRecord> RecordAsync(
        string profileId,
        ClientStatusReport report,
        CancellationToken cancellationToken = default)
    {
        if (!LogStoreService.IsSafeProfileId(profileId))
        {
            throw new ArgumentException("Invalid profileId.", nameof(profileId));
        }

        string clientType = ClientTypes.Normalize(report.ClientType);
        string outcome = SyncOutcomes.Normalize(report.Outcome);
        string version = Truncate((report.ClientVersion ?? string.Empty).Trim(), 32);
        string fingerprint = Truncate((report.SyncFingerprint ?? string.Empty).Trim().ToLowerInvariant(), 128);
        string? errorMsg = string.IsNullOrWhiteSpace(report.ErrorMessage)
            ? null
            : Truncate(report.ErrorMessage.Trim(), 300);

        var optMods = (report.EnabledOptionalMods ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => Truncate(s.Trim(), 128))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();

        var record = new ClientStatusRecord
        {
            ProfileId = profileId,
            ClientType = clientType,
            ClientVersion = version,
            LastSeenUtc = DateTimeOffset.UtcNow,
            LastSyncOutcome = outcome,
            SyncFingerprint = fingerprint,
            ManifestUpdatedAt = report.ManifestUpdatedAt,
            Added = Math.Max(0, report.Added),
            Updated = Math.Max(0, report.Updated),
            Removed = Math.Max(0, report.Removed),
            SkippedConfig = Math.Max(0, report.SkippedConfig),
            UnmanagedCount = Math.Max(0, report.UnmanagedCount),
            EnabledOptionalMods = optMods,
            ErrorMessage = errorMsg
        };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            _records[profileId] = record;

            if (_records.Count > MaxStoredClients)
            {
                var oldest = _records.Values
                    .OrderBy(r => r.LastSeenUtc)
                    .Take(_records.Count - MaxStoredClients)
                    .Select(r => r.ProfileId)
                    .ToList();
                foreach (string oldId in oldest)
                {
                    _records.Remove(oldId);
                }
            }

            await WriteAtomicallyLockedAsync(cancellationToken);
            _snapshot = _records.Values.ToList();
            return record;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string profileId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_records.Remove(profileId))
            {
                await WriteAtomicallyLockedAsync(cancellationToken);
                _snapshot = _records.Values.ToList();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<ClientStatusRecord> GetSnapshots() => _snapshot;

    /// <summary>
    /// Builds the combined compliance list across all reported clients and optional known SPT profiles.
    /// </summary>
    public IReadOnlyList<ClientComplianceView> BuildComplianceViews(
        ManifestDocument manifest,
        ModFileEntry? bundledClientPlugin,
        IReadOnlyDictionary<string, string>? knownProfileNicknames = null,
        bool includeNeverCheckedIn = true)
    {
        var snapshots = GetSnapshots();
        var byProfile = new Dictionary<string, ClientStatusRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in snapshots)
        {
            byProfile[rec.ProfileId] = rec;
        }

        var rows = new List<ClientComplianceView>();

        foreach (var rec in snapshots)
        {
            string? nickname = null;
            knownProfileNicknames?.TryGetValue(rec.ProfileId, out nickname);
            rows.Add(EvaluateRecord(rec, nickname ?? string.Empty, manifest, bundledClientPlugin));
        }

        if (includeNeverCheckedIn && knownProfileNicknames is not null)
        {
            foreach (var (pid, nick) in knownProfileNicknames)
            {
                if (byProfile.ContainsKey(pid))
                {
                    continue;
                }

                rows.Add(new ClientComplianceView(
                    ProfileId: pid,
                    Nickname: nick,
                    ClientType: ClientTypes.Player,
                    ClientVersion: string.Empty,
                    ComplianceState: ComplianceStates.NeverCheckedIn,
                    Reason: "No EbiFetch check-in recorded yet.",
                    LastSeenUtc: null,
                    Added: 0,
                    Updated: 0,
                    Removed: 0,
                    SkippedConfig: 0,
                    UnmanagedCount: 0,
                    EnabledOptionalMods: [],
                    HasCheckedIn: false));
            }
        }

        return rows
            .OrderBy(r => GetSortPriority(r.ComplianceState))
            .ThenByDescending(r => r.LastSeenUtc ?? DateTimeOffset.MinValue)
            .ThenBy(r => string.IsNullOrEmpty(r.Nickname) ? r.ProfileId : r.Nickname, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static ClientComplianceView EvaluateRecord(
        ClientStatusRecord rec,
        string nickname,
        ManifestDocument manifest,
        ModFileEntry? bundledClientPlugin)
    {
        bool isHeadless = string.Equals(rec.ClientType, ClientTypes.Headless, StringComparison.OrdinalIgnoreCase);
        string expectedFp = ComputeExpectedFingerprint(manifest, isHeadless, rec.EnabledOptionalMods, bundledClientPlugin);

        string state;
        string reason;
        if (string.Equals(rec.LastSyncOutcome, SyncOutcomes.Error, StringComparison.OrdinalIgnoreCase))
        {
            state = ComplianceStates.Error;
            reason = string.IsNullOrWhiteSpace(rec.ErrorMessage) ? "Last startup sync failed." : rec.ErrorMessage!;
        }
        else if (string.IsNullOrWhiteSpace(rec.SyncFingerprint) ||
                 !string.Equals(rec.SyncFingerprint, expectedFp, StringComparison.OrdinalIgnoreCase))
        {
            state = ComplianceStates.OutOfDate;
            reason = "Server manifest files changed since this client last synced.";
        }
        else if (string.Equals(rec.LastSyncOutcome, SyncOutcomes.RestartPending, StringComparison.OrdinalIgnoreCase))
        {
            state = ComplianceStates.RestartPending;
            reason = "Latest files downloaded; waiting for client restart to load updated DLLs.";
        }
        else
        {
            state = ComplianceStates.Compliant;
            reason = "All tracked files match the current server manifest.";
        }

        return new ClientComplianceView(
            ProfileId: rec.ProfileId,
            Nickname: nickname,
            ClientType: rec.ClientType,
            ClientVersion: rec.ClientVersion,
            ComplianceState: state,
            Reason: reason,
            LastSeenUtc: rec.LastSeenUtc,
            Added: rec.Added,
            Updated: rec.Updated,
            Removed: rec.Removed,
            SkippedConfig: rec.SkippedConfig,
            UnmanagedCount: rec.UnmanagedCount,
            EnabledOptionalMods: rec.EnabledOptionalMods,
            HasCheckedIn: true);
    }

    /// <summary>
    /// Computes the exact deterministic SHA-256 fingerprint of desired client files matching
    /// EbiFetch.Client and ebifetch-ui (sorted lowercase "relativePath:sha256" lines joined by '\n').
    /// </summary>
    public static string ComputeExpectedFingerprint(
        ManifestDocument manifest,
        bool isHeadless,
        IEnumerable<string>? enabledOptionalMods,
        ModFileEntry? bundledClientPlugin = null)
    {
        var enabledSet = new HashSet<string>(
            enabledOptionalMods ?? [],
            StringComparer.OrdinalIgnoreCase);

        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (modId, mod) in manifest.Mods)
        {
            string tier = (mod.Tier ?? string.Empty).Trim();
            bool include = isHeadless
                ? (tier.Equals(ModTiers.Enforced, StringComparison.OrdinalIgnoreCase) && mod.SyncToHeadless) ||
                  tier.Equals(ModTiers.Headless, StringComparison.OrdinalIgnoreCase)
                : tier.Equals(ModTiers.Enforced, StringComparison.OrdinalIgnoreCase) ||
                  (tier.Equals(ModTiers.Optional, StringComparison.OrdinalIgnoreCase) && enabledSet.Contains(modId));

            if (!include) continue;

            foreach (var file in mod.Files)
            {
                bool sideAllowed = string.Equals(file.Side, FileSides.Client, StringComparison.OrdinalIgnoreCase) ||
                                   (manifest.SyncServerModsToClients && string.Equals(file.Side, FileSides.Server, StringComparison.OrdinalIgnoreCase));
                if (!sideAllowed) continue;

                string norm = (file.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
                if (!IsAllowedClientRelativePath(norm, manifest.SyncServerModsToClients)) continue;

                desired[norm.ToLowerInvariant()] = (file.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
            }
        }

        if (manifest.AutoSyncClientPlugin && bundledClientPlugin is not null)
        {
            string clientKey = EbiFetchHttpListener.ClientPluginRelativePath.ToLowerInvariant();
            if (!desired.ContainsKey(clientKey))
            {
                desired[clientKey] = (bundledClientPlugin.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
            }
        }

        return HashDesiredMap(desired);
    }

    public static string HashDesiredMap(IReadOnlyDictionary<string, string> lowerPathToLowerSha)
    {
        var lines = lowerPathToLowerSha
            .Select(kv => $"{kv.Key}:{kv.Value}")
            .OrderBy(s => s, StringComparer.Ordinal);
        string joined = string.Join('\n', lines);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }

    private static bool IsAllowedClientRelativePath(string norm, bool allowServerMods)
    {
        if (norm.Length == 0 || norm.Contains("..") || norm.Contains('\0') || norm.Contains(':'))
            return false;

        if (norm.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("BepInEx/patchers/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("EscapeFromTarkov_Data/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return allowServerMods &&
               norm.StartsWith("SPT_Runtime/user/mods/", StringComparison.OrdinalIgnoreCase) &&
               !norm.StartsWith("SPT_Runtime/user/mods/EbiFetch/", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetSortPriority(string state) => state switch
    {
        ComplianceStates.Error => 0,
        ComplianceStates.OutOfDate => 1,
        ComplianceStates.RestartPending => 2,
        ComplianceStates.Compliant => 3,
        _ => 4
    };

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen];

    private async Task WriteAtomicallyLockedAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.DataDir);
        string tmp = $"{paths.ClientStatusPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var ordered = _records.Values
                .OrderByDescending(r => r.LastSeenUtc)
                .ToList();
            string json = JsonSerializer.Serialize(ordered, ManifestDocument.JsonOptions) + "\n";
            await File.WriteAllTextAsync(tmp, json, Utf8NoBom, cancellationToken);
            File.Move(tmp, paths.ClientStatusPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            throw;
        }
    }
}
