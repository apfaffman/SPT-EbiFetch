using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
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
    public bool RestartRequired { get; set; }
    public List<string> RestartTriggerFiles { get; set; } = new List<string>();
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
        foreach (string sub in new[] { "BepInEx/plugins", "BepInEx/config", "BepInEx/patchers" })
        {
            string dir = Path.Combine(_sptRoot, sub.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) continue;

            try
            {
                foreach (string old in Directory.EnumerateFiles(dir, "*" + OldFileSuffix, SearchOption.AllDirectories))
                {
                    try { File.Delete(old); } catch { /* ignore still-locked files */ }
                }
            }
            catch
            {
                // Best-effort startup sweep.
            }
        }
    }

    public async Task<ManifestDto> FetchManifestAsync(string serverUrl, CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeServerUrl(serverUrl);
        using var resp = await _http.GetAsync($"{baseUrl}/ebifetch/api/manifest", cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonConvert.DeserializeObject<ManifestDto>(json) ?? new ManifestDto();
    }

    public static Dictionary<string, DesiredClientFile> ComputeDesiredFiles(ManifestDto manifest, ClientPrefs prefs)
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

            bool include =
                string.Equals(mod.Tier, "enforced", StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(mod.Tier, "optional", StringComparison.OrdinalIgnoreCase) && enabledOptional.Contains(modId));

            if (!include) continue; // ignores headless and opted-out optional mods

            foreach (var file in mod.Files)
            {
                if (!string.Equals(file.Side, "client", StringComparison.OrdinalIgnoreCase)) continue;
                string norm = NormalizeRelativePath(file.RelativePath);
                if (!IsAllowedClientRelativePath(norm)) continue;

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
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prefs.ServerUrl))
        {
            throw new InvalidOperationException("serverUrl is not configured.");
        }

        string baseUrl = NormalizeServerUrl(prefs.ServerUrl);
        SweepOldFiles();

        progress?.Report(new SyncProgress { Phase = "Fetching server manifest..." });
        ManifestDto manifest = await FetchManifestAsync(baseUrl, cancellationToken).ConfigureAwait(false);

        var desired = ComputeDesiredFiles(manifest, prefs);
        var prevLedger = _prefsStore.LoadLedger();
        var prevManaged = new HashSet<string>(prevLedger.ManagedFiles, StringComparer.OrdinalIgnoreCase);

        var toDownload = new List<(DesiredClientFile File, bool Existed)>();
        var nextManaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skippedConfigs = 0;

        progress?.Report(new SyncProgress { Phase = "Checking local files...", Total = desired.Count });
        int checkedCount = 0;

        foreach (var entry in desired.Values.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = ResolveSafeClientPath(entry.RelativePath);
            bool exists = File.Exists(fullPath);

            if (exists && IsSeedIfMissingConfig(entry))
            {
                skippedConfigs++;
                if (prevManaged.Contains(entry.RelativePath))
                {
                    nextManaged.Add(entry.RelativePath);
                }
                checkedCount++;
                continue;
            }

            if (exists && string.Equals(ComputeFileSha256(fullPath), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                nextManaged.Add(entry.RelativePath);
                checkedCount++;
                continue;
            }

            toDownload.Add((entry, exists));
            checkedCount++;
            progress?.Report(new SyncProgress
            {
                Phase = "Checking local files...",
                Completed = checkedCount,
                Total = desired.Count,
                CurrentFile = entry.RelativePath
            });
        }

        var toRemove = prevManaged
            .Where(p => !desired.ContainsKey(p) &&
                        IsAllowedClientRelativePath(p) &&
                        !p.Equals(SelfPluginRelativePath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new SyncResult
        {
            Manifest = manifest,
            SkippedConfig = skippedConfigs
        };

        // Download missing or mismatched files concurrently (bounded).
        int dlDone = 0;
        var dlLock = new object();
        using var sem = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);

        var tasks = toDownload.Select(async item =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DownloadAndVerifyFileAsync(baseUrl, item.File, cancellationToken).ConfigureAwait(false);
                lock (dlLock)
                {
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

        // Remove previously managed files that are no longer desired.
        foreach (string rel in toRemove)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = ResolveSafeClientPath(rel);
            if (!File.Exists(fullPath)) continue;

            DeleteOrStageOld(fullPath);
            PruneEmptyParents(Path.GetDirectoryName(fullPath));
            result.Removed++;

            if (TriggersRestart(rel))
            {
                result.RestartRequired = true;
                result.RestartTriggerFiles.Add(rel);
            }
        }

        _prefsStore.SaveLedger(nextManaged);
        progress?.Report(new SyncProgress
        {
            Phase = "Sync complete",
            Completed = toDownload.Count,
            Total = toDownload.Count
        });

        return result;
    }

    public static bool TriggersRestart(string relativePath)
    {
        string norm = NormalizeRelativePath(relativePath);
        return norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
               norm.StartsWith("BepInEx/patchers/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedClientRelativePath(string relativePath)
    {
        string norm = NormalizeRelativePath(relativePath);
        if (norm.Length == 0 || norm.Contains("..") || norm.Contains('\0')) return false;
        if (norm.Length >= 2 && char.IsLetter(norm[0]) && norm[1] == ':') return false;

        return norm.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase) ||
               norm.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) ||
               norm.StartsWith("BepInEx/patchers/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSeedIfMissingConfig(DesiredClientFile file) =>
        string.Equals(file.ConfigPolicy, "seed_if_missing", StringComparison.OrdinalIgnoreCase) &&
        (file.RelativePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) ||
         file.RelativePath.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase));

    private async Task DownloadAndVerifyFileAsync(string baseUrl, DesiredClientFile file, CancellationToken cancellationToken)
    {
        string destPath = ResolveSafeClientPath(file.RelativePath);
        string destDir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(destDir);

        string partPath = destPath + PartFileSuffix;
        string encodedPath = string.Join("/", file.RelativePath.Split('/').Select(Uri.EscapeDataString));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/ebifetch/api/files/{encodedPath}");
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
            }

            File.Move(partPath, destPath);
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

    private void PruneEmptyParents(string? dirPath)
    {
        var protectedRoots = new HashSet<string>(
            new[]
            {
                Path.GetFullPath(_sptRoot),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx")),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx", "plugins")),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx", "config")),
                Path.GetFullPath(Path.Combine(_sptRoot, "BepInEx", "patchers"))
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

    private string ResolveSafeClientPath(string relativePath)
    {
        string norm = NormalizeRelativePath(relativePath);
        if (!IsAllowedClientRelativePath(norm))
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
