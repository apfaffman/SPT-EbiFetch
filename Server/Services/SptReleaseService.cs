using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public sealed record SptReleaseInfo(
    string Version,
    string EftBuild,
    string FileName,
    string DownloadUrl,
    long Size,
    string Sha256);

/// <summary>
/// Resolves and caches official SPT build release metadata from SP-Tushonka/build
/// so clients can verify and download matching SPT archives without hitting GitHub API rate limits.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed partial class SptReleaseService : IDisposable
{
    public const string DefaultTagApiBase = "https://api.github.com/repos/SP-Tushonka/build/releases/tags/";
    public const string AllowedDownloadPrefix = "https://github.com/SP-Tushonka/build/releases/download/";
    public const long MaxArchiveBytes = 1024L * 1024 * 1024; // 1 GiB safety cap

    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex SemverRegex();

    [GeneratedRegex(@"^SPT-(?<ver>\d+\.\d+\.\d+)-(?<eft>\d+)-[0-9a-f]+\.7z$", RegexOptions.IgnoreCase)]
    private static partial Regex AssetNameRegex();

    [GeneratedRegex(@"^sha256:(?<hex>[0-9a-f]{64})$", RegexOptions.IgnoreCase)]
    private static partial Regex Sha256DigestRegex();

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _tagApiBase;
    private readonly string _allowedDownloadPrefix;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<SptReleaseService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _cachedVersion;
    private SptReleaseInfo? _cachedRelease;
    private DateTimeOffset _cacheExpiresAt = DateTimeOffset.MinValue;

    public SptReleaseService(ILogger<SptReleaseService> logger)
        : this(httpClient: null, tagApiBase: null, allowedDownloadPrefix: null, clock: null, logger: logger)
    {
    }

    internal SptReleaseService(
        HttpClient? httpClient,
        string? tagApiBase = null,
        string? allowedDownloadPrefix = null,
        Func<DateTimeOffset>? clock = null,
        ILogger<SptReleaseService>? logger = null)
    {
        _tagApiBase = (tagApiBase ?? DefaultTagApiBase).TrimEnd('/') + "/";
        _allowedDownloadPrefix = allowedDownloadPrefix ?? AllowedDownloadPrefix;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<SptReleaseService>.Instance;

        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = RequestTimeout };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public void WarmInBackground(string sptVersion)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await GetReleaseAsync(sptVersion, CancellationToken.None);
            }
            catch
            {
                // Best-effort warm-up only.
            }
        });
    }

    public async Task<SptReleaseInfo?> GetReleaseAsync(string sptVersion, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeVersion(sptVersion);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        DateTimeOffset now = _clock();
        if (string.Equals(_cachedVersion, normalized, StringComparison.OrdinalIgnoreCase) && now < _cacheExpiresAt)
        {
            return _cachedRelease;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            now = _clock();
            if (string.Equals(_cachedVersion, normalized, StringComparison.OrdinalIgnoreCase) && now < _cacheExpiresAt)
            {
                return _cachedRelease;
            }

            SptReleaseInfo? fetched = await FetchReleaseAsync(normalized, cancellationToken);
            _cachedVersion = normalized;
            _cachedRelease = fetched;
            _cacheExpiresAt = _clock() + (fetched is not null ? PositiveCacheTtl : NegativeCacheTtl);
            return fetched;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SptReleaseInfo?> FetchReleaseAsync(string version, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _tagApiBase + Uri.EscapeDataString(version));
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("EbiFetch", "2.0.0-rc1"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("SPT release lookup for {Version} returned HTTP {Status}", version, (int)resp.StatusCode);
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token);
            var release = await JsonSerializer.DeserializeAsync<GitHubReleaseDto>(stream, JsonOptions, timeoutCts.Token);
            if (release is null || release.Draft || release.Prerelease || release.Assets is null)
            {
                return null;
            }

            foreach (var asset in release.Assets)
            {
                if (TryParseAsset(version, asset, _allowedDownloadPrefix, out var info))
                {
                    return info;
                }
            }

            _logger.LogDebug("SPT release {Version} had no matching verified .7z asset", version);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SPT release lookup for {Version} failed", version);
            return null;
        }
    }

    internal static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        return SemverRegex().IsMatch(trimmed) ? trimmed : string.Empty;
    }

    private static bool TryParseAsset(
        string expectedVersion,
        GitHubAssetDto asset,
        string allowedPrefix,
        out SptReleaseInfo info)
    {
        info = null!;
        if (string.IsNullOrWhiteSpace(asset.Name) ||
            string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl) ||
            string.IsNullOrWhiteSpace(asset.Digest))
        {
            return false;
        }

        if (asset.Size <= 0 || asset.Size > MaxArchiveBytes)
        {
            return false;
        }

        var nameMatch = AssetNameRegex().Match(asset.Name.Trim());
        if (!nameMatch.Success)
        {
            return false;
        }

        string assetVer = nameMatch.Groups["ver"].Value;
        string eftBuild = nameMatch.Groups["eft"].Value;
        if (!string.Equals(assetVer, expectedVersion, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string url = asset.BrowserDownloadUrl.Trim();
        if (!url.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var digestMatch = Sha256DigestRegex().Match(asset.Digest.Trim());
        if (!digestMatch.Success)
        {
            return false;
        }

        info = new SptReleaseInfo(
            Version: assetVer,
            EftBuild: eftBuild,
            FileName: asset.Name.Trim(),
            DownloadUrl: url,
            Size: asset.Size,
            Sha256: digestMatch.Groups["hex"].Value.ToLowerInvariant());
        return true;
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("digest")]
        public string? Digest { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }
    }
}
