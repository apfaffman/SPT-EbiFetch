using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace PFAFFO.EbiFetch.Services;

/// <summary>
/// Compresses and uploads BepInEx/LogOutput.log, LogOutput-prev.log, Unity Player.log, and Player-prev.log
/// to the EbiFetch server under POST /ebifetch/api/logs/{profileId}.
/// </summary>
public sealed class LogUploader
{
    private const string RelativePlayerLogSubpath = "AppData/LocalLow/Battlestate Games/EscapeFromTarkov/Player.log";
    private const int MaxLogReadBytes = 8 * 1024 * 1024; // 8 MiB tail ceiling (under server's 10 MiB decompressed cap)
    private const int MaxTotalCompressedBytes = 1900 * 1024; // ~1.86 MiB budget under server's 2 MiB multipart cap
    private const int MinTailSliceBytes = 256 * 1024; // 256 KiB floor when shrinking oversized logs

    private readonly HttpClient _http;

    public LogUploader(HttpClient httpClient)
    {
        _http = httpClient;
    }

    /// <summary>
    /// Copies the live BepInEx/LogOutput.log to BepInEx/LogOutput-prev.log (called on quit) so the
    /// next startup can upload the completed session before BepInEx truncates LogOutput.log.
    /// </summary>
    public static bool SnapshotLogOutput(string bepInExRoot)
    {
        try
        {
            string src = Path.Combine(bepInExRoot, "LogOutput.log");
            if (!File.Exists(src)) return false;

            string dst = Path.Combine(bepInExRoot, "LogOutput-prev.log");
            using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (inFs.Length == 0) return false;
            if (inFs.Length > MaxLogReadBytes)
            {
                inFs.Seek(-MaxLogReadBytes, SeekOrigin.End);
            }

            using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
            inFs.CopyTo(outFs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<string>> UploadAsync(
        string serverUrl,
        string profileId,
        string? uploadToken,
        string sptRoot,
        string bepInExRoot,
        string? unityConsoleLogPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(profileId))
        {
            return Array.Empty<string>();
        }

        string logOutputPath = Path.Combine(bepInExRoot, "LogOutput.log");
        string logOutputPrevPath = Path.Combine(bepInExRoot, "LogOutput-prev.log");
        string? playerLogPath = ResolvePlayerLogPath(
            sptRoot,
            unityConsoleLogPath,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable);

        // Prioritize active session logs first, then previous-session logs, staying under the server's 2 MiB compressed cap.
        var candidates = new List<(string FilePath, string PartName)>
        {
            (logOutputPath, "LogOutput.log.gz")
        };

        if (!string.IsNullOrEmpty(playerLogPath))
        {
            candidates.Add((playerLogPath!, "Player.log.gz"));
        }

        candidates.Add((logOutputPrevPath, "LogOutput-prev.log.gz"));

        if (!string.IsNullOrEmpty(playerLogPath))
        {
            string? playerDir = Path.GetDirectoryName(playerLogPath);
            if (!string.IsNullOrEmpty(playerDir))
            {
                candidates.Add((Path.Combine(playerDir, "Player-prev.log"), "Player-prev.log.gz"));
            }
        }

        var attachments = new List<(string PartName, byte[] GzipBytes)>();
        int remainingBudget = MaxTotalCompressedBytes;
        foreach (var (filePath, partName) in candidates)
        {
            if (remainingBudget <= 0)
            {
                break;
            }

            if (TryGzipFileWithinBudget(filePath, remainingBudget, out byte[] gz))
            {
                attachments.Add((partName, gz));
                remainingBudget -= gz.Length;
            }
        }

        if (attachments.Count == 0)
        {
            return Array.Empty<string>();
        }

        string baseUrl = serverUrl.Trim().TrimEnd('/');
        string url = $"{baseUrl}/ebifetch/api/logs/{Uri.EscapeDataString(profileId.Trim())}";

        // Unity/Mono's MultipartContent.Dispose throws NRE if disposed twice, so let HttpRequestMessage own and dispose form once.
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        var form = new MultipartFormDataContent();
        req.Content = form;
        foreach (var (partName, gzBytes) in attachments)
        {
            var content = new ByteArrayContent(gzBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
            form.Add(content, "file", partName);
        }

        if (!string.IsNullOrWhiteSpace(uploadToken))
        {
            req.Headers.Add("X-EbiFetch-Token", uploadToken!.Trim());
        }

        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        return attachments.Select(a => a.PartName).ToList();
    }

    /// <summary>
    /// Resolves EscapeFromTarkov's Player.log across native Windows (AppData\LocalLow\...)
    /// and Linux/Proton Wine prefixes relative to the SPT installation directory.
    /// </summary>
    public static string? ResolvePlayerLogPath(
        string sptRoot,
        string? unityConsoleLogPath,
        string? localAppDataPath,
        Func<string, string?>? getEnv = null)
    {
        // 1. Unity's own consoleLogPath works on both native Windows and inside Wine/Proton.
        if (!string.IsNullOrWhiteSpace(unityConsoleLogPath) && File.Exists(unityConsoleLogPath))
        {
            return Path.GetFullPath(unityConsoleLogPath);
        }

        // 2. Native Windows AppData\LocalLow (derived from LocalApplicationData or USERPROFILE).
        if (!string.IsNullOrWhiteSpace(localAppDataPath))
        {
            string? appDataDir = Directory.GetParent(localAppDataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
            if (!string.IsNullOrEmpty(appDataDir))
            {
                string winCandidate = Path.Combine(appDataDir, "LocalLow", "Battlestate Games", "EscapeFromTarkov", "Player.log");
                if (File.Exists(winCandidate))
                {
                    return Path.GetFullPath(winCandidate);
                }
            }
        }

        Func<string, string?> env = getEnv ?? Environment.GetEnvironmentVariable;

        string? userProfile = env("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string profileCandidate = Path.Combine(userProfile!, RelativePlayerLogSubpath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(profileCandidate))
            {
                return Path.GetFullPath(profileCandidate);
            }
        }

        // 3. Linux / Proton / Wine prefix search (env vars + ancestors/siblings relative to SPT root).
        var prefixRoots = new List<string>();
        AddIfNotEmpty(prefixRoots, env("WINEPREFIX"));
        string? compatData = env("STEAM_COMPAT_DATA_PATH");
        if (!string.IsNullOrWhiteSpace(compatData))
        {
            prefixRoots.Add(Path.Combine(compatData!, "pfx"));
            prefixRoots.Add(compatData!);
        }

        if (!string.IsNullOrWhiteSpace(sptRoot))
        {
            AddIfNotEmpty(prefixRoots, ReadLauncherPrefixPath(sptRoot));

            var dir = new DirectoryInfo(Path.GetFullPath(sptRoot));
            for (int depth = 0; depth < 6 && dir != null; depth++, dir = dir.Parent)
            {
                prefixRoots.Add(dir.FullName);
                prefixRoots.Add(Path.Combine(dir.FullName, "pfx"));
                prefixRoots.Add(Path.Combine(dir.FullName, "prefix"));
                prefixRoots.Add(Path.Combine(dir.FullName, "wineprefix"));
            }
        }

        var found = new List<FileInfo>();
        var visitedDriveC = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string prefix in prefixRoots)
        {
            string driveC = Path.Combine(prefix, "drive_c");
            if (!Directory.Exists(driveC)) continue;

            string canonicalDriveC = Path.GetFullPath(driveC);
            if (!visitedDriveC.Add(canonicalDriveC)) continue;

            string usersDir = Path.Combine(canonicalDriveC, "users");
            if (!Directory.Exists(usersDir)) continue;

            try
            {
                foreach (string userDir in Directory.EnumerateDirectories(usersDir))
                {
                    string userName = Path.GetFileName(userDir);
                    if (string.Equals(userName, "Public", StringComparison.OrdinalIgnoreCase)) continue;

                    string candidate = Path.Combine(userDir, RelativePlayerLogSubpath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(candidate))
                    {
                        found.Add(new FileInfo(candidate));
                    }
                }
            }
            catch
            {
                // Ignore unreadable prefix directories.
            }
        }

        if (found.Count == 0)
        {
            return null;
        }

        // Prefer the most recently written Player.log across candidate Wine users.
        return found.OrderByDescending(fi => fi.LastWriteTimeUtc).First().FullName;
    }

    private static string? ReadLauncherPrefixPath(string sptRoot)
    {
        foreach (string serverDir in new[] { "SPT_Runtime", "SPT" })
        {
            string settingsPath = Path.Combine(sptRoot, serverDir, "user", "Launcher", "LauncherSettings.json");
            if (!File.Exists(settingsPath)) continue;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (doc.RootElement.TryGetProperty("LinuxSettings", out var linuxSettings) &&
                    linuxSettings.ValueKind == JsonValueKind.Object &&
                    linuxSettings.TryGetProperty("PrefixPath", out var prefixProp) &&
                    prefixProp.ValueKind == JsonValueKind.String)
                {
                    string? prefix = prefixProp.GetString();
                    if (!string.IsNullOrWhiteSpace(prefix))
                    {
                        return prefix.Trim();
                    }
                }
            }
            catch
            {
                // Ignore malformed launcher settings.
            }
        }

        return null;
    }

    private static void AddIfNotEmpty(List<string> list, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            list.Add(path!.Trim());
        }
    }

    private static bool TryGzipFileWithinBudget(string filePath, int maxCompressedBytes, out byte[] gzipped)
    {
        gzipped = Array.Empty<byte>();
        if (!File.Exists(filePath) || maxCompressedBytes <= 0)
        {
            return false;
        }

        long fileLen;
        try
        {
            fileLen = new FileInfo(filePath).Length;
        }
        catch
        {
            return false;
        }

        if (fileLen <= 0)
        {
            return false;
        }

        int tailLimit = (int)Math.Min(MaxLogReadBytes, fileLen);
        while (true)
        {
            if (!TryGzipFileTail(filePath, tailLimit, out byte[] candidate))
            {
                return false;
            }

            if (candidate.Length <= maxCompressedBytes)
            {
                gzipped = candidate;
                return true;
            }

            if (tailLimit <= MinTailSliceBytes)
            {
                return false;
            }

            tailLimit = Math.Max(MinTailSliceBytes, tailLimit / 2);
        }
    }

    private static bool TryGzipFileTail(string filePath, int maxUncompressedBytes, out byte[] gzipped)
    {
        gzipped = Array.Empty<byte>();
        try
        {
            // FileShare.ReadWrite | Delete is required because BepInEx/Unity hold log files open while running.
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0)
            {
                return false;
            }

            if (fs.Length > maxUncompressedBytes)
            {
                fs.Seek(-maxUncompressedBytes, SeekOrigin.End);
            }

            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                fs.CopyTo(gz);
            }

            gzipped = ms.ToArray();
            return gzipped.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}
