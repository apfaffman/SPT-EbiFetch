using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using EbiFetch.Server.Models;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public sealed record ForgeModVersion(
    int Id,
    string Version,
    string DownloadUrl,
    long ContentLength,
    string SptVersionConstraint,
    string FikaCompatibility,
    IReadOnlyList<string> SptVersions,
    string PublishedAt);

public sealed record ForgeModInfo(
    int Id,
    string Guid,
    string Name,
    string Slug,
    string Description,
    string DetailUrl,
    IReadOnlyList<ForgeModVersion> Versions,
    bool IsAddon = false,
    int? ParentModId = null)
{
    public string CanonicalModId => IsAddon ? $"addon-{Id}" : Id.ToString();
}

public sealed record ForgeDependencyInfo(
    int Id,
    string Guid,
    string Name,
    string Slug,
    string DetailUrl,
    ForgeModVersion? LatestCompatibleVersion,
    bool HasConflict = false)
{
    public string CanonicalModId => Id.ToString();

    public ForgeModInfo ToModInfo() => new(
        Id,
        Guid,
        Name,
        Slug,
        string.Empty,
        DetailUrl,
        LatestCompatibleVersion is not null ? [LatestCompatibleVersion] : []);
}

public enum SptCompatibility
{
    Incompatible = 0,
    Unknown = 1,
    CompatibleMinor = 2,
    CompatibleExact = 3
}

public sealed record ForgeUpdateStatus(
    string Status, // "update" | "up_to_date" | "blocked" | "incompatible"
    int ModId,
    string Name,
    string CurrentVersion,
    string LatestVersion,
    string DownloadUrl,
    string DetailUrl,
    string Reason = "",
    string FallbackSptTarget = "");

