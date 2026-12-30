using System.Reflection;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

/// <summary>
/// Resolves the SPT game root, server directory (SPT_Runtime or SPT), and mod data paths.
/// Enforces containment so no managed path can escape the game root or overwrite EbiFetch itself.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ServerPathService
{
    public const string CanonicalServerDir = "SPT_Runtime";

    public string GameRoot { get; }
    public string ActualServerDir { get; }
    public string ModFolder { get; }
    public string ModFolderCanonicalRelative { get; }
    public string DataDir => Path.Combine(ModFolder, "data");
    public string ManifestPath => Path.Combine(DataDir, "manifest.json");
    public string StagingRoot => Path.Combine(DataDir, "staging");
    public string PendingDeleteRoot => Path.Combine(DataDir, "pending-delete");
    public string LogsRoot => Path.Combine(DataDir, "logs");
    public string ActivityLogPath => Path.Combine(DataDir, "activity.jsonl");
    public string ClientStatusPath => Path.Combine(DataDir, "client-status.json");
    public string ClientBundleDir => Path.Combine(ModFolder, "client");
    public string ClientPluginBundlePath => Path.Combine(ClientBundleDir, "EbiFetch.dll");

    public ServerPathService(ILogger<ServerPathService> logger)
        : this(DetectLayout(TryGetAssemblyDirectory(), Directory.GetCurrentDirectory()))
    {
        logger.LogInformation(
            "EbiFetch paths initialized: GameRoot='{GameRoot}', ServerDir='{ServerDir}', ModFolder='{ModFolder}'",
            GameRoot, ActualServerDir, ModFolder);
    }

    internal ServerPathService(string gameRoot, string actualServerDir, string modFolder)
        : this((Path.GetFullPath(gameRoot), actualServerDir, Path.GetFullPath(modFolder)))
    {
    }

    private ServerPathService((string GameRoot, string ActualServerDir, string ModFolder) layout)
    {
        GameRoot = layout.GameRoot;
        ActualServerDir = layout.ActualServerDir;
        ModFolder = layout.ModFolder;

        string rel = Path.GetRelativePath(GameRoot, ModFolder).Replace('\\', '/').TrimEnd('/');
        ModFolderCanonicalRelative = ToCanonicalPath(rel);
    }

    /// <summary>
    /// Converts a canonical manifest relative path (e.g. "SPT_Runtime/user/mods/...")
    /// into an absolute path on disk, strictly contained within <see cref="GameRoot"/>.
    /// </summary>
    public string ResolveSafeFullPath(string canonicalRelativePath)
    {
        if (string.IsNullOrWhiteSpace(canonicalRelativePath))
        {
            throw new ArgumentException("Path must not be empty.", nameof(canonicalRelativePath));
        }

        string diskRelative = ToDiskRelativePath(canonicalRelativePath);
        if (Path.IsPathRooted(diskRelative) || diskRelative.Contains('\0'))
        {
            throw new InvalidOperationException($"Refusing unsafe path '{canonicalRelativePath}'.");
        }

        string rootWithSep = EnsureTrailingSeparator(GameRoot);
        string full = Path.GetFullPath(Path.Combine(GameRoot, diskRelative));
        if (!full.StartsWith(rootWithSep, PathComparison))
        {
            throw new InvalidOperationException($"Path '{canonicalRelativePath}' escapes game root.");
        }

        return full;
    }

    /// <summary>Maps canonical "SPT_Runtime/..." to the server's actual directory name on disk.</summary>
    public string ToDiskRelativePath(string canonicalRelativePath)
    {
        string normalized = canonicalRelativePath.Replace('\\', '/').TrimStart('/');
        const string prefix = CanonicalServerDir + "/";
        if (!string.Equals(ActualServerDir, CanonicalServerDir, StringComparison.OrdinalIgnoreCase) &&
            normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return ActualServerDir + normalized[CanonicalServerDir.Length..];
        }

        return normalized;
    }

    /// <summary>Maps a game-root-relative disk path back to canonical "SPT_Runtime/..." spelling.</summary>
    public string ToCanonicalPath(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        string actualPrefix = ActualServerDir + "/";
        if (normalized.StartsWith(actualPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalServerDir + normalized[ActualServerDir.Length..];
        }

        return normalized;
    }

    /// <summary>Returns true if the canonical path falls inside EbiFetch's own server mod folder.</summary>
    public bool IsProtectedSelfPath(string canonicalRelativePath)
    {
        string normalized = canonicalRelativePath.Replace('\\', '/').Trim('/');
        string self = ModFolderCanonicalRelative.Trim('/');
        return normalized.StartsWith("BepInEx/config/.ebifetch", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("BepInEx/config/ebifetch-prefs.json", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals(self, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(self + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal static (string GameRoot, string ActualServerDir, string ModFolder) DetectLayout(
        string? assemblyDir, string cwd)
    {
        if (!string.IsNullOrWhiteSpace(assemblyDir))
        {
            var dir = new DirectoryInfo(Path.GetFullPath(assemblyDir));
            var mods = dir.Parent;
            var user = mods?.Parent;
            var server = user?.Parent;
            var root = server?.Parent;

            if (mods is not null && user is not null && server is not null && root is not null &&
                mods.Name.Equals("mods", StringComparison.OrdinalIgnoreCase) &&
                user.Name.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                return (root.FullName, server.Name, dir.FullName);
            }
        }

        string fullCwd = Path.GetFullPath(cwd);
        string serverDirName = Path.GetFileName(fullCwd);
        string fallbackRoot = Path.GetFullPath(Path.Combine(fullCwd, ".."));
        string fallbackMod = Path.Combine(fullCwd, "user", "mods", "EbiFetch");
        return (fallbackRoot, string.IsNullOrEmpty(serverDirName) ? CanonicalServerDir : serverDirName, fallbackMod);
    }

    private static string? TryGetAssemblyDirectory()
    {
        string location = Assembly.GetExecutingAssembly().Location;
        return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
