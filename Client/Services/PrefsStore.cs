using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using PFAFFO.EbiFetch.Models;

namespace PFAFFO.EbiFetch.Services;

/// <summary>
/// Atomic reader/writer for BepInEx/config/ebifetch-prefs.json and .ebifetch-ledger.json.
/// </summary>
public sealed class PrefsStore
{
    public const string PrefsFileName = "ebifetch-prefs.json";
    public const string LedgerFileName = ".ebifetch-ledger.json";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
    private readonly object _lock = new object();

    public string ConfigDir { get; }
    public string PrefsPath => Path.Combine(ConfigDir, PrefsFileName);
    public string LedgerPath => Path.Combine(ConfigDir, LedgerFileName);

    public PrefsStore(string configDir)
    {
        ConfigDir = Path.GetFullPath(configDir);
    }

    public ClientPrefs LoadPrefs()
    {
        lock (_lock)
        {
            if (!File.Exists(PrefsPath))
            {
                return new ClientPrefs();
            }

            try
            {
                string json = File.ReadAllText(PrefsPath, Encoding.UTF8);
                var prefs = JsonSerializer.Deserialize<ClientPrefs>(json, JsonOptions) ?? new ClientPrefs();
                prefs.ServerUrl ??= string.Empty;
                prefs.ProfileId ??= string.Empty;
                prefs.UploadToken ??= string.Empty;
                prefs.EnabledOptionalMods = NormalizeDistinct(prefs.EnabledOptionalMods);
                return prefs;
            }
            catch
            {
                return new ClientPrefs();
            }
        }
    }

    public void SavePrefs(ClientPrefs prefs)
    {
        lock (_lock)
        {
            string trimmedToken = (prefs.UploadToken ?? string.Empty).Trim();
            var clean = new ClientPrefs
            {
                ServerUrl = (prefs.ServerUrl ?? string.Empty).Trim().TrimEnd('/'),
                ProfileId = (prefs.ProfileId ?? string.Empty).Trim(),
                UploadLogs = prefs.UploadLogs,
                UploadToken = string.IsNullOrEmpty(trimmedToken) ? null! : trimmedToken,
                EnabledOptionalMods = NormalizeDistinct(prefs.EnabledOptionalMods)
            };

            WriteJsonAtomically(PrefsPath, clean);
        }
    }

    public ClientLedger LoadLedger()
    {
        lock (_lock)
        {
            if (!File.Exists(LedgerPath))
            {
                return new ClientLedger();
            }

            try
            {
                string json = File.ReadAllText(LedgerPath, Encoding.UTF8);
                var ledger = JsonSerializer.Deserialize<ClientLedger>(json, JsonOptions) ?? new ClientLedger();
                ledger.ManagedFiles = NormalizePaths(ledger.ManagedFiles);
                return ledger;
            }
            catch
            {
                return new ClientLedger();
            }
        }
    }

    public void SaveLedger(IEnumerable<string> managedFiles)
    {
        lock (_lock)
        {
            var ledger = new ClientLedger
            {
                SchemaVersion = 1,
                ManagedFiles = NormalizePaths(managedFiles)
            };
            WriteJsonAtomically(LedgerPath, ledger);
        }
    }

    private void WriteJsonAtomically<T>(string targetPath, T value)
    {
        Directory.CreateDirectory(ConfigDir);
        string tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(value, JsonOptions) + "\n";
        try
        {
            File.WriteAllText(tmp, json, Utf8NoBom);
            ReplaceAtomically(tmp, targetPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            throw;
        }
    }

    internal static void ReplaceAtomically(string tempPath, string destPath)
    {
        if (File.Exists(destPath))
        {
            try
            {
                File.Replace(tempPath, destPath, destinationBackupFileName: null);
                return;
            }
            catch (PlatformNotSupportedException)
            {
                // Fall back on platforms/filesystems without File.Replace support.
            }
            catch (IOException)
            {
                File.Delete(destPath);
            }
        }

        File.Move(tempPath, destPath);
    }

    private static List<string> NormalizeDistinct(IEnumerable<string>? items)
    {
        if (items == null) return new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string raw in items)
        {
            string trimmed = (raw ?? string.Empty).Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static List<string> NormalizePaths(IEnumerable<string>? paths)
    {
        if (paths == null) return new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string raw in paths)
        {
            string norm = (raw ?? string.Empty).Replace('\\', '/').TrimStart('/');
            if (norm.Length > 0 && seen.Add(norm))
            {
                result.Add(norm);
            }
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }
}
