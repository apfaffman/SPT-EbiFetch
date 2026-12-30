using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using EbiFetch.Server.Models;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;

namespace EbiFetch.Server.Services;

public sealed record ArchiveRawEntry(
    string RawPath,
    long UncompressedSize,
    long CompressedSize,
    bool IsDirectory,
    bool IsSymlink);

public sealed record NormalizedArchiveFile(
    string RawPath,
    string RelativePath,
    string Side);

public sealed record NormalizedArchivePlan(
    IReadOnlyList<NormalizedArchiveFile> Files,
    IReadOnlyList<string> DiscardedClutter);

/// <summary>
/// Inspects, validates, normalizes, and extracts .zip and .7z mod archives.
/// Rejects path traversal, symlinks, zip bombs, and files outside tracked SPT/BepInEx roots
/// before writing a single byte to disk.
/// </summary>
public static partial class ArchiveNormalizer
{
    public const int MaxEntries = 20_000;
    public const long MaxUnpackedBytes = 16L * 1024 * 1024 * 1024; // 16 GiB
    public const long MaxCompressionRatio = 200;
    public static readonly TimeSpan SevenZipExtractionTimeout = TimeSpan.FromMinutes(20);
    private const long RatioFloorBytes = 1024 * 1024; // 1 MiB
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlink = 0xA000;

    private static readonly string[] CanonicalBepInExSubdirs = ["plugins", "config", "patchers"];

    [GeneratedRegex(@"\b(\d{1,3})%")]
    private static partial Regex PercentRegex();

    internal enum ArchiveFormat { Unknown, Zip, SevenZip }

    internal static ArchiveFormat GetArchiveFormat(string archivePath) => DetectArchiveFormat(archivePath);

