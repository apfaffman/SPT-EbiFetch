using System.Diagnostics;
using System.Text;
using EbiFetch.Server.Models;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public sealed record DiscoveredModItem(
    string Key,
    string DisplayName,
    string SuggestedModId,
    string SuggestedVersion,
    string RootBucket,
    string Side,
    IReadOnlyList<string> RelativePaths,
    long TotalBytes);

/// <summary>
/// Scans server SPT/BepInEx directories for unmanaged mods/files not yet tracked in manifest.json
/// so existing servers can adopt them into EbiFetch without re-downloading.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class DiskAdoptionService(ServerPathService paths)
{
    private static readonly HashSet<string> ProtectedConfigFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx/config/BepInEx.cfg",
        "BepInEx/config/ebifetch-prefs.json",
        "BepInEx/config/.ebifetch-ledger.json",
        "BepInEx/config/com.pfaffo.ebifetch.cfg",
        "BepInEx/config/PFAFFO.EbiFetch.cfg"
    };

    public IReadOnlyList<DiscoveredModItem> ScanUnmanaged(ManifestDocument manifest)
    {
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trackedTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in manifest.Mods.Values)
        {
            foreach (var f in mod.Files)
            {
                string norm = f.RelativePath.Replace('\\', '/').TrimStart('/');
                tracked.Add(norm);
                string? topDir = TryGetOwnedTopDir(norm);
                if (topDir is not null)
                {
                    trackedTopDirs.Add(topDir);
                }
            }
        }

        var items = new List<DiscoveredModItem>();

        ScanBucket(
            diskRoot: Path.Combine(paths.GameRoot, paths.ActualServerDir, "user", "mods"),
            canonicalPrefix: $"{ServerPathService.CanonicalServerDir}/user/mods",
            rootBucket: $"{ServerPathService.CanonicalServerDir}/user/mods",
            side: FileSides.Server,
            tracked: tracked,
            trackedTopDirs: trackedTopDirs,
            items: items);

        ScanBucket(
            diskRoot: Path.Combine(paths.GameRoot, "BepInEx", "plugins"),
            canonicalPrefix: "BepInEx/plugins",
            rootBucket: "BepInEx/plugins",
            side: FileSides.Client,
            tracked: tracked,
            trackedTopDirs: trackedTopDirs,
            items: items);

        ScanBucket(
            diskRoot: Path.Combine(paths.GameRoot, "BepInEx", "patchers"),
            canonicalPrefix: "BepInEx/patchers",
            rootBucket: "BepInEx/patchers",
            side: FileSides.Client,
            tracked: tracked,
            trackedTopDirs: trackedTopDirs,
            items: items);

        ScanBucket(
            diskRoot: Path.Combine(paths.GameRoot, "BepInEx", "config"),
            canonicalPrefix: "BepInEx/config",
            rootBucket: "BepInEx/config",
            side: FileSides.Client,
            tracked: tracked,
            trackedTopDirs: trackedTopDirs,
            items: items);

        items.Sort((a, b) =>
        {
            int bucketCmp = BucketRank(a.RootBucket).CompareTo(BucketRank(b.RootBucket));
            return bucketCmp != 0
                ? bucketCmp
                : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        return items;
    }

    public static string SlugifyModId(string raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        var sb = new StringBuilder(trimmed.Length);
        bool prevDash = false;
        foreach (char ch in trimmed.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '.' or '_' or '-')
            {
                sb.Append(ch);
                prevDash = ch == '-';
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        string slug = sb.ToString().Trim('-', '.', '_');
        if (slug.Length > 128)
        {
            slug = slug[..128];
        }

        return string.IsNullOrEmpty(slug) ? "adopted-mod" : slug;
    }

    private void ScanBucket(
        string diskRoot,
        string canonicalPrefix,
        string rootBucket,
        string side,
        HashSet<string> tracked,
        HashSet<string> trackedTopDirs,
        List<DiscoveredModItem> items)
    {
        if (!Directory.Exists(diskRoot))
        {
            return;
        }

        // 1. Top-level directories inside the bucket (1 discovered item per mod folder).
        foreach (string dir in SafeEnumerateDirectories(diskRoot))
        {
            string dirName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.'))
            {
                continue;
            }

            string dirCanonical = $"{canonicalPrefix}/{dirName}";
            if (IsProtectedDirectory(dirCanonical))
            {
                continue;
            }

            // Already-managed mod folders often generate runtime configs/caches/history files after boot.
            // Skip those runtime files; only surface an unmanaged .dll addon dropped inside an owned folder.
            if (trackedTopDirs.Contains(dirCanonical))
            {
                foreach (string fullFile in SafeEnumerateFiles(dir, SearchOption.AllDirectories))
                {
                    if (!fullFile.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string relFromBucket = Path.GetRelativePath(diskRoot, fullFile).Replace('\\', '/');
                    string canonical = $"{canonicalPrefix}/{relFromBucket}";
                    if (IsExcludedFile(canonical, tracked))
                    {
                        continue;
                    }

                    long size = 0;
                    try { size = new FileInfo(fullFile).Length; } catch { /* ignore */ }
                    string dllName = Path.GetFileName(fullFile);
                    items.Add(new DiscoveredModItem(
                        Key: canonical,
                        DisplayName: relFromBucket,
                        SuggestedModId: SlugifyModId(Path.GetFileNameWithoutExtension(dllName)),
                        SuggestedVersion: DetectVersion([fullFile]),
                        RootBucket: rootBucket,
                        Side: side,
                        RelativePaths: [canonical],
                        TotalBytes: size));
                }

                continue;
            }

            var rels = new List<string>();
            var fullPaths = new List<string>();
            long totalBytes = 0;

            foreach (string fullFile in SafeEnumerateFiles(dir, SearchOption.AllDirectories))
            {
                string relFromBucket = Path.GetRelativePath(diskRoot, fullFile).Replace('\\', '/');
                string canonical = $"{canonicalPrefix}/{relFromBucket}";
                if (IsExcludedFile(canonical, tracked))
                {
                    continue;
                }

                rels.Add(canonical);
                fullPaths.Add(fullFile);
                try { totalBytes += new FileInfo(fullFile).Length; } catch { /* ignore */ }
            }

            if (rels.Count == 0)
            {
                continue;
            }

            rels.Sort(StringComparer.OrdinalIgnoreCase);
            items.Add(new DiscoveredModItem(
                Key: dirCanonical,
                DisplayName: dirName,
                SuggestedModId: SlugifyModId(dirName),
                SuggestedVersion: DetectVersion(fullPaths),
                RootBucket: rootBucket,
                Side: side,
                RelativePaths: rels,
                TotalBytes: totalBytes));
        }

        // 2. Loose top-level files inside the bucket (e.g. BepInEx/plugins/MyMod.dll or BepInEx/patchers/MyPatcher.dll).
        foreach (string fullFile in SafeEnumerateFiles(diskRoot, SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(fullFile);
            string canonical = $"{canonicalPrefix}/{fileName}";
            if (IsExcludedFile(canonical, tracked))
            {
                continue;
            }

            long size = 0;
            try { size = new FileInfo(fullFile).Length; } catch { /* ignore */ }
            string display = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrWhiteSpace(display))
            {
                display = fileName;
            }

            items.Add(new DiscoveredModItem(
                Key: canonical,
                DisplayName: fileName,
                SuggestedModId: SlugifyModId(display),
                SuggestedVersion: DetectVersion([fullFile]),
                RootBucket: rootBucket,
                Side: side,
                RelativePaths: [canonical],
                TotalBytes: size));
        }
    }

    private static string? TryGetOwnedTopDir(string canonicalPath)
    {
        var parts = canonicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // SPT_Runtime/user/mods/<ModFolder>/<...>
        if (parts.Length >= 5 &&
            parts[0].Equals(ServerPathService.CanonicalServerDir, StringComparison.OrdinalIgnoreCase) &&
            parts[1].Equals("user", StringComparison.OrdinalIgnoreCase) &&
            parts[2].Equals("mods", StringComparison.OrdinalIgnoreCase))
        {
            return $"{ServerPathService.CanonicalServerDir}/user/mods/{parts[3]}";
        }

        // BepInEx/(plugins|patchers|config)/<ModFolder>/<...>
        if (parts.Length >= 4 &&
            parts[0].Equals("BepInEx", StringComparison.OrdinalIgnoreCase) &&
            (parts[1].Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("patchers", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("config", StringComparison.OrdinalIgnoreCase)))
        {
            return $"BepInEx/{parts[1].ToLowerInvariant()}/{parts[2]}";
        }

        return null;
    }

    private bool IsProtectedDirectory(string canonicalDir) =>
        paths.IsProtectedSelfPath(canonicalDir) ||
        canonicalDir.Equals("BepInEx/plugins/spt", StringComparison.OrdinalIgnoreCase) ||
        canonicalDir.Equals("BepInEx/plugins/sptushonka", StringComparison.OrdinalIgnoreCase) ||
        canonicalDir.Equals("BepInEx/config/.ebifetch-backups", StringComparison.OrdinalIgnoreCase);

    private bool IsExcludedFile(string canonical, HashSet<string> tracked)
    {
        if (tracked.Contains(canonical) ||
            paths.IsProtectedSelfPath(canonical) ||
            ArchiveNormalizer.IsClutterPath(canonical) ||
            ProtectedConfigFiles.Contains(canonical))
        {
            return true;
        }

        return canonical.Equals("BepInEx/plugins/EbiFetch.dll", StringComparison.OrdinalIgnoreCase) ||
               canonical.StartsWith("BepInEx/plugins/spt/", StringComparison.OrdinalIgnoreCase) ||
               canonical.StartsWith("BepInEx/plugins/sptushonka/", StringComparison.OrdinalIgnoreCase) ||
               canonical.Equals("BepInEx/patchers/spt-prepatch.dll", StringComparison.OrdinalIgnoreCase) ||
               canonical.Equals("BepInEx/patchers/sptushonka-prepatch.dll", StringComparison.OrdinalIgnoreCase) ||
               canonical.StartsWith("BepInEx/config/.ebifetch-backups/", StringComparison.OrdinalIgnoreCase) ||
               canonical.StartsWith("BepInEx/plugins/Fika/Fika.Headless", StringComparison.OrdinalIgnoreCase) ||
               canonical.StartsWith("BepInEx/plugins/Fika/LICENSE-HEADLESS", StringComparison.OrdinalIgnoreCase) ||
               canonical.EndsWith(".ebifetch-old", StringComparison.OrdinalIgnoreCase) ||
               canonical.EndsWith(".ebifetch.part", StringComparison.OrdinalIgnoreCase) ||
               canonical.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private static string DetectVersion(IReadOnlyList<string> fullPaths)
    {
        foreach (string path in fullPaths)
        {
            if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                string? raw = !string.IsNullOrWhiteSpace(vi.FileVersion)
                    ? vi.FileVersion.Trim()
                    : (!string.IsNullOrWhiteSpace(vi.ProductVersion) ? vi.ProductVersion.Trim() : null);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                // Trim "+commithash" suffixes or trailing ".0" from 4-part assembly versions (e.g. "2.1.0.0" -> "2.1.0").
                int plus = raw.IndexOf('+');
                if (plus > 0)
                {
                    raw = raw[..plus];
                }

                if (Version.TryParse(raw, out var parsed))
                {
                    string normalized = parsed.Revision > 0
                        ? $"{parsed.Major}.{parsed.Minor}.{parsed.Build}.{parsed.Revision}"
                        : $"{parsed.Major}.{parsed.Minor}.{(parsed.Build >= 0 ? parsed.Build : 0)}";
                    if (normalized != "0.0.0")
                    {
                        return normalized;
                    }
                }
            }
            catch
            {
                // Best-effort metadata read.
            }
        }

        return "1.0.0";
    }

    private static int BucketRank(string bucket) => bucket switch
    {
        "SPT_Runtime/user/mods" => 0,
        "BepInEx/plugins" => 1,
        "BepInEx/patchers" => 2,
        "BepInEx/config" => 3,
        _ => 4
    };

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try { return Directory.EnumerateDirectories(path); }
        catch { return []; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path, SearchOption option)
    {
        try { return Directory.EnumerateFiles(path, "*", option); }
        catch { return []; }
    }
}