/// <summary>
/// Queries the public sp-mod.com Forge API (v0) for mod lookup, batched update checks,
/// and streaming archive downloads, with request pacing, Cache-Control caching, and 429/403 circuit breaking.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ForgeClient : IDisposable
{
    public const int EbiFetchForgeModId = 3711;
    private const int BatchSize = 100;
    private const int DetailBatchSize = 50;
    private const int MaxResponseCacheEntries = 256;
    private const int DefaultMaxOriginRequestsPer24Hours = 1200; // Safety margin below Forge's 1500/24h ban limit
    private const long MaxDownloadBytes = 8L * 1024 * 1024 * 1024; // 8 GiB
    private static readonly TimeSpan DefaultApiMinInterval = TimeSpan.FromMilliseconds(1500); // <=40 req/min (below 50/min API limit)
    private static readonly TimeSpan DefaultSiteDownloadMinInterval = TimeSpan.FromSeconds(7); // <=8.5 req/min (below 10/min website limit)
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultResponseCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxResponseCacheTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan DefaultRateLimitBlockDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan DefaultBanBlockDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan DefaultSiteChallengeBlockDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DailyWindow = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly string _apiBaseUrl;
    private readonly string _siteUrl;
    private readonly string? _apiHost;
    private readonly string? _siteHost;
    private readonly HttpClient _apiHttp;
    private readonly HttpClient _dlHttp;
    private readonly bool _ownsHttpClients;
    private readonly TimeSpan _minInterval;
    private readonly TimeSpan _siteDownloadMinInterval;
    private readonly int _maxOriginRequestsPer24Hours;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ILogger<ForgeClient> _logger;

    private readonly SemaphoreSlim _paceGate = new(1, 1);
    private DateTimeOffset _lastRequestUtc = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _siteDownloadGate = new(1, 1);
    private DateTimeOffset _lastSiteDownloadUtc = DateTimeOffset.MinValue;

    private readonly Lock _cacheLock = new();
    private DateTimeOffset _blockedUntilUtc = DateTimeOffset.MinValue;
    private int _blockedStatusCode;
    private DateTimeOffset _siteBlockedUntilUtc = DateTimeOffset.MinValue;
    private string _siteBlockedReason = string.Empty;
    private readonly Queue<DateTimeOffset> _originRequestLog = new();
    private string _cacheKey = string.Empty;
    private DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;
    private Dictionary<string, ForgeUpdateStatus>? _cachedUpdates;
    private readonly Dictionary<string, (byte[] Body, DateTimeOffset ExpiresUtc)> _responseCache = new(StringComparer.Ordinal);

    public ForgeClient(ServerConfigService configService, ILogger<ForgeClient> logger)
        : this(
            configService.Current.ForgeApiBaseUrl,
            configService.Current.ForgeSiteUrl,
            apiHttp: null,
            dlHttp: null,
            minInterval: DefaultApiMinInterval,
            logger: logger,
            siteDownloadMinInterval: DefaultSiteDownloadMinInterval,
            maxOriginRequestsPer24Hours: DefaultMaxOriginRequestsPer24Hours)
    {
    }

    internal ForgeClient(
        string apiBaseUrl,
        string siteUrl,
        HttpClient? apiHttp,
        HttpClient? dlHttp,
        TimeSpan minInterval,
        ILogger<ForgeClient> logger,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? siteDownloadMinInterval = null,
        int maxOriginRequestsPer24Hours = DefaultMaxOriginRequestsPer24Hours)
    {
        _apiBaseUrl = apiBaseUrl.TrimEnd('/');
        _siteUrl = siteUrl.TrimEnd('/');
        _apiHost = Uri.TryCreate(_apiBaseUrl, UriKind.Absolute, out var apiUri) ? apiUri.Host.ToLowerInvariant() : null;
        _siteHost = Uri.TryCreate(_siteUrl, UriKind.Absolute, out var siteUri) ? siteUri.Host.ToLowerInvariant() : null;
        _minInterval = minInterval;
        _siteDownloadMinInterval = siteDownloadMinInterval ?? (minInterval == TimeSpan.Zero ? TimeSpan.Zero : DefaultSiteDownloadMinInterval);
        _maxOriginRequestsPer24Hours = maxOriginRequestsPer24Hours;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _logger = logger;

        if (apiHttp is null)
        {
            _apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _dlHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttpClients = true;
        }
        else
        {
            _apiHttp = apiHttp;
            _dlHttp = dlHttp ?? apiHttp;
            _ownsHttpClients = false;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClients)
        {
            _apiHttp.Dispose();
            _dlHttp.Dispose();
        }
        _paceGate.Dispose();
        _siteDownloadGate.Dispose();
    }

    /// <summary>
    /// Extracts a numeric Forge mod ID from a sp-mod.com URL, legacy forge.sp-tarkov.com URL, or bare ID.
    /// </summary>
    public static bool TryParseModId(string? input, out int modId)
    {
        modId = 0;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string trimmed = input.Trim();
        if (int.TryParse(trimmed, out int bareId) && bareId > 0)
        {
            modId = bareId;
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host != "sp-mod.com" && !host.EndsWith(".sp-mod.com", StringComparison.Ordinal) &&
            host != "forge.sp-tarkov.com")
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("mod", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("mods", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = segments[i + 1];
                if (candidate.Equals("download", StringComparison.OrdinalIgnoreCase) && i + 2 < segments.Length)
                {
                    candidate = segments[i + 2];
                }

                if (int.TryParse(candidate, out int parsed) && parsed > 0)
                {
                    modId = parsed;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts a numeric Forge addon ID from a sp-mod.com/addon/{id} URL or canonical "addon-{id}" key.
    /// </summary>
    public static bool TryParseAddonId(string? input, out int addonId)
    {
        addonId = 0;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string trimmed = input.Trim();
        if (trimmed.StartsWith("addon-", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(trimmed["addon-".Length..], out int prefixedId) && prefixedId > 0)
        {
            addonId = prefixedId;
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host != "sp-mod.com" && !host.EndsWith(".sp-mod.com", StringComparison.Ordinal) &&
            host != "forge.sp-tarkov.com")
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("addon", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("addons", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = segments[i + 1];
                if (candidate.Equals("download", StringComparison.OrdinalIgnoreCase) && i + 2 < segments.Length)
                {
                    candidate = segments[i + 2];
                }

                if (int.TryParse(candidate, out int parsed) && parsed > 0)
                {
                    addonId = parsed;
                    return true;
                }
            }
        }

        return false;
    }

    public static bool TryParseForgeResource(string? input, out int id, out bool isAddon)
    {
        if (TryParseAddonId(input, out id))
        {
            isAddon = true;
            return true;
        }

        isAddon = false;
        return TryParseModId(input, out id);
    }

    public string? ActiveRateLimitWarning
    {
        get
        {
            var now = _utcNow();
            lock (_cacheLock)
            {
                var remaining = _blockedUntilUtc - now;
                if (remaining > TimeSpan.Zero)
                {
                    int mins = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
                    return $"Forge API rate-limited (HTTP {_blockedStatusCode}); remaining lookups paused (~{mins}m).";
                }

                var siteRemaining = _siteBlockedUntilUtc - now;
                if (siteRemaining > TimeSpan.Zero)
                {
                    int mins = Math.Max(1, (int)Math.Ceiling(siteRemaining.TotalMinutes));
                    return $"Forge website downloads paused ({_siteBlockedReason}); retry in ~{mins}m.";
                }

                PruneOriginRequestLogLocked(now);
                if (_maxOriginRequestsPer24Hours > 0 && _originRequestLog.Count >= _maxOriginRequestsPer24Hours)
                {
                    var resetIn = (_originRequestLog.Peek() + DailyWindow) - now;
                    int mins = Math.Max(1, (int)Math.Ceiling(resetIn.TotalMinutes));
                    return $"Forge API daily safety budget reached ({_originRequestLog.Count}/{_maxOriginRequestsPer24Hours} origin requests/24h); paused (~{mins}m) to avoid an IP ban.";
                }
            }

            return null;
        }
    }

    public async Task<ForgeModInfo> GetModAsync(int modId, CancellationToken cancellationToken = default)
    {
        var env = await GetJsonAsync<ApiEnvelope<RawMod>>($"/mod/{modId}?include=versions", cancellationToken);
        if (env is null || !env.Success || env.Data is null || env.Data.Id <= 0)
        {
            throw new InvalidOperationException(env?.Message ?? $"Mod {modId} was not found on Forge.");
        }

        return MapRawMod(env.Data, isAddon: false);
    }

    public async Task<ForgeModInfo> GetAddonAsync(int addonId, CancellationToken cancellationToken = default)
    {
        var env = await GetJsonAsync<ApiEnvelope<RawMod>>($"/addon/{addonId}?include=versions", cancellationToken);
        if (env is null || !env.Success || env.Data is null || env.Data.Id <= 0)
        {
            throw new InvalidOperationException(env?.Message ?? $"Addon {addonId} was not found on Forge.");
        }

        return MapRawMod(env.Data, isAddon: true);
    }

    public async Task<IReadOnlyList<ForgeModInfo>> GetAddonsForModAsync(int modId, CancellationToken cancellationToken = default)
    {
        var env = await GetJsonAsync<ApiEnvelope<List<RawMod>>>(
            $"/addons?filter%5Bmod_id%5D={modId}&include=versions",
            cancellationToken);
        if (env is null || !env.Success || env.Data is null)
        {
            return [];
        }

        return env.Data
            .Where(a => a.Id > 0)
            .Select(a => MapRawMod(a, isAddon: true))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<ForgeDependencyInfo>> GetDependenciesAsync(
        int modId,
        string version,
        string sptVersion,
        CancellationToken cancellationToken = default)
    {
        if (modId <= 0 || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(sptVersion))
        {
            return [];
        }

        string query = $"/mods/dependencies?mods={modId}:{Uri.EscapeDataString(version.Trim())}&spt_version={Uri.EscapeDataString(sptVersion.Trim())}";
        var env = await GetJsonAsync<ApiEnvelope<Dictionary<string, List<RawDependency>>>>(query, cancellationToken);
        if (env is null || !env.Success || env.Data is null || env.Data.Count == 0)
        {
            return [];
        }

        string key = $"{modId}:{version.Trim()}";
        if (!env.Data.TryGetValue(key, out var rawList) || rawList is null)
        {
            rawList = env.Data.Values.FirstOrDefault();
        }
        if (rawList is null || rawList.Count == 0)
        {
            return [];
        }

        var flattened = new List<ForgeDependencyInfo>();
        var visited = new HashSet<int> { modId };
        FlattenDependencies(rawList, visited, flattened, sptVersion);
        return flattened;
    }

    private void FlattenDependencies(
        IReadOnlyList<RawDependency> nodes,
        HashSet<int> visited,
        List<ForgeDependencyInfo> output,
        string sptVersion)
    {
        foreach (var node in nodes)
        {
            if (node.Id <= 0)
            {
                continue;
            }

            if (node.Dependencies is { Count: > 0 })
            {
                FlattenDependencies(node.Dependencies, visited, output, sptVersion);
            }

            if (!visited.Add(node.Id))
            {
                continue;
            }

            string slug = node.Slug ?? string.Empty;
            string detailUrl = $"{_siteUrl}/mod/{node.Id}/{slug}".TrimEnd('/');
            ForgeModVersion? latest = null;
            if (node.LatestCompatibleVersion is { } v && !string.IsNullOrWhiteSpace(v.Version))
            {
                var mapped = ExpandRawVersion(v, "mod", node.Id, slug).ToList();
                latest = SelectBestVersion(mapped, sptVersion);
            }

            output.Add(new ForgeDependencyInfo(
                node.Id,
                node.Guid ?? string.Empty,
                node.Name ?? $"Mod {node.Id}",
                slug,
                detailUrl,
                latest,
                node.Conflict));
        }
    }

    private ForgeModInfo MapRawMod(RawMod raw, bool isAddon)
    {
        string kind = isAddon ? "addon" : "mod";
        string detailUrl = !string.IsNullOrWhiteSpace(raw.DetailUrl)
            ? raw.DetailUrl
            : $"{_siteUrl}/{kind}/{raw.Id}/{raw.Slug}";

        var versions = (raw.Versions ?? [])
            .SelectMany(v => ExpandRawVersion(v, kind, raw.Id, raw.Slug ?? string.Empty))
            .OrderByDescending(v => v.Version, VersionComparer.Instance)
            .ThenByDescending(v => v.PublishedAt, StringComparer.Ordinal)
            .ThenByDescending(v => v.Id)
            .ToList();

        return new ForgeModInfo(
            raw.Id,
            raw.Guid ?? string.Empty,
            raw.Name ?? $"{(isAddon ? "Addon" : "Mod")} {raw.Id}",
            raw.Slug ?? string.Empty,
            raw.Teaser ?? string.Empty,
            detailUrl,
            versions,
            IsAddon: isAddon,
            ParentModId: isAddon ? raw.ModId : null);
    }

    private IEnumerable<ForgeModVersion> ExpandRawVersion(RawModVersion v, string kind, int resourceId, string slug)
    {
        string parentConstraint = !string.IsNullOrWhiteSpace(v.SptVersionConstraint)
            ? v.SptVersionConstraint
            : (!string.IsNullOrWhiteSpace(v.ModVersionConstraint) ? $"Mod {v.ModVersionConstraint}" : string.Empty);
        string fallbackLink = !string.IsNullOrWhiteSpace(v.Link)
            ? v.Link
            : $"{_siteUrl}/{kind}/download/{resourceId}/{slug}/{v.Version}";

        if (v.Builds is { Count: > 0 })
        {
            bool singleBuild = v.Builds.Count == 1;
            foreach (var b in v.Builds)
            {
                yield return new ForgeModVersion(
                    b.Id > 0 ? b.Id : v.Id,
                    v.Version ?? string.Empty,
                    !string.IsNullOrWhiteSpace(b.Link) ? b.Link : fallbackLink,
                    b.ContentLength ?? v.ContentLength ?? 0,
                    !string.IsNullOrWhiteSpace(b.SptVersionConstraint) ? b.SptVersionConstraint : parentConstraint,
                    v.FikaCompatibility ?? string.Empty,
                    singleBuild ? (v.SptVersions ?? []) : [],
                    v.PublishedAt ?? string.Empty);
            }

            yield break;
        }

        yield return new ForgeModVersion(
            v.Id,
            v.Version ?? string.Empty,
            fallbackLink,
            v.ContentLength ?? 0,
            parentConstraint,
            v.FikaCompatibility ?? string.Empty,
            v.SptVersions ?? [],
            v.PublishedAt ?? string.Empty);
    }

    public async Task<Dictionary<string, ForgeUpdateStatus>> CheckUpdatesAsync(
        IReadOnlyDictionary<string, ModEntry> mods,
        string sptVersion,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, ForgeUpdateStatus>(StringComparer.OrdinalIgnoreCase);
        if (mods.Count == 0 || string.IsNullOrWhiteSpace(sptVersion))
        {
            return results;
        }

        var checkItems = new List<(string ModKey, int ForgeId, string Version)>();
        var addonItems = new List<(string ModKey, int AddonId, string Version)>();
        foreach (var (key, mod) in mods)
        {
            if (string.IsNullOrWhiteSpace(mod.Version))
            {
                continue;
            }

            if (TryParseAddonId(mod.ForgeUrl, out int addonId) || TryParseAddonId(key, out addonId))
            {
                addonItems.Add((key, addonId, mod.Version.Trim()));
                continue;
            }

            int forgeId = mod.ForgeId ?? (TryParseModId(mod.ForgeUrl, out int parsed) ? parsed : 0);
            if (forgeId > 0)
            {
                checkItems.Add((key, forgeId, mod.Version.Trim()));
            }
        }

        if (checkItems.Count == 0 && addonItems.Count == 0)
        {
            return results;
        }

        string cacheKey = sptVersion.Trim() + "|" + string.Join(
            ";",
            checkItems.Select(i => (Key: i.ModKey, Token: $"{i.ModKey}={i.ForgeId}:{i.Version}"))
                .Concat(addonItems.Select(a => (Key: a.ModKey, Token: $"{a.ModKey}=addon-{a.AddonId}:{a.Version}")))
                .OrderBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
                .Select(i => i.Token));

        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_cachedUpdates is not null &&
                    _cacheKey == cacheKey &&
                    _utcNow() - _cachedAtUtc < CacheTtl)
                {
                    return new Dictionary<string, ForgeUpdateStatus>(_cachedUpdates, StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        // Sort deterministically by ForgeId so Cloudflare caches the exact same query URL as a HIT.
        checkItems.Sort((a, b) => a.ForgeId != b.ForgeId
            ? a.ForgeId.CompareTo(b.ForgeId)
            : StringComparer.Ordinal.Compare(a.Version, b.Version));

        var keysByForgeId = checkItems
            .GroupBy(i => i.ForgeId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.ModKey).ToList());

        for (int start = 0; start < checkItems.Count; start += BatchSize)
        {
            var batch = checkItems.Skip(start).Take(BatchSize).ToList();
            string modsParam = string.Join(",", batch.Select(b => $"{b.ForgeId}:{b.Version}"));
            string query = $"/mods/updates?mods={Uri.EscapeDataString(modsParam)}&spt_version={Uri.EscapeDataString(sptVersion.Trim())}";

            var env = await GetJsonAsync<ApiEnvelope<UpdatesData>>(query, cancellationToken, bypassCache: forceRefresh);
            if (env is null || !env.Success || env.Data is null)
            {
                throw new InvalidOperationException(env?.Message ?? "Forge update check returned an error.");
            }

            void Assign(int modId, ForgeUpdateStatus status)
            {
                if (!keysByForgeId.TryGetValue(modId, out var keys))
                {
                    return;
                }

                foreach (string k in keys)
                {
                    results[k] = status;
                }
            }

            foreach (var u in env.Data.Updates ?? [])
            {
                if (u.CurrentVersion is null || u.RecommendedVersion is null)
                {
                    continue;
                }

                var cur = u.CurrentVersion;
                var rec = u.RecommendedVersion;
                string dl = !string.IsNullOrWhiteSpace(rec.Link)
                    ? rec.Link
                    : $"{_siteUrl}/mod/download/{cur.ModId}/{cur.Slug}/{rec.Version}";
                string detail = $"{_siteUrl}/mod/{cur.ModId}/{cur.Slug}";

                Assign(cur.ModId, new ForgeUpdateStatus(
                    "update", cur.ModId, cur.Name ?? string.Empty, cur.Version ?? string.Empty,
                    rec.Version ?? string.Empty, dl, detail, u.UpdateReason ?? string.Empty));
            }

            foreach (var ok in env.Data.UpToDate ?? [])
            {
                Assign(ok.ModId, new ForgeUpdateStatus(
                    "up_to_date", ok.ModId, ok.Name ?? string.Empty, ok.Version ?? string.Empty,
                    ok.Version ?? string.Empty, string.Empty, $"{_siteUrl}/mod/{ok.ModId}/{ok.Slug}"));
            }

            foreach (var b in env.Data.BlockedUpdates ?? [])
            {
                if (b.CurrentVersion is null)
                {
                    continue;
                }

                var cur = b.CurrentVersion;
                string latestVer = b.LatestVersion?.Version ?? string.Empty;
                string dl = !string.IsNullOrWhiteSpace(b.LatestVersion?.Link)
                    ? b.LatestVersion.Link
                    : (!string.IsNullOrWhiteSpace(latestVer) && !string.IsNullOrWhiteSpace(cur.Slug)
                        ? $"{_siteUrl}/mod/download/{cur.ModId}/{cur.Slug}/{latestVer}"
                        : string.Empty);

                Assign(cur.ModId, new ForgeUpdateStatus(
                    "blocked", cur.ModId, cur.Name ?? string.Empty, cur.Version ?? string.Empty,
                    latestVer, dl,
                    $"{_siteUrl}/mod/{cur.ModId}/{cur.Slug}", FormatBlockedReason(b)));
            }

            foreach (var inc in env.Data.Incompatible ?? [])
            {
                Assign(inc.ModId, new ForgeUpdateStatus(
                    "incompatible", inc.ModId, inc.Name ?? string.Empty, inc.Version ?? string.Empty,
                    inc.LatestCompatible?.Version ?? string.Empty, inc.LatestCompatible?.Link ?? string.Empty,
                    $"{_siteUrl}/mod/{inc.ModId}/{inc.Slug}", inc.Reason ?? string.Empty));
            }
        }

        await ResolveSameMinorFallbacksAsync(sptVersion, results, cancellationToken);
        await EnrichMissingDependencyBlocksAsync(mods, sptVersion, results, cancellationToken);

        foreach (var group in addonItems.GroupBy(a => a.AddonId))
        {
            if (IsRateLimitBlocked(out _))
            {
                break;
            }

            try
            {
                var addon = await GetAddonAsync(group.Key, cancellationToken);
                var latest = SelectBestVersion(addon.Versions, sptVersion);
                if (latest is null)
                {
                    continue;
                }

                foreach (var (modKey, _, currentVer) in group)
                {
                    bool upToDate = VersionComparer.Instance.Compare(currentVer, latest.Version) >= 0;
                    results[modKey] = new ForgeUpdateStatus(
                        upToDate ? "up_to_date" : "update",
                        addon.Id,
                        addon.Name,
                        currentVer,
                        latest.Version,
                        upToDate ? string.Empty : latest.DownloadUrl,
                        addon.DetailUrl);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EbiFetch: addon update check failed for Forge addon {AddonId}.", group.Key);
            }
        }

        if (!IsRateLimitBlocked(out _))
        {
            lock (_cacheLock)
            {
                _cacheKey = cacheKey;
                _cachedAtUtc = _utcNow();
                _cachedUpdates = new Dictionary<string, ForgeUpdateStatus>(results, StringComparer.OrdinalIgnoreCase);
            }
        }

        return results;
    }

    public void InvalidateUpdateCache()
    {
        lock (_cacheLock)
        {
            _cachedUpdates = null;
            _cacheKey = string.Empty;
        }
    }

    /// <summary>
    /// Streams a Forge mod archive download into a unique folder inside <paramref name="stagingRoot"/>.
    /// </summary>
    public async Task<string> DownloadArchiveAsync(
        string downloadUrl,
        string stagingRoot,
        CancellationToken cancellationToken = default,
        IProgress<(long BytesDownloaded, long? TotalBytes)>? progress = null)
    {
        if (!Uri.TryCreate(downloadUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             !(uri.Scheme == Uri.UriSchemeHttp && (uri.Host is "127.0.0.1" or "localhost"))))
        {
            throw new ArgumentException($"Refusing invalid or insecure download URL '{downloadUrl}'.", nameof(downloadUrl));
        }

        bool isForgeSite = IsForgeSiteUri(uri);
        if (isForgeSite)
        {
            if (IsSiteDownloadBlocked(out var siteBlockedEx))
            {
                throw siteBlockedEx!;
            }

            await WaitSiteDownloadTurnAsync(cancellationToken);

            if (IsSiteDownloadBlocked(out var siteBlockedAfterWait))
            {
                throw siteBlockedAfterWait!;
            }
        }

        var sw = Stopwatch.StartNew();
        _logger.LogInformation("EbiFetch: starting Forge download from {Url}", uri);

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd("EbiFetch/2.0.6");

        using var resp = await _dlHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (isForgeSite)
        {
            bool isCfChallenge = resp.Headers.Contains("cf-mitigated") ||
                string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);

            if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden || isCfChallenge)
            {
                var delay = TripSiteDownloadBreaker(resp.StatusCode, resp.Headers.RetryAfter, isCfChallenge);
                string kind = isCfChallenge ? "Cloudflare challenge" : $"HTTP {(int)resp.StatusCode}";
                throw new HttpRequestException(
                    $"Forge website returned {kind} while downloading; pausing Forge site downloads for {(int)Math.Ceiling(delay.TotalSeconds)}s.");
            }
        }

        resp.EnsureSuccessStatusCode();

        // Guard against an HTTPS -> HTTP redirect downgrade to an external host.
        if (resp.RequestMessage?.RequestUri is { } finalUri &&
            finalUri.Scheme != Uri.UriSchemeHttps &&
            !(finalUri.Scheme == Uri.UriSchemeHttp && (finalUri.Host is "127.0.0.1" or "localhost")))
        {
            throw new InvalidOperationException($"Refusing insecure redirect target '{finalUri}'.");
        }

        long? totalBytes = resp.Content.Headers.ContentLength;
        string fileName = ResolveArchiveFileName(resp);
        string subDir = Path.Combine(stagingRoot, $"forge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(subDir);
        string destPath = Path.Combine(subDir, fileName);

        try
        {
            await using var src = await resp.Content.ReadAsStreamAsync(cancellationToken);
            await using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            var buffer = new byte[81920];
            long total = 0;
            long lastUiMs = -1000;
            long lastLogMs = 0;
            int read;
            progress?.Report((0, totalBytes));

            while ((read = await src.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > MaxDownloadBytes)
                {
                    throw new InvalidDataException("Downloaded archive exceeded 8 GiB safety ceiling.");
                }

                await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                long elapsedMs = sw.ElapsedMilliseconds;
                if (elapsedMs - lastUiMs >= 250)
                {
                    lastUiMs = elapsedMs;
                    progress?.Report((total, totalBytes));
                }

                if (elapsedMs - lastLogMs >= 5000)
                {
                    lastLogMs = elapsedMs;
                    if (totalBytes is > 0)
                    {
                        double pct = total * 100.0 / totalBytes.Value;
                        _logger.LogInformation(
                            "EbiFetch: downloading '{File}' — {Done:F1} / {Total:F1} MiB ({Pct:F0}%)",
                            fileName, total / (1024.0 * 1024.0), totalBytes.Value / (1024.0 * 1024.0), pct);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "EbiFetch: downloading '{File}' — {Done:F1} MiB",
                            fileName, total / (1024.0 * 1024.0));
                    }
                }
            }

            progress?.Report((total, totalBytes ?? total));
            _logger.LogInformation(
                "EbiFetch: downloaded '{File}' ({Size:F1} MiB) in {Sec:F1}s",
                fileName, total / (1024.0 * 1024.0), sw.Elapsed.TotalSeconds);
            return destPath;
        }
        catch
        {
            try { Directory.Delete(subDir, recursive: true); } catch { /* ignore */ }
            throw;
        }
    }

    private async Task ResolveSameMinorFallbacksAsync(
        string sptVersion,
        Dictionary<string, ForgeUpdateStatus> results,
        CancellationToken cancellationToken)
    {
        if (!TryParseMajorMinor(sptVersion, out int major, out int minor))
        {
            return;
        }

        string minorPrefix = $"{major}.{minor}.";
        var candidates = results
            .Where(kv => kv.Value.Status == "incompatible" &&
                         kv.Value.ModId > 0 &&
                         kv.Value.Reason.Equals("no_version_for_spt", StringComparison.OrdinalIgnoreCase))
            .GroupBy(kv => kv.Value.ModId)
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        var fetched = await GetModsBatchAsync(candidates.Select(g => g.Key), cancellationToken);
        foreach (var group in candidates)
        {
            if (!fetched.TryGetValue(group.Key, out var info))
            {
                continue;
            }

            var best = info.Versions
                .Select(v => (Version: v, Target: FindSameMinorTarget(v, minorPrefix, $"{major}.{minor}")))
                .Where(x => !string.IsNullOrEmpty(x.Target))
                .OrderByDescending(x => x.Version.Version, VersionComparer.Instance)
                .FirstOrDefault();

            if (best.Version is null)
            {
                continue;
            }

            foreach (var (key, current) in group)
            {
                bool upToDate = VersionComparer.Instance.Compare(current.CurrentVersion, best.Version.Version) >= 0;
                results[key] = current with
                {
                    Status = upToDate ? "up_to_date" : "update",
                    LatestVersion = best.Version.Version,
                    DownloadUrl = upToDate ? string.Empty : best.Version.DownloadUrl,
                    DetailUrl = string.IsNullOrEmpty(current.DetailUrl) ? info.DetailUrl : current.DetailUrl,
                    Reason = string.Empty,
                    FallbackSptTarget = best.Target
                };
            }
        }
    }

    private async Task<Dictionary<int, ForgeModInfo>> GetModsBatchAsync(
        IEnumerable<int> modIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, ForgeModInfo>();
        var ids = modIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToList();
        if (ids.Count == 0)
        {
            return result;
        }

        if (ids.Count == 1)
        {
            try
            {
                var single = await GetModAsync(ids[0], cancellationToken);
                result[single.Id] = single;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EbiFetch: minor-series fallback lookup failed for Forge mod {ModId}.", ids[0]);
            }

            return result;
        }

        for (int start = 0; start < ids.Count; start += DetailBatchSize)
        {
            if (IsRateLimitBlocked(out _))
            {
                break;
            }

            var batch = ids.Skip(start).Take(DetailBatchSize).ToList();
            try
            {
                string idList = string.Join(",", batch);
                var env = await GetJsonAsync<ApiEnvelope<List<RawMod>>>(
                    $"/mods?filter%5Bid%5D={Uri.EscapeDataString(idList)}&include=versions&per_page={DetailBatchSize}",
                    cancellationToken);
                if (env is not { Success: true, Data: not null })
                {
                    continue;
                }

                foreach (var raw in env.Data)
                {
                    if (raw.Id > 0)
                    {
                        result[raw.Id] = MapRawMod(raw, isAddon: false);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EbiFetch: batched fallback lookup failed for {Count} Forge mod(s).", batch.Count);
            }
        }

        return result;
    }

    private async Task<T?> GetJsonAsync<T>(string relativePath, CancellationToken cancellationToken, bool bypassCache = false)
    {
        if (!bypassCache && TryGetCachedResponse(relativePath, out byte[] cachedBody))
        {
            return JsonSerializer.Deserialize<T>(cachedBody, JsonOptions);
        }

        if (IsRateLimitBlocked(out var blockedEx))
        {
            throw blockedEx!;
        }

        await WaitTurnAsync(cancellationToken);

        // Recheck cooldown after pacing so queued calls never dispatch once another request trips the breaker.
        if (IsRateLimitBlocked(out var blockedAfterWait))
        {
            throw blockedAfterWait!;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, _apiBaseUrl + relativePath);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("EbiFetch/2.0.6");

        using var resp = await _apiHttp.SendAsync(req, cancellationToken);

        // sp-mod.com blocks for 1h on 429 (>50 req/min) and 24h (then 7d) on 403 (>1500 origin req/24h); never retry.
        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
        {
            var delay = TripCircuitBreaker(resp.StatusCode, resp.Headers.RetryAfter);
            throw new HttpRequestException(
                $"Forge API returned HTTP {(int)resp.StatusCode}; pausing Forge requests for {(int)Math.Ceiling(delay.TotalSeconds)}s.");
        }

        if (!IsCloudflareCacheHit(resp))
        {
            RecordOriginRequest(_utcNow());
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Forge API returned HTTP {(int)resp.StatusCode}.");
        }

        byte[] body = await resp.Content.ReadAsByteArrayAsync(cancellationToken);
        var ttl = ResolveResponseCacheTtl(resp.Headers.CacheControl);
        if (ttl > TimeSpan.Zero)
        {
            StoreCachedResponse(relativePath, body, ttl);
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private async Task WaitTurnAsync(CancellationToken cancellationToken)
    {
        TimeSpan wait;
        await _paceGate.WaitAsync(cancellationToken);
        try
        {
            var now = _utcNow();
            var next = _lastRequestUtc + _minInterval;
            wait = next > now ? next - now : TimeSpan.Zero;
            _lastRequestUtc = now + wait;
        }
        finally
        {
            _paceGate.Release();
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }
    }

    private async Task WaitSiteDownloadTurnAsync(CancellationToken cancellationToken)
    {
        if (_siteDownloadMinInterval <= TimeSpan.Zero)
        {
            return;
        }

        TimeSpan wait;
        await _siteDownloadGate.WaitAsync(cancellationToken);
        try
        {
            var now = _utcNow();
            var next = _lastSiteDownloadUtc + _siteDownloadMinInterval;
            wait = next > now ? next - now : TimeSpan.Zero;
            _lastSiteDownloadUtc = now + wait;
        }
        finally
        {
            _siteDownloadGate.Release();
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }
    }

    private bool IsForgeSiteUri(Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        if (host is "127.0.0.1" or "localhost")
        {
            return false;
        }

        if (host == "sp-mod.com" || host.EndsWith(".sp-mod.com", StringComparison.Ordinal) ||
            host == "forge.sp-tarkov.com")
        {
            return true;
        }

        if (!string.IsNullOrEmpty(_siteHost) &&
            (host == _siteHost || host.EndsWith("." + _siteHost, StringComparison.Ordinal)))
        {
            return true;
        }

        return !string.IsNullOrEmpty(_apiHost) &&
               (host == _apiHost || host.EndsWith("." + _apiHost, StringComparison.Ordinal));
    }

    private static bool IsCloudflareCacheHit(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("cf-cache-status", out var values))
        {
            return false;
        }

        foreach (string v in values)
        {
            if (string.Equals(v.Trim(), "HIT", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void RecordOriginRequest(DateTimeOffset nowUtc)
    {
        if (_maxOriginRequestsPer24Hours <= 0)
        {
            return;
        }

        lock (_cacheLock)
        {
            PruneOriginRequestLogLocked(nowUtc);
            _originRequestLog.Enqueue(nowUtc);
        }
    }

    private void PruneOriginRequestLogLocked(DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc - DailyWindow;
        while (_originRequestLog.Count > 0 && _originRequestLog.Peek() <= cutoff)
        {
            _originRequestLog.Dequeue();
        }
    }

    private bool IsRateLimitBlocked(out HttpRequestException? error)
    {
        var now = _utcNow();
        lock (_cacheLock)
        {
            var remaining = _blockedUntilUtc - now;
            if (remaining > TimeSpan.Zero)
            {
                error = new HttpRequestException(
                    $"Forge API paused after HTTP {_blockedStatusCode}; retry in {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}s.");
                return true;
            }

            PruneOriginRequestLogLocked(now);
            if (_maxOriginRequestsPer24Hours > 0 && _originRequestLog.Count >= _maxOriginRequestsPer24Hours)
            {
                var resetIn = (_originRequestLog.Peek() + DailyWindow) - now;
                error = new HttpRequestException(
                    $"Forge API paused: local 24h safety budget reached ({_originRequestLog.Count}/{_maxOriginRequestsPer24Hours} origin requests); retry in {Math.Max(1, (int)Math.Ceiling(resetIn.TotalSeconds))}s.");
                return true;
            }
        }

        error = null;
        return false;
    }

    private bool IsSiteDownloadBlocked(out HttpRequestException? error)
    {
        lock (_cacheLock)
        {
            var remaining = _siteBlockedUntilUtc - _utcNow();
            if (remaining > TimeSpan.Zero)
            {
                error = new HttpRequestException(
                    $"Forge website downloads paused ({_siteBlockedReason}); retry in {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}s.");
                return true;
            }
        }

        error = null;
        return false;
    }

    private TimeSpan TripCircuitBreaker(HttpStatusCode statusCode, RetryConditionHeaderValue? retryAfter)
    {
        var delay = ParseBlockDuration(statusCode, retryAfter, _utcNow());
        var until = _utcNow() + delay;
        lock (_cacheLock)
        {
            if (until > _blockedUntilUtc)
            {
                _blockedUntilUtc = until;
                _blockedStatusCode = (int)statusCode;
            }
        }

        _logger.LogWarning(
            "EbiFetch: Forge API returned HTTP {StatusCode}; pausing further Forge API requests for {Seconds}s.",
            (int)statusCode, (int)Math.Ceiling(delay.TotalSeconds));
        return delay;
    }

    private TimeSpan TripSiteDownloadBreaker(HttpStatusCode statusCode, RetryConditionHeaderValue? retryAfter, bool isCfChallenge)
    {
        TimeSpan delay = isCfChallenge
            ? DefaultSiteChallengeBlockDuration
            : ParseBlockDuration(statusCode, retryAfter, _utcNow());
        string reason = isCfChallenge ? "Cloudflare challenge" : $"HTTP {(int)statusCode}";
        var until = _utcNow() + delay;
        lock (_cacheLock)
        {
            if (until > _siteBlockedUntilUtc)
            {
                _siteBlockedUntilUtc = until;
                _siteBlockedReason = reason;
            }
        }

        _logger.LogWarning(
            "EbiFetch: Forge website returned {Reason}; pausing further Forge website downloads for {Seconds}s.",
            reason, (int)Math.Ceiling(delay.TotalSeconds));
        return delay;
    }

    private static TimeSpan ParseBlockDuration(HttpStatusCode statusCode, RetryConditionHeaderValue? header, DateTimeOffset nowUtc)
    {
        if (statusCode == HttpStatusCode.Forbidden)
        {
            return DefaultBanBlockDuration;
        }

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            if (header?.Delta is { TotalSeconds: > 0 } delta)
            {
                return delta > DefaultBanBlockDuration ? DefaultBanBlockDuration : delta;
            }

            if (header?.Date is { } date)
            {
                var diff = date - nowUtc;
                if (diff > TimeSpan.Zero)
                {
                    return diff > DefaultBanBlockDuration ? DefaultBanBlockDuration : diff;
                }
            }
        }

        return DefaultRateLimitBlockDuration;
    }

    private static TimeSpan ResolveResponseCacheTtl(CacheControlHeaderValue? cacheControl)
    {
        if (cacheControl is null)
        {
            return DefaultResponseCacheTtl;
        }

        if (cacheControl.NoStore || cacheControl.NoCache)
        {
            return TimeSpan.Zero;
        }

        if (cacheControl.MaxAge is { } maxAge)
        {
            if (maxAge <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return maxAge > MaxResponseCacheTtl ? MaxResponseCacheTtl : maxAge;
        }

        return DefaultResponseCacheTtl;
    }

    private bool TryGetCachedResponse(string key, out byte[] body)
    {
        var now = _utcNow();
        lock (_cacheLock)
        {
            if (_responseCache.TryGetValue(key, out var entry))
            {
                if (now < entry.ExpiresUtc)
                {
                    body = entry.Body;
                    return true;
                }

                _responseCache.Remove(key);
            }
        }

        body = [];
        return false;
    }

    private void StoreCachedResponse(string key, byte[] body, TimeSpan ttl)
    {
        var now = _utcNow();
        var expires = now + ttl;
        lock (_cacheLock)
        {
            if (!_responseCache.ContainsKey(key) && _responseCache.Count >= MaxResponseCacheEntries)
            {
                foreach (var expiredKey in _responseCache.Where(kv => now >= kv.Value.ExpiresUtc).Select(kv => kv.Key).ToList())
                {
                    _responseCache.Remove(expiredKey);
                }

                if (_responseCache.Count >= MaxResponseCacheEntries)
                {
                    string oldestKey = _responseCache.OrderBy(kv => kv.Value.ExpiresUtc).First().Key;
                    _responseCache.Remove(oldestKey);
                }
            }

            _responseCache[key] = (body, expires);
        }
    }

    private static string ResolveArchiveFileName(HttpResponseMessage resp)
    {
        string? raw = resp.Content.Headers.ContentDisposition?.FileNameStar
                      ?? resp.Content.Headers.ContentDisposition?.FileName
                      ?? resp.RequestMessage?.RequestUri?.AbsolutePath;

        if (!string.IsNullOrWhiteSpace(raw))
        {
            string name = Path.GetFileName(raw.Trim('"', ' ').Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(name) && ArchiveNormalizer.IsSupportedArchive(name))
            {
                return name;
            }
        }

        return "mod-archive.zip";
    }

    /// <summary>
    /// Selects the best Forge release for the running SPT server version, filtering incompatible
    /// builds out of automatic selection before ranking by compatibility, version, date, and build ID.
    /// When <paramref name="requireCompatible"/> is true, unknown/unparseable constraints are also excluded.
    /// </summary>
    public static ForgeModVersion? SelectBestVersion(
        IReadOnlyList<ForgeModVersion> versions,
        string? serverSptVersion,
        string? preferredVersion = null,
        bool requireCompatible = false)
    {
        if (versions.Count == 0)
        {
            return null;
        }

        var minCompat = requireCompatible ? SptCompatibility.CompatibleMinor : SptCompatibility.Unknown;
        var eligible = versions
            .Select(v => (Version: v, Compat: EvaluateSptCompatibility(v, serverSptVersion)))
            .Where(x => x.Compat >= minCompat)
            .OrderByDescending(x => x.Compat)
            .ThenByDescending(x => x.Version.Version, VersionComparer.Instance)
            .ThenByDescending(x => x.Version.PublishedAt, StringComparer.Ordinal)
            .ThenByDescending(x => x.Version.Id)
            .ToList();

        if (eligible.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredVersion))
        {
            var compatibleExact = eligible.FirstOrDefault(x =>
                x.Compat >= SptCompatibility.CompatibleMinor &&
                x.Version.Version.Equals(preferredVersion, StringComparison.OrdinalIgnoreCase));
            if (compatibleExact.Version is not null)
            {
                return compatibleExact.Version;
            }

            var compatibleBest = eligible.FirstOrDefault(x => x.Compat >= SptCompatibility.CompatibleMinor);
            if (compatibleBest.Version is not null)
            {
                return compatibleBest.Version;
            }

            var anyExact = eligible.FirstOrDefault(x =>
                x.Version.Version.Equals(preferredVersion, StringComparison.OrdinalIgnoreCase));
            if (anyExact.Version is not null)
            {
                return anyExact.Version;
            }
        }

        return eligible[0].Version;
    }

    /// <summary>
    /// Selects a newer EbiFetch self-update release only when it is definitively compatible with
    /// <paramref name="serverSptVersion"/> (unknown/unparseable constraints never authorize self-update).
    /// </summary>
    public static ForgeModVersion? SelectSelfUpdateVersion(
        IReadOnlyList<ForgeModVersion> versions,
        string? serverSptVersion,
        string currentEbiFetchVersion)
    {
        var best = SelectBestVersion(versions, serverSptVersion, requireCompatible: true);
        if (best is null || string.IsNullOrWhiteSpace(best.DownloadUrl))
        {
            return null;
        }

        return VersionComparer.Instance.Compare(best.Version, currentEbiFetchVersion) > 0 ? best : null;
    }

    /// <summary>
    /// Evaluates compatibility of a Forge release/build against <paramref name="serverSptVersion"/>.
    /// Precedence: explicit <see cref="ForgeModVersion.SptVersions"/> takes precedence over
    /// <see cref="ForgeModVersion.SptVersionConstraint"/> when non-empty. Constraints are evaluated as
    /// real semver ranges; missing or unparseable constraints yield <see cref="SptCompatibility.Unknown"/>.
    /// </summary>
    public static SptCompatibility EvaluateSptCompatibility(ForgeModVersion v, string? serverSptVersion)
    {
        if (string.IsNullOrWhiteSpace(serverSptVersion) ||
            !TryParseCoreVersion(serverSptVersion, out int srvMajor, out int srvMinor, out int srvPatch))
        {
            return SptCompatibility.Unknown;
        }

        bool hasExplicitVersions = false;
        var explicitBest = SptCompatibility.Incompatible;
        foreach (string raw in v.SptVersions)
        {
            if (!TryParseCoreVersion(raw, out int m, out int n, out int p))
            {
                continue;
            }

            hasExplicitVersions = true;
            if (m == srvMajor && n == srvMinor && p == srvPatch)
            {
                return SptCompatibility.CompatibleExact;
            }

            if (m == srvMajor && n == srvMinor)
            {
                explicitBest = SptCompatibility.CompatibleMinor;
            }
        }

        if (hasExplicitVersions)
        {
            return explicitBest;
        }

        if (string.IsNullOrWhiteSpace(v.SptVersionConstraint) ||
            v.SptVersionConstraint.StartsWith("Mod ", StringComparison.OrdinalIgnoreCase))
        {
            return SptCompatibility.Unknown;
        }

        if (!TryParseSemverRange(v.SptVersionConstraint, out var range) || range is null)
        {
            return SptCompatibility.Unknown;
        }

        var serverSemVer = new SemanticVersioning.Version(srvMajor, srvMinor, srvPatch);
        if (range.IsSatisfied(serverSemVer))
        {
            return SptCompatibility.CompatibleExact;
        }

        // Check whether the range matches another patch within the same major.minor series (e.g. =5.0.0 on 5.0.1).
        int maxProbePatch = Math.Max(srvPatch + 5, 20);
        for (int p = 0; p <= maxProbePatch; p++)
        {
            if (p == srvPatch) continue;
            if (range.IsSatisfied(new SemanticVersioning.Version(srvMajor, srvMinor, p)))
            {
                return SptCompatibility.CompatibleMinor;
            }
        }

        return SptCompatibility.Incompatible;
    }

    internal static int ScoreSptCompatibility(ForgeModVersion v, string? serverSptVersion) =>
        (int)EvaluateSptCompatibility(v, serverSptVersion);

    private static bool TryParseSemverRange(string rawConstraint, out SemanticVersioning.Range? range)
    {
        range = null;
        string trimmed = rawConstraint.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        try
        {
            range = new SemanticVersioning.Range(trimmed);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseCoreVersion(string raw, out int major, out int minor, out int patch)
    {
        major = minor = patch = 0;
        string s = NormalizeCoreVersion(raw);
        if (s.Length == 0)
        {
            return false;
        }

        var parts = s.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor))
        {
            return false;
        }

        if (parts.Length >= 3 && !int.TryParse(parts[2], out patch))
        {
            return false;
        }

        return major >= 0 && minor >= 0 && patch >= 0;
    }

    private static string NormalizeCoreVersion(string raw)
    {
        string s = raw.Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(['-', '+']);
        return cut >= 0 ? s[..cut] : s;
    }

    private static bool TryParseMajorMinor(string version, out int major, out int minor) =>
        TryParseCoreVersion(version, out major, out minor, out _);

    private static string FindSameMinorTarget(ForgeModVersion v, string minorPrefix, string majorMinor)
    {
        string? best = v.SptVersions
            .Select(s => s.Trim().TrimStart('v', 'V'))
            .Where(s => s.StartsWith(minorPrefix, StringComparison.Ordinal))
            .OrderByDescending(s => s, VersionComparer.Instance)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(best))
        {
            return best;
        }

        if (EvaluateSptCompatibility(v, $"{majorMinor}.0") >= SptCompatibility.CompatibleMinor)
        {
            return v.SptVersionConstraint.Trim();
        }

        return string.Empty;
    }

    internal sealed class VersionComparer : IComparer<string>
    {
        public static readonly VersionComparer Instance = new();

        public int Compare(string? a, string? b)
        {
            var (ac, ap) = Split(a ?? string.Empty);
            var (bc, bp) = Split(b ?? string.Empty);

            int len = Math.Max(ac.Length, bc.Length);
            for (int i = 0; i < len; i++)
            {
                int av = i < ac.Length ? ac[i] : 0;
                int bv = i < bc.Length ? bc[i] : 0;
                if (av != bv)
                {
                    return av.CompareTo(bv);
                }
            }

            if (ap == bp) return 0;
            if (ap.Length == 0) return 1;  // release > prerelease
            if (bp.Length == 0) return -1;
            return string.CompareOrdinal(ap, bp);
        }

        private static (int[] Core, string Pre) Split(string raw)
        {
            string s = raw.Trim().TrimStart('v', 'V');
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s[..plus];

            string pre = string.Empty;
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                pre = s[(dash + 1)..];
                s = s[..dash];
            }

            var nums = new List<int>();
            foreach (string part in s.Split('.'))
            {
                if (!int.TryParse(part, out int n)) break;
                nums.Add(n);
            }

            return (nums.ToArray(), pre);
        }
    }

    // Wire DTOs for sp-mod.com/api/v0
    private sealed class ApiEnvelope<T>
    {
        public bool Success { get; set; }
        public T? Data { get; set; }
        public string? Message { get; set; }
    }

    private sealed class UpdatesData
    {
        public List<RawUpdate>? Updates { get; set; }
        [JsonPropertyName("blocked_updates")] public List<RawBlocked>? BlockedUpdates { get; set; }
        [JsonPropertyName("up_to_date")] public List<RawUpToDate>? UpToDate { get; set; }
        [JsonPropertyName("incompatible_with_spt")] public List<RawIncompatible>? Incompatible { get; set; }
    }

    private sealed class RawUpdate
    {
        [JsonPropertyName("current_version")] public RawVersionInfo? CurrentVersion { get; set; }
        [JsonPropertyName("recommended_version")] public RawVersionInfo? RecommendedVersion { get; set; }
        [JsonPropertyName("update_reason")] public string? UpdateReason { get; set; }
    }

    private async Task EnrichMissingDependencyBlocksAsync(
        IReadOnlyDictionary<string, ModEntry> installedMods,
        string sptVersion,
        Dictionary<string, ForgeUpdateStatus> results,
        CancellationToken cancellationToken)
    {
        var candidates = results
            .Where(kv => kv.Value.Status == "blocked" &&
                         kv.Value.ModId > 0 &&
                         !string.IsNullOrWhiteSpace(kv.Value.LatestVersion) &&
                         string.Equals(kv.Value.Reason, "missing_dependency", StringComparison.OrdinalIgnoreCase))
            .GroupBy(kv => (kv.Value.ModId, kv.Value.LatestVersion))
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        var installedForgeIds = new HashSet<int>();
        foreach (var (key, entry) in installedMods)
        {
            if (entry.ForgeId is > 0) installedForgeIds.Add(entry.ForgeId.Value);
            else if (TryParseModId(entry.ForgeUrl, out int parsedUrlId)) installedForgeIds.Add(parsedUrlId);
            else if (TryParseModId(key, out int parsedKeyId)) installedForgeIds.Add(parsedKeyId);
        }

        var depsByTarget = await GetDependenciesBatchAsync(
            candidates.Select(g => (g.Key.ModId, g.Key.LatestVersion)),
            sptVersion,
            cancellationToken);

        foreach (var group in candidates)
        {
            string targetKey = $"{group.Key.ModId}:{group.Key.LatestVersion.Trim()}";
            if (!depsByTarget.TryGetValue(targetKey, out var deps) || deps.Count == 0)
            {
                continue;
            }

            var notInstalled = deps.Where(d => !installedForgeIds.Contains(d.Id)).ToList();
            var unverifiedOnSpt = deps.Where(d => installedForgeIds.Contains(d.Id) && d.LatestCompatibleVersion is null).ToList();

            string enriched;
            if (notInstalled.Count > 0)
            {
                string list = string.Join(", ", notInstalled.Select(d => $"{d.Name} (#{d.Id})"));
                enriched = $"Missing dependency: {list}";
            }
            else if (unverifiedOnSpt.Count > 0)
            {
                string list = string.Join(", ", unverifiedOnSpt.Select(d => $"{d.Name} (#{d.Id})"));
                enriched = $"Dependency {list} has no version marked compatible with SPT {sptVersion} on Forge — missing_dependency";
            }
            else
            {
                string list = string.Join(", ", deps.Select(d => $"{d.Name} (#{d.Id})"));
                enriched = $"Dependency version constraint mismatch on Forge (check {list}) — missing_dependency";
            }

            foreach (var (modKey, status) in group)
            {
                results[modKey] = status with { Reason = enriched };
            }
        }
    }

    private async Task<Dictionary<string, IReadOnlyList<ForgeDependencyInfo>>> GetDependenciesBatchAsync(
        IEnumerable<(int ModId, string Version)> targets,
        string sptVersion,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyList<ForgeDependencyInfo>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sptVersion))
        {
            return result;
        }

        var items = targets
            .Where(t => t.ModId > 0 && !string.IsNullOrWhiteSpace(t.Version))
            .Select(t => (t.ModId, Version: t.Version.Trim()))
            .Distinct()
            .OrderBy(t => t.ModId)
            .ThenBy(t => t.Version, StringComparer.Ordinal)
            .ToList();

        for (int start = 0; start < items.Count; start += DetailBatchSize)
        {
            if (IsRateLimitBlocked(out _))
            {
                break;
            }

            var batch = items.Skip(start).Take(DetailBatchSize).ToList();
            try
            {
                string modsParam = string.Join(",", batch.Select(b => $"{b.ModId}:{b.Version}"));
                string query = $"/mods/dependencies?mods={Uri.EscapeDataString(modsParam)}&spt_version={Uri.EscapeDataString(sptVersion.Trim())}";
                var env = await GetJsonAsync<ApiEnvelope<Dictionary<string, List<RawDependency>>>>(query, cancellationToken);
                if (env is not { Success: true, Data: not null })
                {
                    continue;
                }

                foreach (var (modId, version) in batch)
                {
                    string key = $"{modId}:{version}";
                    if (!env.Data.TryGetValue(key, out var rawList) || rawList is null || rawList.Count == 0)
                    {
                        continue;
                    }

                    var flattened = new List<ForgeDependencyInfo>();
                    var visited = new HashSet<int> { modId };
                    FlattenDependencies(rawList, visited, flattened, sptVersion);
                    result[key] = flattened;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EbiFetch: batched dependency lookup failed for {Count} blocked Forge mod(s).", batch.Count);
            }
        }

        return result;
    }

    private static string FormatBlockedReason(RawBlocked b)
    {
        string rawReason = (b.BlockReason ?? string.Empty).Trim();
        if (b.BlockingMods is not { Count: > 0 })
        {
            return rawReason;
        }

        var parts = new List<string>(b.BlockingMods.Count);
        foreach (var bm in b.BlockingMods)
        {
            string label = !string.IsNullOrWhiteSpace(bm.ModName)
                ? bm.ModName.Trim()
                : (!string.IsNullOrWhiteSpace(bm.ModGuid) ? bm.ModGuid.Trim() : $"Mod #{bm.ModId}");
            if (!string.IsNullOrWhiteSpace(bm.CurrentVersion))
            {
                label += $" {bm.CurrentVersion.Trim()}";
            }

            var details = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(bm.Constraint))
            {
                details.Add($"requires {bm.Constraint.Trim()}");
            }
            if (!string.IsNullOrWhiteSpace(bm.IncompatibleWith))
            {
                details.Add($"incompatible with {bm.IncompatibleWith.Trim()}");
            }

            parts.Add(details.Count > 0 ? $"{label} ({string.Join(", ", details)})" : label);
        }

        string joined = $"Blocked by {string.Join("; ", parts)}";
        return string.IsNullOrEmpty(rawReason) ? joined : $"{joined} — {rawReason}";
    }

    private sealed class RawBlocked
    {
        [JsonPropertyName("current_version")] public RawVersionInfo? CurrentVersion { get; set; }
        [JsonPropertyName("latest_version")] public RawVersionInfo? LatestVersion { get; set; }
        [JsonPropertyName("block_reason")] public string? BlockReason { get; set; }
        [JsonPropertyName("blocking_mods")] public List<RawBlockingMod>? BlockingMods { get; set; }
    }

    private sealed class RawBlockingMod
    {
        [JsonPropertyName("mod_id")] public int ModId { get; set; }
        [JsonPropertyName("mod_guid")] public string? ModGuid { get; set; }
        [JsonPropertyName("mod_name")] public string? ModName { get; set; }
        [JsonPropertyName("current_version")] public string? CurrentVersion { get; set; }
        public string? Constraint { get; set; }
        [JsonPropertyName("incompatible_with")] public string? IncompatibleWith { get; set; }
    }

    private sealed class RawUpToDate
    {
        [JsonPropertyName("mod_id")] public int ModId { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public string? Version { get; set; }
    }

    private sealed class RawIncompatible
    {
        [JsonPropertyName("mod_id")] public int ModId { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public string? Version { get; set; }
        public string? Reason { get; set; }
        [JsonPropertyName("latest_compatible_version")] public RawVersionInfo? LatestCompatible { get; set; }
    }

    private sealed class RawVersionInfo
    {
        [JsonPropertyName("mod_id")] public int ModId { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public string? Version { get; set; }
        public string? Link { get; set; }
    }

    private sealed class RawMod
    {
        public int Id { get; set; }
        [JsonPropertyName("mod_id")] public int? ModId { get; set; }
        public string? Guid { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public string? Teaser { get; set; }
        [JsonPropertyName("detail_url")] public string? DetailUrl { get; set; }
        public List<RawModVersion>? Versions { get; set; }
    }

    private sealed class RawModVersion
    {
        public int Id { get; set; }
        public string? Version { get; set; }
        public string? Link { get; set; }
        [JsonPropertyName("content_length")] public long? ContentLength { get; set; }
        [JsonPropertyName("spt_version_constraint")] public string? SptVersionConstraint { get; set; }
        [JsonPropertyName("mod_version_constraint")] public string? ModVersionConstraint { get; set; }
        [JsonPropertyName("fika_compatibility")] public string? FikaCompatibility { get; set; }
        [JsonPropertyName("spt_versions")] public List<string>? SptVersions { get; set; }
        [JsonPropertyName("published_at")] public string? PublishedAt { get; set; }
        public List<RawModBuild>? Builds { get; set; }
    }

    private sealed class RawModBuild
    {
        public int Id { get; set; }
        public string? Link { get; set; }
        [JsonPropertyName("content_length")] public long? ContentLength { get; set; }
        [JsonPropertyName("spt_version_constraint")] public string? SptVersionConstraint { get; set; }
    }

    private sealed class RawDependency
    {
        public int Id { get; set; }
        public string? Guid { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public bool Conflict { get; set; }
        [JsonPropertyName("latest_compatible_version")] public RawModVersion? LatestCompatibleVersion { get; set; }
        public List<RawDependency>? Dependencies { get; set; }
    }
}