    /// <summary>
    /// Locates a native 7-Zip binary in priority order:
    /// 1) explicit config override, 2) bundled modFolder/tools, 3) system PATH.
    /// </summary>
    public static string? FindSevenZipExecutable(string modFolder, string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath.Trim()))
        {
            return Path.GetFullPath(configuredPath.Trim());
        }

        string toolsDir = Path.Combine(modFolder, "tools");
        var bundledCandidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                bundledCandidates.Add(Path.Combine(toolsDir, "win-x64", "7za.exe"));
                bundledCandidates.Add(Path.Combine(toolsDir, "win-x64", "7z.exe"));
            }
            bundledCandidates.Add(Path.Combine(toolsDir, "7za.exe"));
            bundledCandidates.Add(Path.Combine(toolsDir, "7z.exe"));
        }
        else if (OperatingSystem.IsLinux())
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            {
                bundledCandidates.Add(Path.Combine(toolsDir, "linux-x64", "7zzs"));
                bundledCandidates.Add(Path.Combine(toolsDir, "linux-x64", "7zz"));
            }
            bundledCandidates.Add(Path.Combine(toolsDir, "7zzs"));
            bundledCandidates.Add(Path.Combine(toolsDir, "7zz"));
        }

        foreach (string candidate in bundledCandidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        string[] pathNames = OperatingSystem.IsWindows()
            ? ["7za.exe", "7z.exe"]
            : ["7zzs", "7zz", "7z", "7za"];

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string name in pathNames)
                {
                    string candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts a pre-validated .7z archive using a native 7-Zip binary with multi-threading enabled.
    /// Ensures +x permissions on Unix (and falls back to copying into system temp if the mod share is mounted noexec).
    /// </summary>
    public static async Task ExtractSevenZipNativeAsync(
        string exePath,
        string archivePath,
        string outputDir,
        Action<int>? onPercent,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(outputDir);
        string runnableExe = PrepareExecutable(exePath);

        try
        {
            await RunSevenZipProcessAsync(runnableExe, archivePath, outputDir, onPercent, cancellationToken);
        }
        catch (System.ComponentModel.Win32Exception) when (!OperatingSystem.IsWindows())
        {
            // Mod folder on Unraid/Docker may be mounted noexec: stage a copy into local /tmp and retry once.
            string tmpExe = Path.Combine(Path.GetTempPath(), $"ebifetch-{Path.GetFileName(exePath)}");
            File.Copy(exePath, tmpExe, overwrite: true);
            EnsureUnixExecutable(tmpExe);
            await RunSevenZipProcessAsync(tmpExe, archivePath, outputDir, onPercent, cancellationToken);
        }
    }

    private static string PrepareExecutable(string exePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            EnsureUnixExecutable(exePath);
        }

        return exePath;
    }

    private static void EnsureUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
            {
                File.SetUnixFileMode(
                    path,
                    mode | UnixFileMode.UserRead | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        catch
        {
            // Ignore if filesystem does not support chmod (e.g. CIFS/FAT); process start will fall back if needed.
        }
    }

    private static async Task RunSevenZipProcessAsync(
        string exePath,
        string archivePath,
        string outputDir,
        Action<int>? onPercent,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("x");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-bsp1");
        psi.ArgumentList.Add("-mmt=on");
        psi.ArgumentList.Add("-snl-");
        psi.ArgumentList.Add("-snh-");
        psi.ArgumentList.Add($"-o{outputDir}");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(archivePath);

        using var proc = Process.Start(psi)
                         ?? throw new InvalidOperationException($"Failed to start '{exePath}'.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(SevenZipExtractionTimeout);
        CancellationToken effectiveCt = timeoutCts.Token;

        using var reg = effectiveCt.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        });

        var stderrTask = proc.StandardError.ReadToEndAsync(effectiveCt);
        var stdoutTask = Task.Run(async () =>
        {
            int lastPct = -1;
            var buf = new char[256];
            var sb = new System.Text.StringBuilder();
            while (true)
            {
                int n = await proc.StandardOutput.ReadAsync(buf, 0, buf.Length);
                if (n <= 0) break;

                for (int i = 0; i < n; i++)
                {
                    char c = buf[i];
                    if (c == '%')
                    {
                        sb.Append(c);
                        var m = PercentRegex().Match(sb.ToString());
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
                        {
                            pct = Math.Clamp(pct, 0, 100);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                onPercent?.Invoke(pct);
                            }
                        }
                        sb.Clear();
                    }
                    else if (c is '\r' or '\n' or '\b')
                    {
                        sb.Clear();
                    }
                    else if (sb.Length < 64)
                    {
                        sb.Append(c);
                    }
                }
            }
        }, effectiveCt);

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(effectiveCt));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Native 7-Zip extraction timed out after {SevenZipExtractionTimeout.TotalMinutes:0} minutes.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (proc.ExitCode != 0)
        {
            string err = stderrTask.Result.Trim();
            throw new InvalidDataException(
                $"Native 7-Zip exited with code {proc.ExitCode}{(string.IsNullOrEmpty(err) ? "" : $": {err}")}");
        }
    }

    public static bool IsSupportedArchive(string fileName)
    {
        string ext = Path.GetExtension(fileName);
        return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".7z", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<ArchiveRawEntry> ListEntries(string archivePath) =>
        DetectArchiveFormat(archivePath) switch
        {
            ArchiveFormat.SevenZip => ListSevenZip(archivePath),
            ArchiveFormat.Zip => ListZip(archivePath),
            _ => throw new InvalidDataException(
                $"File '{Path.GetFileName(archivePath)}' is not a valid .zip or .7z archive.")
        };

    private static ArchiveFormat DetectArchiveFormat(string archivePath)
    {
        Span<byte> header = stackalloc byte[6];
        int read;
        using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            read = fs.Read(header);
        }

        // 7z signature: 37 7A BC AF 27 1C
        if (read >= 6 &&
            header[0] == 0x37 && header[1] == 0x7A && header[2] == 0xBC &&
            header[3] == 0xAF && header[4] == 0x27 && header[5] == 0x1C)
        {
            return ArchiveFormat.SevenZip;
        }

        // ZIP signatures: PK\x03\x04 (normal), PK\x05\x06 (empty), PK\x07\x08 (spanned)
        if (read >= 4 &&
            header[0] == 0x50 && header[1] == 0x4B &&
            ((header[2] == 0x03 && header[3] == 0x04) ||
             (header[2] == 0x05 && header[3] == 0x06) ||
             (header[2] == 0x07 && header[3] == 0x08)))
        {
            return ArchiveFormat.Zip;
        }

        return ArchiveFormat.Unknown;
    }

    /// <summary>
    /// Validates and normalizes an archive's entry listing.
    /// Returns a human-readable error message on refusal, or null when <paramref name="plan"/> is ready.
    /// </summary>
    public static string? BuildPlan(
        IReadOnlyList<ArchiveRawEntry> entries,
        Func<string, bool> isProtectedPath,
        out NormalizedArchivePlan? plan) =>
        BuildPlan(entries, isProtectedPath, ignoreUntrackedFiles: false, out plan, out _, out _);

    public static string? BuildPlan(
        IReadOnlyList<ArchiveRawEntry> entries,
        Func<string, bool> isProtectedPath,
        bool ignoreUntrackedFiles,
        out NormalizedArchivePlan? plan,
        out IReadOnlyList<string> untrackedFiles,
        out int installableFileCount)
    {
        plan = null;
        untrackedFiles = [];
        installableFileCount = 0;
        if (entries.Count == 0)
        {
            return "Archive is empty.";
        }

        if (entries.Count > MaxEntries)
        {
            return $"Archive contains {entries.Count} entries, exceeding limit of {MaxEntries}.";
        }

        var files = new List<NormalizedArchiveFile>();
        var discarded = new List<string>();
        var untracked = new List<string>();
        var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalUnpacked = 0;

        foreach (var entry in entries)
        {
            if (entry.IsSymlink)
            {
                return $"Refusing symbolic link '{entry.RawPath}' in archive.";
            }

            if (!TryCleanArchivePath(entry.RawPath, out string cleaned))
            {
                return $"Refusing unsafe archive path '{entry.RawPath}'.";
            }

            if (entry.IsDirectory || cleaned.Length == 0)
            {
                continue;
            }

            if (entry.UncompressedSize < 0)
            {
                return $"Entry '{entry.RawPath}' reports negative size.";
            }

            totalUnpacked += entry.UncompressedSize;
            if (totalUnpacked > MaxUnpackedBytes)
            {
                return $"Archive unpacked size exceeds limit of {MaxUnpackedBytes / (1024 * 1024 * 1024)} GiB.";
            }

            if (entry.UncompressedSize >= RatioFloorBytes &&
                entry.CompressedSize > 0 &&
                entry.UncompressedSize / entry.CompressedSize > MaxCompressionRatio)
            {
                return $"Entry '{entry.RawPath}' exceeds safe compression ratio ({MaxCompressionRatio}:1).";
            }

            if (IsClutterPath(cleaned))
            {
                discarded.Add(cleaned);
                continue;
            }

            if (!TryNormalizeTrackedPath(cleaned, out string canonical, out string side))
            {
                if (IsRootOnlyLicensePath(cleaned))
                {
                    discarded.Add(cleaned);
                    continue;
                }

                untracked.Add(cleaned);
                continue;
            }

            if (isProtectedPath(canonical))
            {
                return $"Archive attempts to overwrite protected EbiFetch folder at '{canonical}'.";
            }

            if (!seenDestinations.Add(canonical))
            {
                return $"Archive contains duplicate destination path '{canonical}'.";
            }

            files.Add(new NormalizedArchiveFile(entry.RawPath, canonical, side));
        }

        installableFileCount = files.Count;
        if (files.Count == 0)
        {
            if (untracked.Count > 0)
            {
                return $"Entry '{untracked[0]}' is outside tracked roots (SPT_Runtime/user/mods, BepInEx/plugins, BepInEx/config, BepInEx/patchers, EscapeFromTarkov_Data).";
            }

            return "Archive contains no installable files under tracked mod directories.";
        }

        if (untracked.Count > 0)
        {
            if (!ignoreUntrackedFiles)
            {
                untrackedFiles = untracked;
                return $"Entry '{untracked[0]}' is outside tracked roots (SPT_Runtime/user/mods, BepInEx/plugins, BepInEx/config, BepInEx/patchers, EscapeFromTarkov_Data).";
            }

            discarded.AddRange(untracked);
        }

        plan = new NormalizedArchivePlan(files, discarded);
        return null;
    }

    /// <summary>
    /// Single-pass streaming extraction (critical for solid .7z archives) for entries selected by <paramref name="plan"/>.
    /// </summary>
    public static void ForEachPlannedFile(
        string archivePath,
        NormalizedArchivePlan plan,
        Action<NormalizedArchiveFile, Stream> visit)
    {
        var lookup = plan.Files.ToDictionary(f => f.RawPath, StringComparer.Ordinal);
        var format = DetectArchiveFormat(archivePath);

        if (format == ArchiveFormat.SevenZip)
        {
            using var archive = (SevenZipArchive)SevenZipArchive.OpenArchive(archivePath, new ReaderOptions());
            // ExtractAllEntries() streams solid LZMA2 blocks sequentially in O(N);
            // calling entry.OpenEntryStream() per entry re-decompresses from byte 0 on every file (O(N^2)).
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                var entry = reader.Entry;
                if (entry.IsDirectory || entry.Key is null || !lookup.TryGetValue(entry.Key, out var planned))
                {
                    continue;
                }

                using var stream = reader.OpenEntryStream();
                visit(planned, stream);
            }

            return;
        }

        if (format != ArchiveFormat.Zip)
        {
            throw new InvalidDataException(
                $"File '{Path.GetFileName(archivePath)}' is not a valid .zip or .7z archive.");
        }

        using var zip = ZipFile.OpenRead(archivePath);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            if (!lookup.TryGetValue(entry.FullName, out var planned))
            {
                continue;
            }

            using var stream = entry.Open();
            visit(planned, stream);
        }
    }

    internal static bool TryCleanArchivePath(string rawPath, out string cleaned)
    {
        cleaned = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0'))
        {
            return false;
        }

        string posix = rawPath.Replace('\\', '/');
        if (posix.StartsWith('/') || posix.Contains(':'))
        {
            return false;
        }

        var parts = posix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                return false;
            }

            kept.Add(part);
        }

        cleaned = string.Join('/', kept);
        return true;
    }

    internal static bool IsClutterPath(string posixPath)
    {
        var segments = posixPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        foreach (string seg in segments)
        {
            if (seg.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase) ||
                seg.StartsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string fileName = segments[^1];
        if (fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase);
    }

    // Preserve LICENSE* inside tracked mod directories; only discard orphan root-level LICENSE* outside tracked roots.
    private static bool IsRootOnlyLicensePath(string posixPath)
    {
        int slash = posixPath.LastIndexOf('/');
        string fileName = slash >= 0 ? posixPath[(slash + 1)..] : posixPath;
        return fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strips arbitrary top-level wrapper folders down to tracked roots and canonicalizes root casing:
    /// - BepInEx/(plugins|config|patchers)/... -> side: "client"
    /// - EscapeFromTarkov_Data/...             -> side: "client"
    /// - (SPT_Runtime/|SPT/)?user/mods/...      -> SPT_Runtime/user/mods/..., side: "server"
    /// </summary>
    internal static bool TryNormalizeTrackedPath(string posixPath, out string canonical, out string side)
    {
        canonical = string.Empty;
        side = string.Empty;

        var segments = posixPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            // Match BepInEx/{plugins,config,patchers}/<file...>
            if (segments[i].Equals("BepInEx", StringComparison.OrdinalIgnoreCase) && i + 2 < segments.Length)
            {
                string? matchedSub = Array.Find(
                    CanonicalBepInExSubdirs,
                    s => s.Equals(segments[i + 1], StringComparison.OrdinalIgnoreCase));
                if (matchedSub is not null)
                {
                    string remainder = string.Join('/', segments[(i + 2)..]);
                    canonical = $"BepInEx/{matchedSub}/{remainder}";
                    side = FileSides.Client;
                    return true;
                }
            }

            // Match EscapeFromTarkov_Data/<file...>
            if (segments[i].Equals("EscapeFromTarkov_Data", StringComparison.OrdinalIgnoreCase) && i + 1 < segments.Length)
            {
                string remainder = string.Join('/', segments[(i + 1)..]);
                canonical = $"EscapeFromTarkov_Data/{remainder}";
                side = FileSides.Client;
                return true;
            }

            // Match user/mods/<file...> (with or without leading SPT_Runtime/ or SPT/ or arbitrary wrapper)
            if (segments[i].Equals("user", StringComparison.OrdinalIgnoreCase) &&
                i + 2 < segments.Length &&
                segments[i + 1].Equals("mods", StringComparison.OrdinalIgnoreCase))
            {
                string remainder = string.Join('/', segments[(i + 2)..]);
                canonical = $"{ServerPathService.CanonicalServerDir}/user/mods/{remainder}";
                side = FileSides.Server;
                return true;
            }
        }

        return false;
    }

    private static List<ArchiveRawEntry> ListZip(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var list = new List<ArchiveRawEntry>(zip.Entries.Count);
        foreach (var entry in zip.Entries)
        {
            int mode = entry.ExternalAttributes >> 16;
            bool isSymlink = (mode & UnixFileTypeMask) == UnixSymlink;
            bool isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            list.Add(new ArchiveRawEntry(entry.FullName, entry.Length, entry.CompressedLength, isDir, isSymlink));
        }

        return list;
    }

    private static List<ArchiveRawEntry> ListSevenZip(string archivePath)
    {
        using var archive = (SevenZipArchive)SevenZipArchive.OpenArchive(archivePath, new ReaderOptions());
        var list = new List<ArchiveRawEntry>();
        foreach (var entry in archive.Entries)
        {
            string key = entry.Key ?? string.Empty;
            bool isSymlink = !string.IsNullOrEmpty(entry.LinkTarget);
            list.Add(new ArchiveRawEntry(key, entry.Size, entry.CompressedSize, entry.IsDirectory, isSymlink));
        }

        return list;
    }
}
