using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using PFAFFO.EbiFetch.Models;

namespace PFAFFO.EbiFetch.Services;

public sealed class DesiredClientFile
{
    public string ModId { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long Size { get; set; }
    public string ConfigPolicy { get; set; } = "seed_if_missing";
}

public sealed class SyncProgress
{
    public string Phase { get; set; } = string.Empty;
    public int Completed { get; set; }
    public int Total { get; set; }
    public string CurrentFile { get; set; } = string.Empty;
}

public sealed class SyncResult
{
    public ManifestDto Manifest { get; set; } = new ManifestDto();
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    public int SkippedConfig { get; set; }
    public int CheckedFiles { get; set; }
    public int UnmanagedCount { get; set; }
    public string SyncFingerprint { get; set; } = string.Empty;
    public bool RestartRequired { get; set; }
    public List<string> RestartTriggerFiles { get; set; } = new List<string>();
}

public sealed class ClientStatusPayload
{
    [JsonPropertyName("clientType")]
    public string ClientType { get; set; } = "player";

    [JsonPropertyName("clientVersion")]
    public string ClientVersion { get; set; } = string.Empty;

    [JsonPropertyName("outcome")]
    public string Outcome { get; set; } = "compliant";

    [JsonPropertyName("syncFingerprint")]
    public string SyncFingerprint { get; set; } = string.Empty;

