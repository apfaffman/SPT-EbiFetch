using System.IO.Compression;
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
public static class ArchiveNormalizer
{
    public const int MaxEntries = 20_000;
    public const long MaxUnpackedBytes = 16L * 1024 * 1024 * 1024; // 16 GiB
    public const long MaxCompressionRatio = 200;
    private const long RatioFloorBytes = 1024 * 1024; // 1 MiB
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlink = 0xA000;

    private static readonly string[] CanonicalBepInExSubdirs = ["plugins", "config", "patchers"];

    private enum ArchiveFormat { Unknown, Zip, SevenZip }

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
        out NormalizedArchivePlan? plan)
    {
        plan = null;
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
                return $"Entry '{entry.RawPath}' is outside tracked roots (SPT_Runtime/user/mods, BepInEx/plugins, BepInEx/config, BepInEx/patchers, EscapeFromTarkov_Data).";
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

        if (files.Count == 0)
        {
            return "Archive contains no installable files under tracked mod directories.";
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
        if (posix.StartsWith('/') || (posix.Length >= 2 && char.IsLetter(posix[0]) && posix[1] == ':'))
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
        return fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase);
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
