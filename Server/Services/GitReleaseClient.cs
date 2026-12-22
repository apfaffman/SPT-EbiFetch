using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public sealed record GitReleaseAsset(
    string FileName,
    string DownloadUrl,
    long Size,
    string Tag,
    string ReleaseUrl)
{
    public string NormalizedVersion => GitReleaseClient.NormalizeTagVersion(Tag);
}

public sealed record GitReleaseLookup(
    string Provider,
    string RepoName,
    string SuggestedModId,
    string RepoUrl,
    IReadOnlyList<GitReleaseAsset> Assets);

internal enum GitProviderKind
{
    Unknown,
    GitHub,
    GitLab
}

internal sealed record ParsedGitUrl(
    GitProviderKind Provider,
    string SchemeAndHost,
    string ProjectPath,
    string RepoName,
    string RepoUrl,
    string? Tag,
    string? DirectArchiveUrl,
    string? DirectFileName);

/// <summary>
/// Resolves downloadable .zip / .7z mod archives from GitHub or GitLab repository,
/// release, or direct release-asset URLs (without Forge version tracking).
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed partial class GitReleaseClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"\((?<url>/uploads/[^\s)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex MarkdownUploadRegex();

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string? _gitHubApiOverride;
    private readonly string? _gitLabApiOverride;

    public GitReleaseClient()
        : this(httpClient: null, gitHubApiOverride: null, gitLabApiOverride: null)
    {
    }

    internal GitReleaseClient(
        HttpClient? httpClient,
        string? gitHubApiOverride = null,
        string? gitLabApiOverride = null)
    {
        _gitHubApiOverride = gitHubApiOverride?.TrimEnd('/');
        _gitLabApiOverride = gitLabApiOverride?.TrimEnd('/');

        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    internal static bool TryParseUrl(string? input, out ParsedGitUrl? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string trimmed = input.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        string schemeAndHost = uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.Host}"
            : $"{uri.Scheme}://{uri.Host}:{uri.Port}";

        var rawSegments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length < 2)
        {
            return false;
        }

        // 1. GitHub (github.com / www.github.com)
        if (host is "github.com" or "www.github.com")
        {
            string owner = rawSegments[0];
            string repo = StripGitSuffix(rawSegments[1]);
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
            {
                return false;
            }

            string projectPath = $"{owner}/{repo}";
            string repoUrl = $"https://github.com/{projectPath}";

            // Direct release asset: /{owner}/{repo}/releases/download/{tag}/{file}
            if (rawSegments.Length >= 6 &&
                rawSegments[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                rawSegments[3].Equals("download", StringComparison.OrdinalIgnoreCase))
            {
                string tag = Uri.UnescapeDataString(rawSegments[4]);
                string fileName = Uri.UnescapeDataString(rawSegments[^1]);
                if (!ArchiveNormalizer.IsSupportedArchive(fileName))
                {
                    return false;
                }

                parsed = new ParsedGitUrl(
                    GitProviderKind.GitHub,
                    "https://github.com",
                    projectPath,
                    repo,
                    repoUrl,
                    tag,
                    trimmed,
                    fileName);
                return true;
            }

            // Other direct .zip/.7z link on GitHub (e.g. /archive/... or /raw/...)
            string lastSeg = Uri.UnescapeDataString(rawSegments[^1]);
            if (rawSegments.Length >= 3 && ArchiveNormalizer.IsSupportedArchive(lastSeg))
            {
                parsed = new ParsedGitUrl(
                    GitProviderKind.GitHub,
                    "https://github.com",
                    projectPath,
                    repo,
                    repoUrl,
                    Tag: null,
                    DirectArchiveUrl: trimmed,
                    DirectFileName: lastSeg);
                return true;
            }

            // Specific release tag: /{owner}/{repo}/releases/tag/{tag}
            string? releaseTag = null;
            if (rawSegments.Length >= 5 &&
                rawSegments[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                rawSegments[3].Equals("tag", StringComparison.OrdinalIgnoreCase))
            {
                releaseTag = Uri.UnescapeDataString(string.Join('/', rawSegments[4..]));
            }

            parsed = new ParsedGitUrl(
                GitProviderKind.GitHub,
                "https://github.com",
                projectPath,
                repo,
                repoUrl,
                releaseTag,
                DirectArchiveUrl: null,
                DirectFileName: null);
            return true;
        }

        // 2. GitLab (gitlab.com, gitlab.*, or self-hosted GitLab URLs containing "/-/")
        int dashIdx = Array.FindIndex(rawSegments, s => s == "-");
        int uploadsIdx = Array.FindIndex(rawSegments, s => s.Equals("uploads", StringComparison.OrdinalIgnoreCase));
        bool isGitLabHost = host is "gitlab.com" or "www.gitlab.com" || host.StartsWith("gitlab.", StringComparison.Ordinal);

        if (isGitLabHost || dashIdx >= 2)
        {
            int projectEnd = dashIdx >= 2 ? dashIdx : (uploadsIdx >= 2 ? uploadsIdx : rawSegments.Length);
            if (projectEnd < 2)
            {
                return false;
            }

            var projSegs = rawSegments[..projectEnd].ToArray();
            projSegs[^1] = StripGitSuffix(projSegs[^1]);
            string repo = projSegs[^1];
            if (string.IsNullOrWhiteSpace(repo))
            {
                return false;
            }

            string projectPath = string.Join('/', projSegs);
            string repoUrl = $"{schemeAndHost}/{projectPath}";
            string lastSeg = Uri.UnescapeDataString(rawSegments[^1]);

            // Direct release download: /.../project/-/releases/{tag}/downloads/{file}
            if (dashIdx >= 2 &&
                rawSegments.Length >= dashIdx + 5 &&
                rawSegments[dashIdx + 1].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                rawSegments[dashIdx + 3].Equals("downloads", StringComparison.OrdinalIgnoreCase) &&
                ArchiveNormalizer.IsSupportedArchive(lastSeg))
            {
                string tag = Uri.UnescapeDataString(rawSegments[dashIdx + 2]);
                parsed = new ParsedGitUrl(
                    GitProviderKind.GitLab,
                    schemeAndHost,
                    projectPath,
                    repo,
                    repoUrl,
                    tag,
                    trimmed,
                    lastSeg);
                return true;
            }

            // Direct uploaded or generic archive link on GitLab
            if (rawSegments.Length > projectEnd && ArchiveNormalizer.IsSupportedArchive(lastSeg))
            {
                parsed = new ParsedGitUrl(
                    GitProviderKind.GitLab,
                    schemeAndHost,
                    projectPath,
                    repo,
                    repoUrl,
                    Tag: null,
                    DirectArchiveUrl: trimmed,
                    DirectFileName: lastSeg);
                return true;
            }

            // Specific release tag: /.../project/-/releases/{tag}
            string? glTag = null;
            if (dashIdx >= 2 &&
                rawSegments.Length >= dashIdx + 3 &&
                rawSegments[dashIdx + 1].Equals("releases", StringComparison.OrdinalIgnoreCase))
            {
                string candidateTag = Uri.UnescapeDataString(rawSegments[dashIdx + 2]);
                if (!candidateTag.Equals("permalink", StringComparison.OrdinalIgnoreCase))
                {
                    glTag = candidateTag;
                }
            }

            parsed = new ParsedGitUrl(
                GitProviderKind.GitLab,
                schemeAndHost,
                projectPath,
                repo,
                repoUrl,
                glTag,
                DirectArchiveUrl: null,
                DirectFileName: null);
            return true;
        }

        return false;
    }

    public async Task<GitReleaseLookup> LookupAsync(string rawUrl, CancellationToken cancellationToken = default)
    {
        if (!TryParseUrl(rawUrl, out var parsed) || parsed is null)
        {
            throw new ArgumentException(
                "Enter a valid GitHub or GitLab repository, release, or direct .zip/.7z download URL.",
                nameof(rawUrl));
        }

        string providerName = parsed.Provider == GitProviderKind.GitHub ? "GitHub" : "GitLab";
        string suggestedId = DiskAdoptionService.SlugifyModId(parsed.RepoName);

        if (!string.IsNullOrEmpty(parsed.DirectArchiveUrl) && !string.IsNullOrEmpty(parsed.DirectFileName))
        {
            string tag = parsed.Tag ?? string.Empty;
            string releaseUrl = !string.IsNullOrEmpty(tag)
                ? (parsed.Provider == GitProviderKind.GitHub
                    ? $"{parsed.RepoUrl}/releases/tag/{Uri.EscapeDataString(tag)}"
                    : $"{parsed.RepoUrl}/-/releases/{Uri.EscapeDataString(tag)}")
                : parsed.RepoUrl;

            return new GitReleaseLookup(
                Provider: providerName,
                RepoName: parsed.RepoName,
                SuggestedModId: suggestedId,
                RepoUrl: parsed.RepoUrl,
                Assets:
                [
                    new GitReleaseAsset(
                        FileName: parsed.DirectFileName,
                        DownloadUrl: parsed.DirectArchiveUrl,
                        Size: 0,
                        Tag: tag,
                        ReleaseUrl: releaseUrl)
                ]);
        }

        return parsed.Provider == GitProviderKind.GitHub
            ? await LookupGitHubAsync(parsed, suggestedId, cancellationToken)
            : await LookupGitLabAsync(parsed, suggestedId, cancellationToken);
    }

    public static string NormalizeTagVersion(string? rawTag)
    {
        if (string.IsNullOrWhiteSpace(rawTag))
        {
            return "1.0.0";
        }

        string trimmed = rawTag.Trim();
        if ((trimmed.StartsWith('v') || trimmed.StartsWith('V')) &&
            trimmed.Length > 1 &&
            char.IsDigit(trimmed[1]))
        {
            trimmed = trimmed[1..];
        }

        return trimmed.Length > 0 ? trimmed : "1.0.0";
    }

    private async Task<GitReleaseLookup> LookupGitHubAsync(
        ParsedGitUrl parsed,
        string suggestedId,
        CancellationToken cancellationToken)
    {
        string apiBase = _gitHubApiOverride ?? "https://api.github.com";
        List<GitHubReleaseDto> releases;

        if (!string.IsNullOrWhiteSpace(parsed.Tag))
        {
            var single = await GetJsonAsync<GitHubReleaseDto>(
                $"{apiBase}/repos/{parsed.ProjectPath}/releases/tags/{Uri.EscapeDataString(parsed.Tag)}",
                "GitHub",
                cancellationToken);
            releases = single is not null ? [single] : [];
        }
        else
        {
            releases = await GetJsonAsync<List<GitHubReleaseDto>>(
                $"{apiBase}/repos/{parsed.ProjectPath}/releases?per_page=10",
                "GitHub",
                cancellationToken) ?? [];
        }

        var assets = new List<GitReleaseAsset>();
        foreach (var rel in releases)
        {
            if (rel.Draft) continue;
            string tag = rel.TagName ?? string.Empty;
            string relUrl = string.IsNullOrWhiteSpace(rel.HtmlUrl) ? parsed.RepoUrl : rel.HtmlUrl;

            foreach (var asset in rel.Assets ?? [])
            {
                if (string.IsNullOrWhiteSpace(asset.Name) ||
                    string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl) ||
                    !ArchiveNormalizer.IsSupportedArchive(asset.Name))
                {
                    continue;
                }

                string dlUrl = asset.BrowserDownloadUrl.Trim();
                if (!IsSafeExternalHttpsUrl(dlUrl)) continue;

                assets.Add(new GitReleaseAsset(
                    FileName: asset.Name.Trim(),
                    DownloadUrl: dlUrl,
                    Size: asset.Size,
                    Tag: tag,
                    ReleaseUrl: relUrl));
            }
        }

        if (assets.Count == 0)
        {
            throw new InvalidOperationException(
                $"No .zip or .7z release assets found on GitHub for '{parsed.ProjectPath}'. Paste a direct archive download URL if the archive is hosted elsewhere.");
        }

        return new GitReleaseLookup(
            Provider: "GitHub",
            RepoName: parsed.RepoName,
            SuggestedModId: suggestedId,
            RepoUrl: parsed.RepoUrl,
            Assets: assets);
    }

    private async Task<GitReleaseLookup> LookupGitLabAsync(
        ParsedGitUrl parsed,
        string suggestedId,
        CancellationToken cancellationToken)
    {
        string apiBase = _gitLabApiOverride ?? $"{parsed.SchemeAndHost}/api/v4";
        string encodedProject = Uri.EscapeDataString(parsed.ProjectPath);
        List<GitLabReleaseDto> releases;

        if (!string.IsNullOrWhiteSpace(parsed.Tag))
        {
            var single = await GetJsonAsync<GitLabReleaseDto>(
                $"{apiBase}/projects/{encodedProject}/releases/{Uri.EscapeDataString(parsed.Tag)}",
                "GitLab",
                cancellationToken);
            releases = single is not null ? [single] : [];
        }
        else
        {
            releases = await GetJsonAsync<List<GitLabReleaseDto>>(
                $"{apiBase}/projects/{encodedProject}/releases?per_page=10",
                "GitLab",
                cancellationToken) ?? [];
        }

        var assets = new List<GitReleaseAsset>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rel in releases)
        {
            string tag = rel.TagName ?? string.Empty;
            string relUrl = !string.IsNullOrWhiteSpace(rel.Links?.Self)
                ? rel.Links.Self
                : (string.IsNullOrEmpty(tag) ? parsed.RepoUrl : $"{parsed.RepoUrl}/-/releases/{Uri.EscapeDataString(tag)}");

            foreach (var link in rel.Assets?.Links ?? [])
            {
                string dlUrl = !string.IsNullOrWhiteSpace(link.DirectAssetUrl)
                    ? link.DirectAssetUrl.Trim()
                    : (link.Url ?? string.Empty).Trim();
                if (!IsSafeExternalHttpsUrl(dlUrl)) continue;

                string fileName = ResolveGitLabAssetName(link.Name, dlUrl);
                if (!ArchiveNormalizer.IsSupportedArchive(fileName)) continue;

                if (seenUrls.Add(dlUrl))
                {
                    assets.Add(new GitReleaseAsset(fileName, dlUrl, 0, tag, relUrl));
                }
            }

            // GitLab authors frequently attach .zip/.7z files as project-relative /uploads/... links.
            if (!string.IsNullOrWhiteSpace(rel.Description))
            {
                foreach (Match match in MarkdownUploadRegex().Matches(rel.Description))
                {
                    string resolvedUrl = $"{parsed.RepoUrl}{match.Groups["url"].Value.Trim()}";
                    if (!IsSafeExternalHttpsUrl(resolvedUrl) || !Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var linkUri)) continue;

                    string fileName = Path.GetFileName(Uri.UnescapeDataString(linkUri.AbsolutePath));
                    if (!ArchiveNormalizer.IsSupportedArchive(fileName)) continue;

                    if (seenUrls.Add(resolvedUrl))
                    {
                        assets.Add(new GitReleaseAsset(fileName, resolvedUrl, 0, tag, relUrl));
                    }
                }
            }
        }

        if (assets.Count == 0)
        {
            throw new InvalidOperationException(
                $"No .zip or .7z release assets found on GitLab for '{parsed.ProjectPath}'. Paste a direct archive download URL if the archive is hosted elsewhere.");
        }

        return new GitReleaseLookup(
            Provider: "GitLab",
            RepoName: parsed.RepoName,
            SuggestedModId: suggestedId,
            RepoUrl: parsed.RepoUrl,
            Assets: assets);
    }

    private static bool IsSafeExternalHttpsUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback)
        {
            return false;
        }

        return !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<T?> GetJsonAsync<T>(string url, string provider, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("EbiFetch/2.0.0-rc1");

        using var resp = await _http.SendAsync(req, cancellationToken);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException($"{provider} repository or release was not found (HTTP 404).");
        }

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
        {
            throw new HttpRequestException(
                $"{provider} API returned HTTP {(int)resp.StatusCode} (rate limit or private repository). You can still paste a direct .zip/.7z download URL.");
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{provider} API returned HTTP {(int)resp.StatusCode}.");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static string ResolveGitLabAssetName(string? linkName, string url)
    {
        if (!string.IsNullOrWhiteSpace(linkName) && ArchiveNormalizer.IsSupportedArchive(linkName.Trim()))
        {
            return Path.GetFileName(linkName.Trim());
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string fromPath = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(fromPath))
            {
                return fromPath;
            }
        }

        return linkName?.Trim() ?? string.Empty;
    }

    private static string StripGitSuffix(string repo) =>
        repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        public string? Name { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        public bool Draft { get; set; }
        public List<GitHubAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubAssetDto
    {
        public string? Name { get; set; }
        public long Size { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
    }

    private sealed class GitLabReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public GitLabAssetsDto? Assets { get; set; }
        [JsonPropertyName("_links")] public GitLabReleaseLinksDto? Links { get; set; }
    }

    private sealed class GitLabAssetsDto
    {
        public List<GitLabAssetLinkDto>? Links { get; set; }
    }

    private sealed class GitLabAssetLinkDto
    {
        public string? Name { get; set; }
        public string? Url { get; set; }
        [JsonPropertyName("direct_asset_url")] public string? DirectAssetUrl { get; set; }
    }

    private sealed class GitLabReleaseLinksDto
    {
        public string? Self { get; set; }
    }
}