    [JsonPropertyName("manifestUpdatedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ManifestUpdatedAt { get; set; }

    [JsonPropertyName("added")]
    public int Added { get; set; }

    [JsonPropertyName("updated")]
    public int Updated { get; set; }

    [JsonPropertyName("removed")]
    public int Removed { get; set; }

    [JsonPropertyName("skippedConfig")]
    public int SkippedConfig { get; set; }

    [JsonPropertyName("unmanagedCount")]
    public int UnmanagedCount { get; set; }

    [JsonPropertyName("enabledOptionalMods")]
    public List<string> EnabledOptionalMods { get; set; } = new List<string>();

    [JsonPropertyName("errorMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Deterministic client-side sync engine: fetches server manifest.json, diffs SHA-256 hashes,
/// respects configPolicy: seed_if_missing, downloads atomically, and cleans up via .ebifetch-ledger.json.
/// </summary>
public sealed class SyncEngine : IDisposable
{
    private const string OldFileSuffix = ".ebifetch-old";
    private const string PartFileSuffix = ".ebifetch.part";
    private const string SelfPluginRelativePath = "BepInEx/plugins/EbiFetch.dll";
    private const string BackupsDirName = ".ebifetch-backups";
    private const int MaxBackupRuns = 5;
    private const int MaxConcurrency = 4;

    private readonly string _sptRoot;
    private readonly PrefsStore _prefsStore;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SyncEngine(string sptRoot, PrefsStore prefsStore, HttpClient? httpClient = null)
    {
        _sptRoot = Path.GetFullPath(sptRoot);
        _prefsStore = prefsStore;
        if (httpClient is null)
        {
            _http = CreateSptHttpClient();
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

    /// <summary>
    /// Creates an HttpClient configured for SPT's default self-signed HTTPS certificate on :6969.
    /// </summary>
    public static HttpClient CreateSptHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            // SPT servers use a self-signed TLS certificate on :6969 by default.
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public void SweepOldFiles()
    {
        try
        {
            foreach (string old in Directory.EnumerateFiles(_sptRoot, "*" + OldFileSuffix, SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(old); } catch { /* ignore still-locked files */ }
            }
        }
        catch { /* best-effort startup sweep */ }

        foreach (string sub in new[] { "BepInEx/plugins", "BepInEx/config", "BepInEx/patchers", "EscapeFromTarkov_Data/Managed", "EscapeFromTarkov_Data/Plugins", "SPT_Runtime/user/mods" })
        {
            string dir = Path.Combine(_sptRoot, sub.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) continue;

            try
            {
                foreach (string old in Directory.EnumerateFiles(dir, "*" + OldFileSuffix, SearchOption.AllDirectories))
                {
                    try
                    {
                        File.Delete(old);
                        PruneEmptyParents(Path.GetDirectoryName(old));
                    }
                    catch { /* ignore still-locked files */ }
                }
            }
            catch
            {
                // Best-effort startup sweep.
            }
        }
    }

    private static readonly TimeSpan ManifestFetchTimeout = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    };

    private static void AttachProfileCookie(HttpRequestMessage req, string? profileId)
    {
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            req.Headers.TryAddWithoutValidation("Cookie", $"PHPSESSID={profileId.Trim()}");
        }
    }

    public async Task<ManifestDto> FetchManifestAsync(
        string serverUrl,
        CancellationToken cancellationToken = default,
        string? profileId = null)
    {
        string baseUrl = NormalizeServerUrl(serverUrl);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ManifestFetchTimeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/ebifetch/api/manifest");
            AttachProfileCookie(req, profileId);
            using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new InvalidOperationException("Server requires a valid SPT profile ID (PHPSESSID cookie) to sync.");
            }
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return JsonSerializer.Deserialize<ManifestDto>(json, JsonOptions) ?? new ManifestDto();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {(int)ManifestFetchTimeout.TotalSeconds}s contacting {baseUrl}/ebifetch/api/manifest.");
        }
    }

    public static bool DetectHeadless(string sptRoot) =>
        File.Exists(Path.Combine(sptRoot, "BepInEx", "plugins", "Fika", "Fika.Headless.dll"));

    public static Dictionary<string, DesiredClientFile> ComputeDesiredFiles(
        ManifestDto manifest,
        ClientPrefs prefs,
        bool isHeadless = false)
    {
        var enabledOptional = new HashSet<string>(
            prefs.EnabledOptionalMods ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        var desired = new Dictionary<string, DesiredClientFile>(StringComparer.OrdinalIgnoreCase);
        if (manifest.Mods == null) return desired;

        foreach (var kv in manifest.Mods)
        {
            string modId = kv.Key;
            ManifestModDto mod = kv.Value;
            if (mod == null || mod.Files == null) continue;

            bool isEnforced = string.Equals(mod.Tier, "enforced", StringComparison.OrdinalIgnoreCase);
            bool isOptional = string.Equals(mod.Tier, "optional", StringComparison.OrdinalIgnoreCase);
            bool isLegacyHeadless = string.Equals(mod.Tier, "headless", StringComparison.OrdinalIgnoreCase);

            bool include = isHeadless
                ? (isEnforced && mod.SyncToHeadless) || isLegacyHeadless
                : isEnforced || (isOptional && enabledOptional.Contains(modId));

            if (!include) continue;

            foreach (var file in mod.Files)
            {
                bool sideAllowed =
                    string.Equals(file.Side, "client", StringComparison.OrdinalIgnoreCase) ||
                    (manifest.SyncServerModsToClients && string.Equals(file.Side, "server", StringComparison.OrdinalIgnoreCase));
                if (!sideAllowed) continue;

                string norm = NormalizeRelativePath(file.RelativePath);
                if (!IsAllowedClientRelativePath(norm, manifest.SyncServerModsToClients)) continue;

                desired[norm] = new DesiredClientFile
                {
                    ModId = modId,
                    RelativePath = norm,
                    Sha256 = (file.Sha256 ?? string.Empty).Trim().ToLowerInvariant(),
                    Size = file.Size,
                    ConfigPolicy = string.IsNullOrWhiteSpace(mod.ConfigPolicy) ? "seed_if_missing" : mod.ConfigPolicy
                };
            }
        }

        return desired;
    }

    public async Task<SyncResult> SyncAsync(
        ClientPrefs prefs,
        IProgress<SyncProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool? isHeadless = null)
    {
        if (string.IsNullOrWhiteSpace(prefs.ServerUrl))
        {
            throw new InvalidOperationException("serverUrl is not configured.");
        }

        bool headlessMode = isHeadless ?? DetectHeadless(_sptRoot);
        string baseUrl = NormalizeServerUrl(prefs.ServerUrl);
        SweepOldFiles();

        progress?.Report(new SyncProgress { Phase = "Fetching server manifest..." });
        ManifestDto manifest = await FetchManifestAsync(baseUrl, cancellationToken, prefs.ProfileId).ConfigureAwait(false);

        var desired = ComputeDesiredFiles(manifest, prefs, headlessMode);
        var prevLedger = _prefsStore.LoadLedger();
        var prevManaged = new HashSet<string>(prevLedger.ManagedFiles.Where(p => prevLedger.InstalledHashes.ContainsKey(p.ToLowerInvariant())), StringComparer.OrdinalIgnoreCase);

        var toDownload = new List<(DesiredClientFile File, bool Existed)>();
        var nextManaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skippedConfigs = 0;

        progress?.Report(new SyncProgress { Phase = "Checking local files...", Total = desired.Count });
        int checkedCount = 0;

        foreach (var entry in desired.Values.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = ResolveSafeClientPath(entry.RelativePath, manifest.SyncServerModsToClients);
            bool exists = File.Exists(fullPath);
            bool needsDownload = false;

            if (exists && IsSeedIfMissingConfig(entry))
            {
                skippedConfigs++;
                if (prevManaged.Contains(entry.RelativePath))
                {
                    nextManaged.Add(entry.RelativePath);
                }
            }
            else if (exists && string.Equals(ComputeFileSha256(fullPath), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (prevManaged.Contains(entry.RelativePath)) nextManaged.Add(entry.RelativePath);
            }
            else
            {
                toDownload.Add((entry, exists));
                needsDownload = true;
            }

            checkedCount++;
            if (needsDownload || checkedCount == desired.Count || checkedCount % 10 == 0)
            {
                progress?.Report(new SyncProgress
                {
                    Phase = "Checking local files...",
                    Completed = checkedCount,
                    Total = desired.Count,
                    CurrentFile = needsDownload ? entry.RelativePath : string.Empty
                });
            }
        }

        bool isColocated = IsColocatedServerRoot();
        var removeSet = new HashSet<string>(
            prevManaged.Where(p => !desired.ContainsKey(p) &&
                                   IsAllowedClientRelativePath(p, allowServerMods: true) &&
                                   !(isColocated && IsServerModPath(p)) &&
                                   !p.Equals(SelfPluginRelativePath, StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);

        HashSet<string>? strictExtras = null;
        if (manifest.StrictPruning)
        {
            strictExtras = new HashSet<string>(
                FindUnmanagedRemovals(manifest, desired, headlessMode),
                StringComparer.OrdinalIgnoreCase);
            foreach (string extra in strictExtras)
            {
                removeSet.Add(extra);
            }
        }

        var toRemove = removeSet
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new SyncResult
        {
            Manifest = manifest,
            SkippedConfig = skippedConfigs,
            CheckedFiles = desired.Count
        };

        // Download missing or mismatched files concurrently (bounded).
        int dlDone = 0;
        var dlLock = new object();
        using var sem = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);

        using var staging = new DownloadStage(_prefsStore.ConfigDir);
        string Staged(string rel) => Path.Combine(staging.FullName, rel.Replace('/', Path.DirectorySeparatorChar));
        var stagedHashes = new Dictionary<string, string>(toDownload.Count, StringComparer.OrdinalIgnoreCase);
        var tasks = toDownload.Select(async item =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string verifiedHash = await DownloadAndVerifyFileAsync(baseUrl, item.File, Staged(item.File.RelativePath), cancellationToken, prefs.ProfileId).ConfigureAwait(false);
                lock (dlLock)
                {
                    stagedHashes[item.File.RelativePath.ToLowerInvariant()] = verifiedHash;
                    nextManaged.Add(item.File.RelativePath);
                    if (item.Existed) result.Updated++;
                    else result.Added++;

                    if (TriggersRestart(item.File.RelativePath))
                    {
                        result.RestartRequired = true;
                        result.RestartTriggerFiles.Add(item.File.RelativePath);
                    }

                    dlDone++;
                    progress?.Report(new SyncProgress
                    {
                        Phase = "Downloading mods...",
                        Completed = dlDone,
                        Total = toDownload.Count,
                        CurrentFile = item.File.RelativePath
                    });
                }
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        string originals = Path.Combine(_prefsStore.ConfigDir, ".ebifetch-originals");
        string VerifiedOriginal(string hash)
        {
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid original hash.");
            string path = Path.Combine(originals, hash);
            if (ComputeFileSha256(path) != hash) throw new InvalidDataException("Original backup is damaged.");
            return path;
        }

        // Persist newly captured originals before moving any staged files,
        // and advance installedHashes/managedFiles only after each live move succeeds.
        bool capturedOriginal = false;
        foreach (var item in toDownload)
        {
            string rel = item.File.RelativePath;
            string key = rel.ToLowerInvariant();
            string path = ResolveSafeClientPath(rel, manifest.SyncServerModsToClients);
            if (File.Exists(path) && !prevLedger.OriginalHashes.ContainsKey(key))
            {
                string hash = ComputeFileSha256(path);
                if (!prevLedger.InstalledHashes.TryGetValue(key, out var installed) || installed != hash)
                {
                    Directory.CreateDirectory(originals);
                    string backup = Path.Combine(originals, hash);
                    if (!File.Exists(backup))
                    {
                        string temp = Path.Combine(staging.FullName, Guid.NewGuid().ToString("N"));
                        File.Copy(path, temp);
                        File.Move(temp, backup);
                    }
                    VerifiedOriginal(hash);
                    prevLedger.OriginalHashes[key] = hash;
                    capturedOriginal = true;
                }
            }
        }
        if (capturedOriginal)
            _prefsStore.SaveLedger(prevLedger, prevLedger.ManagedFiles);

        var activatedManaged = new HashSet<string>(prevManaged, StringComparer.OrdinalIgnoreCase);
        bool activatedAny = false;
        try
        {
            foreach (var item in toDownload)
            {
                string rel = item.File.RelativePath;
                string key = rel.ToLowerInvariant();
                string path = ResolveSafeClientPath(rel, manifest.SyncServerModsToClients);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                MoveIntoPlace(Staged(rel), path);
                prevLedger.InstalledHashes[key] = stagedHashes[key];
                activatedManaged.Add(rel);
                activatedAny = true;
            }
        }
        catch
        {
            if (activatedAny)
                _prefsStore.SaveLedger(prevLedger, activatedManaged);
            throw;
        }
        if (activatedAny)
            _prefsStore.SaveLedger(prevLedger, activatedManaged);

        // Remove previously managed files (and unmanaged files in strict mode) that are no longer desired,
        // moving each removed file into a rolling 5-run backup folder under BepInEx/config/.ebifetch-backups/.
        string? backupRunDir = null;
        foreach (string rel in toRemove)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = ResolveSafeClientPath(rel, allowServerMods: true);
            string key = rel.ToLowerInvariant();
            bool exists = File.Exists(fullPath);
            bool strictPruneTarget = strictExtras?.Contains(rel) == true;
            if (!strictPruneTarget)
            {
                if (exists && prevLedger.InstalledHashes.TryGetValue(key, out var installed) &&
                    installed != ComputeFileSha256(fullPath)) continue;
                if (prevLedger.OriginalHashes.TryGetValue(key, out var original))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    string temp = Path.Combine(staging.FullName, Guid.NewGuid().ToString("N"));
                    File.Copy(VerifiedOriginal(original), temp);
                    MoveIntoPlace(temp, fullPath);
                }
                else if (exists) BackupAndRemoveFile(rel, fullPath, ref backupRunDir);
                else continue;
            }
            else if (exists) BackupAndRemoveFile(rel, fullPath, ref backupRunDir);
            else continue;
            PruneEmptyParents(Path.GetDirectoryName(fullPath));
            result.Removed++;

            if (TriggersRestart(rel))
            {
                result.RestartRequired = true;
                result.RestartTriggerFiles.Add(rel);
            }
        }

        if (backupRunDir is not null)
        {
            PruneOldBackups();
        }

        if (manifest.StrictPruning)
        {
            PruneEmptyUnmanagedDirs();
            result.UnmanagedCount = 0;
        }
        else
        {
            result.UnmanagedCount = FindUnmanagedRemovals(manifest, desired, headlessMode).Count();
        }

        result.SyncFingerprint = ComputeSyncFingerprint(desired.Values);

        foreach (string key in prevLedger.InstalledHashes.Keys.Where(k => !nextManaged.Contains(k)).ToArray())
        {
            prevLedger.InstalledHashes.Remove(key);
        }
        foreach (string key in prevLedger.OriginalHashes.Keys.Where(k => !nextManaged.Contains(k)).ToArray())
        {
            prevLedger.OriginalHashes.Remove(key);
        }
        _prefsStore.SaveLedger(prevLedger, nextManaged);

        if (!headlessMode && manifest.ClientHelpers != null && manifest.ClientHelpers.Count > 0)
        {
            result.Updated += await SyncExistingHelpersAsync(baseUrl, manifest.ClientHelpers, progress, cancellationToken, prefs.ProfileId)
                .ConfigureAwait(false);
        }

        progress?.Report(new SyncProgress
        {
            Phase = "Sync complete",
            Completed = toDownload.Count,
            Total = toDownload.Count
        });

        return result;
    }

    private static bool IsAllowedHelperFileName(string name) =>
        string.Equals(name, "ebifetch-ui.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "ebifetch-ui", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Syncs ebifetch-ui.exe / ebifetch-ui in SPT root. If neither exists locally, fetches both;
    /// once at least one is present, only updates existing binaries when their SHA-256 differs.
    /// Never triggers an EFT restart.
    /// </summary>
    private async Task<int> SyncExistingHelpersAsync(
        string baseUrl,
        IReadOnlyList<ClientHelperDto> helpers,
        IProgress<SyncProgress>? progress,
        CancellationToken cancellationToken,
        string? profileId = null)
    {
        bool anyHelperExists = false;
        foreach (var helper in helpers)
        {
            if (helper == null) continue;
            string name = NormalizeRelativePath(helper.RelativePath);
            if (IsAllowedHelperFileName(name) && File.Exists(Path.GetFullPath(Path.Combine(_sptRoot, name))))
            {
                anyHelperExists = true;
                break;
            }
        }

        int updated = 0;
        foreach (var helper in helpers)
        {
            if (helper == null) continue;
            string name = NormalizeRelativePath(helper.RelativePath);
            if (!IsAllowedHelperFileName(name)) continue;

            string destPath = Path.GetFullPath(Path.Combine(_sptRoot, name));
            bool exists = File.Exists(destPath);
            if (anyHelperExists && !exists) continue;

            string expectedSha = (helper.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
            if (expectedSha.Length == 0) continue;

            if (exists)
            {
                try
                {
                    string currentSha = ComputeFileSha256(destPath);
                    if (string.Equals(currentSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                catch
                {
                    // Proceed to attempt update if hashing failed.
                }
            }

            string partPath = destPath + PartFileSuffix;
            try
            {
                progress?.Report(new SyncProgress { Phase = exists ? $"Updating {name}..." : $"Downloading {name}...", CurrentFile = name });
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/ebifetch/api/files/{Uri.EscapeDataString(name)}");
                AttachProfileCookie(req, profileId);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                string actualHash;
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await src.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        hasher.AppendData(buffer, 0, read);
                        await dst.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                    }

                    actualHash = ToLowerHex(hasher.GetHashAndReset());
                }

                if (!string.Equals(actualHash, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (exists && name.Equals("ebifetch-ui", StringComparison.OrdinalIgnoreCase))
                {
                    // Under Wine/Proton on Linux, renaming a newly created temp file drops the Unix +x bit.
                    // Overwriting the existing binary in-place after SHA-256 verification preserves +x.
                    try
                    {
                        using (var srcFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        using (var dstFs = new FileStream(destPath, FileMode.Open, FileAccess.Write, FileShare.None))
                        {
                            dstFs.SetLength(0);
                            await srcFs.CopyToAsync(dstFs, 81920, cancellationToken).ConfigureAwait(false);
                            await dstFs.FlushAsync(cancellationToken).ConfigureAwait(false);
                        }
                        try { File.Delete(partPath); } catch { /* ignore */ }
                    }
                    catch
                    {
                        MoveIntoPlace(partPath, destPath);
                    }
                }
                else
                {
                    MoveIntoPlace(partPath, destPath);
                }

                updated++;
            }
            catch
            {
                // Helper self-update is best-effort; never abort EFT startup sync.
            }
            finally
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { /* ignore */ }
            }
        }

        return updated;
    }

    /// <summary>
    /// Computes the exact deterministic SHA-256 fingerprint over desired client files matching
    /// EbiFetch.Server and ebifetch-ui (sorted lowercase "relativePath:sha256" lines joined by '\n').
    /// </summary>
    public static string ComputeSyncFingerprint(IEnumerable<DesiredClientFile> desiredFiles)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in desiredFiles)
        {
            string key = NormalizeRelativePath(f.RelativePath).ToLowerInvariant();
            if (key.Length == 0) continue;
            map[key] = (f.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
        }

        var lines = map
            .Select(kv => $"{kv.Key}:{kv.Value}")
            .OrderBy(s => s, StringComparer.Ordinal);
        byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines));
        using var sha = SHA256.Create();
        return ToLowerHex(sha.ComputeHash(bytes));
    }

    public async Task ReportStatusAsync(
        string serverUrl,
        string profileId,
        ClientStatusPayload payload,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(profileId))
        {
            return;
        }

        string baseUrl = NormalizeServerUrl(serverUrl);
        string url = $"{baseUrl}/ebifetch/api/status/{Uri.EscapeDataString(profileId.Trim())}";
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public static bool TriggersRestart(string relativePath)
    {
        string norm = NormalizeRelativePath(relativePath);
        if (norm.StartsWith("EscapeFromTarkov_Data/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return norm.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase) &&
               (norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("BepInEx/patchers/", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAllowedClientRelativePath(string relativePath, bool allowServerMods = false)
    {
        string norm = NormalizeRelativePath(relativePath);
        if (norm.Length == 0 || norm.Contains("..") || norm.Contains('\0') || norm.Contains(':')) return false;

        if (norm.StartsWith("BepInEx/config/.ebifetch", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("BepInEx/config/ebifetch-prefs.json", StringComparison.OrdinalIgnoreCase)) return false;
        if (norm.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("BepInEx/patchers/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("EscapeFromTarkov_Data/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return allowServerMods && IsServerModPath(norm);
    }

    private static bool IsServerModPath(string normPath) =>
        normPath.StartsWith("SPT_Runtime/user/mods/", StringComparison.OrdinalIgnoreCase) &&
        !normPath.StartsWith("SPT_Runtime/user/mods/EbiFetch/", StringComparison.OrdinalIgnoreCase);

    private IEnumerable<string> FindUnmanagedRemovals(
        ManifestDto manifest,
        Dictionary<string, DesiredClientFile> desired,
        bool isHeadless)
    {
        var desiredTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in desired.Keys)
        {
            string? top = TryGetTopModDir(rel);
            if (top is not null) desiredTopDirs.Add(top);
        }

        bool isColocated = IsColocatedServerRoot();
        var serverHostedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var serverHostedTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (isColocated && manifest.Mods is not null)
        {
            foreach (var mod in manifest.Mods.Values)
            {
                if (mod?.Files is null) continue;
                foreach (var f in mod.Files)
                {
                    if (!string.Equals(f.Side, "client", StringComparison.OrdinalIgnoreCase)) continue;
                    string norm = NormalizeRelativePath(f.RelativePath);
                    if (!IsAllowedClientRelativePath(norm)) continue;
                    serverHostedFiles.Add(norm);
                    string? top = TryGetTopModDir(norm);
                    if (top is not null) serverHostedTopDirs.Add(top);
                }
            }
        }

        foreach (string sub in new[] { "BepInEx/plugins", "BepInEx/patchers" })
        {
            string dir = Path.Combine(_sptRoot, sub.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (string fullPath in files)
            {
                string rel = NormalizeRelativePath(fullPath.Substring(_sptRoot.Length));
                if (!IsAllowedClientRelativePath(rel)) continue;
                if (desired.ContainsKey(rel) || IsProtectedStrictPath(rel, isHeadless)) continue;
                if (isColocated && serverHostedFiles.Contains(rel)) continue;

                string? top = TryGetTopModDir(rel);
                bool isExecutable = rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                                    rel.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                bool inOwnedDir = top is not null &&
                                  (desiredTopDirs.Contains(top) || (isColocated && serverHostedTopDirs.Contains(top)));

                if (isExecutable || (top is not null && !inOwnedDir))
                {
                    yield return rel;
                }
            }
        }
    }

    private bool IsColocatedServerRoot() =>
        File.Exists(Path.Combine(_sptRoot, "SPT_Runtime", "user", "mods", "EbiFetch", "data", "manifest.json")) ||
        File.Exists(Path.Combine(_sptRoot, "SPT", "user", "mods", "EbiFetch", "data", "manifest.json"));

    private static string? TryGetTopModDir(string normPath)
    {
        var parts = normPath.Split('/');
        if (parts.Length >= 4 &&
            parts[0].Equals("BepInEx", StringComparison.OrdinalIgnoreCase) &&
            (parts[1].Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("patchers", StringComparison.OrdinalIgnoreCase)))
        {
            return $"{parts[0]}/{parts[1]}/{parts[2]}";
        }

        return null;
    }

    private static bool IsProtectedStrictPath(string normPath, bool isHeadless) =>
        normPath.Equals(SelfPluginRelativePath, StringComparison.OrdinalIgnoreCase) ||
        normPath.StartsWith("BepInEx/plugins/spt/", StringComparison.OrdinalIgnoreCase) ||
        normPath.StartsWith("BepInEx/plugins/sptushonka/", StringComparison.OrdinalIgnoreCase) ||
        normPath.Equals("BepInEx/patchers/spt-prepatch.dll", StringComparison.OrdinalIgnoreCase) ||
        normPath.Equals("BepInEx/patchers/sptushonka-prepatch.dll", StringComparison.OrdinalIgnoreCase) ||
        normPath.StartsWith("BepInEx/plugins/Fika/Fika.Headless", StringComparison.OrdinalIgnoreCase) ||
        normPath.StartsWith("BepInEx/plugins/Fika/LICENSE-HEADLESS", StringComparison.OrdinalIgnoreCase) ||
        (isHeadless && normPath.StartsWith("BepInEx/plugins/Fika/Fika.Core", StringComparison.OrdinalIgnoreCase)) ||
        normPath.EndsWith(OldFileSuffix, StringComparison.OrdinalIgnoreCase) ||
        normPath.EndsWith(PartFileSuffix, StringComparison.OrdinalIgnoreCase);

    private static readonly string[] SeedableConfigExtensions =
    {
        ".cfg", ".json", ".jsonc", ".ini", ".toml", ".yaml", ".yml", ".xml"
    };

    private static bool IsSeedIfMissingConfig(DesiredClientFile file)
    {
        if (!string.Equals(file.ConfigPolicy, "seed_if_missing", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (file.RelativePath.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) ||
            file.RelativePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!file.RelativePath.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string ext in SeedableConfigExtensions)
        {
            if (file.RelativePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class DownloadStage : IDisposable
    {
        public string FullName { get; }
        public DownloadStage(string configDir)
        {
            FullName = Path.Combine(configDir, ".ebifetch-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(FullName);
        }
        public void Dispose()
        {
            try { Directory.Delete(FullName, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<string> DownloadAndVerifyFileAsync(
        string baseUrl,
        DesiredClientFile file,
        string destPath,
        CancellationToken cancellationToken,
        string? profileId = null)
    {
        string destDir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(destDir);

        string partPath = destPath + PartFileSuffix;
        string encodedPath = string.Join("/", file.RelativePath.Split('/').Select(Uri.EscapeDataString));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/ebifetch/api/files/{encodedPath}");
            AttachProfileCookie(req, profileId);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            string actualHash;
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await dst.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                }

                actualHash = ToLowerHex(hasher.GetHashAndReset());
            }

            if (!string.IsNullOrEmpty(file.Sha256) &&
                !string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"SHA-256 mismatch for '{file.RelativePath}': expected {file.Sha256}, got {actualHash}.");
            }

            MoveIntoPlace(partPath, destPath);
            return actualHash;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { /* ignore */ }
            throw;
        }
    }

    private void MoveIntoPlace(string partPath, string destPath)
    {
        try
        {
            PrefsStore.ReplaceAtomically(partPath, destPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Running game/BepInEx may lock loaded DLLs on Windows: rename existing file aside first.
            if (File.Exists(destPath))
            {
                string aside = $"{destPath}.{Guid.NewGuid():N}{OldFileSuffix}";
                File.Move(destPath, aside);
                try { File.Move(partPath, destPath); }
                catch { File.Move(aside, destPath); throw; }
                return;
            }

            File.Move(partPath, destPath);
        }
    }

    private void BackupAndRemoveFile(string relPath, string fullPath, ref string? backupRunDir)
    {
        backupRunDir ??= Path.Combine(
            _prefsStore.ConfigDir,
            BackupsDirName,
            DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));

        string backupPath = Path.Combine(backupRunDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            File.Move(fullPath, backupPath, overwrite: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cross-volume or Windows-locked DLL fallback: best-effort copy to backup, then delete or stage aside.
            try { File.Copy(fullPath, backupPath, overwrite: true); } catch { /* best effort */ }
        }

        DeleteOrStageOld(fullPath);
    }

    private void PruneOldBackups()
    {
        string backupsRoot = Path.Combine(_prefsStore.ConfigDir, BackupsDirName);
        if (!Directory.Exists(backupsRoot))
        {
            return;
        }

        try
        {
            var oldDirs = Directory.EnumerateDirectories(backupsRoot)
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                .Skip(MaxBackupRuns)
                .ToList();

            foreach (string dir in oldDirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void DeleteOrStageOld(string fullPath)
    {
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string aside = $"{fullPath}.{Guid.NewGuid():N}{OldFileSuffix}";
            File.Move(fullPath, aside);
        }
    }

    private void PruneEmptyUnmanagedDirs()
    {
        foreach (string sub in new[] { "BepInEx/plugins", "BepInEx/patchers" })
        {
            string root = Path.Combine(_sptRoot, sub.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> dirs;
            try
            {
                // Deepest-first so nested empty folders collapse cleanly to their parent.
                dirs = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                    .OrderByDescending(d => d.Length)
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (string dir in dirs)
            {
                string rel = NormalizeRelativePath(dir.Substring(_sptRoot.Length));
                if (rel.Equals("BepInEx/plugins/spt", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("BepInEx/plugins/spt/", StringComparison.OrdinalIgnoreCase) ||
                    rel.Equals("BepInEx/plugins/sptushonka", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("BepInEx/plugins/sptushonka/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch { /* ignore locked or race-modified folders */ }
            }
        }
    }

    private void PruneEmptyParents(string? dirPath)
    {
        var protectedRoots = new HashSet<string>(
            new[]
            {
                Path.GetFullPath(_sptRoot),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx")),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx", "plugins")),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx", "config")),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx", "patchers")),
                Path.GetFullPath(Path.Combine(_sptRoot, "EscapeFromTarkov_Data")),
                Path.GetFullPath(Path.Combine(_sptRoot, "EscapeFromTarkov_Data", "Managed")),
                Path.GetFullPath(Path.Combine(_sptRoot, "EscapeFromTarkov_Data", "StreamingAssets")),
                Path.GetFullPath(Path.Combine(_sptRoot, "EscapeFromTarkov_Data", "Plugins")),
                Path.GetFullPath(Path.Combine(_sptRoot, "SPT_Runtime")),
                Path.GetFullPath(Path.Combine(_sptRoot, "SPT_Runtime", "user")),
                Path.GetFullPath(Path.Combine(_sptRoot, "SPT_Runtime", "user", "mods"))
            },
            StringComparer.OrdinalIgnoreCase);

        string? current = dirPath is null ? null : Path.GetFullPath(dirPath);
        while (!string.IsNullOrEmpty(current) && !protectedRoots.Contains(current))
        {
            if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
            {
                break;
            }

            try { Directory.Delete(current); }
            catch { break; }

            current = Path.GetDirectoryName(current);
        }
    }

    private string ResolveSafeClientPath(string relativePath, bool allowServerMods = false)
    {
        string norm = NormalizeRelativePath(relativePath);
        if (!IsAllowedClientRelativePath(norm, allowServerMods))
        {
            throw new InvalidOperationException($"Refusing unsafe client path '{relativePath}'.");
        }

        string full = Path.GetFullPath(Path.Combine(_sptRoot, norm.Replace('/', Path.DirectorySeparatorChar)));
        string rootWithSep = _sptRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? _sptRoot
            : _sptRoot + Path.DirectorySeparatorChar;

        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path '{relativePath}' escapes SPT root.");
        }

        return full;
    }

    private static string ComputeFileSha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ToLowerHex(sha.ComputeHash(fs));
    }

    private static string ToLowerHex(byte[] bytes)
    {
        var chars = new char[bytes.Length * 2];
        const string hex = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[i * 2] = hex[bytes[i] >> 4];
            chars[i * 2 + 1] = hex[bytes[i] & 0xF];
        }
        return new string(chars);
    }

    private static string NormalizeRelativePath(string path) =>
        (path ?? string.Empty).Replace('\\', '/').TrimStart('/');

    private static string NormalizeServerUrl(string url) =>
        url.Trim().TrimEnd('/');
}
