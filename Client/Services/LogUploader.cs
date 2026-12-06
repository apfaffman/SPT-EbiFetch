using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace PFAFFO.EbiFetch.Services;

/// <summary>
/// Compresses and uploads BepInEx/LogOutput.log and Unity Player.log to the EbiFetch server
/// under POST /ebifetch/api/logs/{profileId}.
/// </summary>
public sealed class LogUploader
{
    private const string RelativePlayerLogSubpath = "AppData/LocalLow/Battlestate Games/EscapeFromTarkov/Player.log";
    private const int MaxLogReadBytes = 50 * 1024 * 1024; // 50 MiB safety ceiling

    private readonly HttpClient _http;

    public LogUploader(HttpClient httpClient)
    {
        _http = httpClient;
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
        string? playerLogPath = ResolvePlayerLogPath(
            sptRoot,
            unityConsoleLogPath,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable);

        var attachments = new List<(string PartName, byte[] GzipBytes)>();
        if (TryGzipFile(logOutputPath, out byte[] logOutGz))
        {
            attachments.Add(("LogOutput.log.gz", logOutGz));
        }

        if (!string.IsNullOrEmpty(playerLogPath) && TryGzipFile(playerLogPath!, out byte[] playerGz))
        {
            attachments.Add(("Player.log.gz", playerGz));
        }

        if (attachments.Count == 0)
        {
            return Array.Empty<string>();
        }

        string baseUrl = serverUrl.Trim().TrimEnd('/');
        string url = $"{baseUrl}/ebifetch/api/logs/{Uri.EscapeDataString(profileId.Trim())}";

        using var form = new MultipartFormDataContent();
        foreach (var (partName, gzBytes) in attachments)
        {
            var content = new ByteArrayContent(gzBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
            form.Add(content, "file", partName);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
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

    private static void AddIfNotEmpty(List<string> list, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            list.Add(path!.Trim());
        }
    }

    private static bool TryGzipFile(string filePath, out byte[] gzipped)
    {
        gzipped = Array.Empty<byte>();
        if (!File.Exists(filePath))
        {
            return false;
        }

        try
        {
            // FileShare.ReadWrite | Delete is required because BepInEx/Unity hold log files open while running.
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxLogReadBytes)
            {
                fs.Seek(-MaxLogReadBytes, SeekOrigin.End);
            }

            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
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
