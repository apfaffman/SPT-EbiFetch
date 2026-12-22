using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using EFT.Communications;
using PFAFFO.EbiFetch.Models;
using PFAFFO.EbiFetch.Services;
using SPTushonka.Common.Http;
using UnityEngine;

namespace PFAFFO.EbiFetch;

[BepInPlugin("com.pfaffo.ebifetch", "EbiFetch", "2.0.0-rc1")]
public sealed class Plugin : BasePlugin
{
    private const string OptionalModsCategory = "EbiFetch - Optional Mods";

    public static ManualLogSource? LogSource { get; private set; }
    internal static Plugin? Instance { get; private set; }

    private PrefsStore _prefsStore = null!;
    private SyncEngine _syncEngine = null!;
    private SyncOverlay _overlay = null!;
    private CancellationTokenSource _cts = null!;
    private string _pluginVersion = "2.0.0-rc1";

    private ConfigEntry<bool> _uploadLogsEntry = null!;
    private ConfigEntry<string> _uploadTokenEntry = null!;
    private readonly Dictionary<string, ConfigEntry<bool>> _optionalModEntries =
        new Dictionary<string, ConfigEntry<bool>>(StringComparer.OrdinalIgnoreCase);

    private bool _suppressConfigEvents;

    public override void Load()
    {
        Instance = this;
        LogSource = Log;
        _pluginVersion = MetadataHelper.GetMetadata(this)?.Version?.ToString() ?? "2.0.0-rc1";
        _cts = new CancellationTokenSource();
        _overlay = new SyncOverlay();
        _prefsStore = new PrefsStore(BepInEx.Paths.ConfigPath);
        _syncEngine = new SyncEngine(BepInEx.Paths.GameRootPath, _prefsStore);

        InitBaseConfiguration();
        AddComponent<EbiFetchBehaviour>();
        LogSource.LogInfo("EbiFetch initialized.");
    }

    internal void DrawOverlay() => _overlay.Draw();

    internal void HandleApplicationQuit()
    {
        // Snapshot live LogOutput.log before exit so the next boot can upload it before BepInEx truncates it.
        LogUploader.SnapshotLogOutput(BepInEx.Paths.BepInExRootPath);
    }

    internal void HandleDestroy()
    {
        _cts.Cancel();
        _cts.Dispose();
        _syncEngine.Dispose();
    }

    private void InitBaseConfiguration()
    {
        ClientPrefs prefs = _prefsStore.LoadPrefs();

        _uploadLogsEntry = Config.Bind(
            "General",
            "Upload Logs",
            prefs.UploadLogs,
            new ConfigDescription(
                "Automatically gzip and upload LogOutput.log, LogOutput-prev.log, Player.log, and Player-prev.log at startup.",
                null,
                new ConfigurationManagerAttributes { Order = 3 }));

        _suppressConfigEvents = true;
        _uploadLogsEntry.Value = prefs.UploadLogs;
        _suppressConfigEvents = false;

        _uploadLogsEntry.SettingChanged += (_, _) =>
        {
            if (_suppressConfigEvents) return;
            ClientPrefs current = _prefsStore.LoadPrefs();
            current.UploadLogs = _uploadLogsEntry.Value;
            _prefsStore.SavePrefs(current);
            NotifyUser($"EbiFetch: Client log upload {(current.UploadLogs ? "enabled" : "disabled")} (saved to ebifetch-prefs.json).");
        };

        Config.Bind(
            "General",
            "Upload Logs Now",
            string.Empty,
            new ConfigDescription(
                "Immediately compress and upload current and previous session logs to the EbiFetch server.",
                null,
                new ConfigurationManagerAttributes
                {
                    Order = 2,
                    HideDefaultButton = true,
                    CustomDrawer = _ =>
                    {
                        if (GUILayout.Button("Upload Logs Now", GUILayout.ExpandWidth(true)))
                        {
                            ClientPrefs current = ResolveAndPersistRuntimePrefs();
                            if (string.IsNullOrWhiteSpace(current.ServerUrl) || string.IsNullOrWhiteSpace(current.ProfileId))
                            {
                                NotifyUser("EbiFetch: Cannot upload logs — serverUrl or profileId is missing.");
                            }
                            else
                            {
                                NotifyUser("EbiFetch: Uploading client logs...");
                                StartBackgroundLogUpload(current, notifyUser: true);
                            }
                        }
                    }
                }));

        _uploadTokenEntry = Config.Bind(
            "General",
            "Upload Token",
            prefs.UploadToken,
            new ConfigDescription(
                "Optional shared secret matching the server's Upload Token (leave blank if not required by server).",
                null,
                new ConfigurationManagerAttributes { IsAdvanced = true, Order = 1 }));

        _suppressConfigEvents = true;
        _uploadTokenEntry.Value = prefs.UploadToken;
        _suppressConfigEvents = false;

        _uploadTokenEntry.SettingChanged += (_, _) =>
        {
            if (_suppressConfigEvents) return;
            ClientPrefs current = _prefsStore.LoadPrefs();
            current.UploadToken = (_uploadTokenEntry.Value ?? string.Empty).Trim();
            _prefsStore.SavePrefs(current);
            NotifyUser(string.IsNullOrEmpty(current.UploadToken)
                ? "EbiFetch: Upload token cleared (saved to ebifetch-prefs.json)."
                : "EbiFetch: Upload token saved to ebifetch-prefs.json.");
        };
    }

    internal IEnumerator RunStartupSyncCoroutine()
    {
        ClientPrefs prefs = ResolveAndPersistRuntimePrefs();
        if (string.IsNullOrWhiteSpace(prefs.ServerUrl))
        {
            Log.LogWarning("EbiFetch: serverUrl is empty and RequestHandler.Host is unavailable; skipping startup sync.");
            yield break;
        }

        bool isHeadless = IL2CPPChainloader.Instance.Plugins.ContainsKey("com.fika.headless") ||
                          SyncEngine.DetectHeadless(BepInEx.Paths.GameRootPath);
        if (isHeadless)
        {
            Log.LogInfo("EbiFetch: Fika Headless detected — syncing enforced headless-tagged mods only.");
        }

        _overlay.IsSyncing = !isHeadless;
        _overlay.StatusText = "Contacting EbiFetch server...";

        string latestStatus = _overlay.StatusText;
        var progress = new DirectProgress<SyncProgress>(p =>
        {
            string fileName = string.IsNullOrEmpty(p.CurrentFile) ? string.Empty : Path.GetFileName(p.CurrentFile);
            string formatted = p.Total > 0
                ? (string.IsNullOrEmpty(fileName)
                    ? $"{p.Phase} ({p.Completed}/{p.Total})"
                    : $"{p.Phase} ({p.Completed}/{p.Total}) {fileName}")
                : p.Phase;
            Volatile.Write(ref latestStatus, formatted);
        });

        Task<SyncResult> syncTask = Task.Run(() => _syncEngine.SyncAsync(prefs, progress, _cts.Token, isHeadless), _cts.Token);

        while (!syncTask.IsCompleted)
        {
            _overlay.StatusText = Volatile.Read(ref latestStatus);
            yield return null;
        }

        _overlay.IsSyncing = false;

        if (syncTask.IsFaulted)
        {
            Exception? err = syncTask.Exception?.GetBaseException();
            string errMsg = err?.InnerException is not null && !string.IsNullOrWhiteSpace(err.InnerException.Message)
                ? $"{err.Message} ({err.InnerException.Message})"
                : (err?.Message ?? "Unknown sync error");
            Log.LogError($"EbiFetch startup sync failed ({prefs.ServerUrl}): {errMsg}");
            if (!isHeadless)
            {
                _overlay.ShowBannerResult($"Sync failed — {errMsg}", new Color(1f, 0.48f, 0.48f), 10f);
            }
            ReportStatusInBackground(prefs, isHeadless, result: null, errorMessage: errMsg);
            yield break;
        }

        if (syncTask.IsCanceled)
        {
            yield break;
        }

        SyncResult result = syncTask.Result;
        Log.LogInfo(
            $"EbiFetch sync complete: {result.Added} added, {result.Updated} updated, " +
            $"{result.Removed} removed, {result.SkippedConfig} config(s) preserved.");

        if (!isHeadless)
        {
            BindOptionalModToggles(result.Manifest, prefs);
        }

        if (result.RestartRequired)
        {
            Log.LogWarning(
                $"EbiFetch modified {result.RestartTriggerFiles.Count} DLL/patcher file(s). Please exit and restart SPT.");
            if (isHeadless)
            {
                if (result.Added + result.Updated + result.Removed > 0)
                {
                    if (!ShouldAllowHeadlessAutoExit(result.SyncFingerprint))
                    {
                        Log.LogError(
                            "EbiFetch: Headless auto-exit loop guard triggered (2+ restarts within 3 minutes for the same manifest). Staying running to avoid a Docker restart loop.");
                    }
                    else
                    {
                        // Best-effort status check-in (short timeout) before exiting for restart.
                        Task reportTask = SendStatusSafeAsync(prefs, isHeadless: true, result, errorMessage: null, timeoutSeconds: 3);
                        float waitStart = Time.realtimeSinceStartup;
                        while (!reportTask.IsCompleted && (Time.realtimeSinceStartup - waitStart) < 3f)
                        {
                            yield return null;
                        }

                        // Fika Headless Docker parks containers that exit in < 30s as startup crashes.
                        // Hold briefly on fast single-DLL updates so container uptime exceeds that threshold.
                        const float minHeadlessUptimeSeconds = 35f;
                        if (Time.realtimeSinceStartup < minHeadlessUptimeSeconds)
                        {
                            int holdSeconds = Mathf.CeilToInt(minHeadlessUptimeSeconds - Time.realtimeSinceStartup);
                            Log.LogInfo(
                                $"EbiFetch: Holding ~{holdSeconds}s before headless exit so container crash-park threshold (~30s) is not triggered.");
                            while (Time.realtimeSinceStartup < minHeadlessUptimeSeconds)
                            {
                                yield return null;
                            }
                        }

                        Log.LogWarning(
                            "EbiFetch: Headless client updated DLL/patcher files — exiting cleanly so Docker/systemd can restart with the updated mods.");
                        LogUploader.SnapshotLogOutput(BepInEx.Paths.BepInExRootPath);
                        Application.Quit();
                        yield break;
                    }
                }
            }
            else
            {
                _overlay.RestartSummary =
                    $"Changes: +{result.Added} added, ~{result.Updated} updated, -{result.Removed} removed.";
                _overlay.RestartFiles = result.RestartTriggerFiles;
                _overlay.ShowRestartModal = true;
            }
        }
        else if (isHeadless)
        {
            ClearHeadlessAutoExitGuard();
        }
        else
        {
            if (result.Added + result.Updated + result.Removed == 0)
            {
                if (result.UnmanagedCount > 0)
                {
                    _overlay.ShowBannerResult(
                        $"Mods synced ({result.CheckedFiles} verified · {result.UnmanagedCount} unmanaged local file(s))",
                        new Color(1f, 0.84f, 0.36f),
                        7f);
                }
                else
                {
                    _overlay.ShowBannerResult(
                        $"All mods up to date ({result.CheckedFiles} files verified)",
                        new Color(0.45f, 0.94f, 0.62f),
                        5.5f);
                }
            }
            else
            {
                _overlay.ShowBannerResult(
                    $"Mods synced (+{result.Added} added, ~{result.Updated} updated, -{result.Removed} removed)",
                    new Color(0.45f, 0.94f, 0.62f),
                    6f);
            }
        }

        ReportStatusInBackground(prefs, isHeadless, result, errorMessage: null);

        if (prefs.UploadLogs && !string.IsNullOrWhiteSpace(prefs.ProfileId))
        {
            StartBackgroundLogUpload(prefs);
        }
    }

    private string HeadlessGuardPath => Path.Combine(BepInEx.Paths.ConfigPath, ".ebifetch-headless-restarts");

    private bool ShouldAllowHeadlessAutoExit(string fingerprint)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int count = 0;
            if (File.Exists(HeadlessGuardPath))
            {
                string[] parts = File.ReadAllText(HeadlessGuardPath).Trim().Split('|');
                if (parts.Length == 3 &&
                    long.TryParse(parts[0], out long prevTs) &&
                    int.TryParse(parts[2], out int prevCount) &&
                    (now - prevTs) <= 180 &&
                    string.Equals(parts[1], fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    count = prevCount;
                }
            }

            if (count >= 2)
            {
                return false;
            }

            Directory.CreateDirectory(BepInEx.Paths.ConfigPath);
            File.WriteAllText(HeadlessGuardPath, $"{now}|{fingerprint}|{count + 1}");
            return true;
        }
        catch
        {
            return true;
        }
    }

    private void ClearHeadlessAutoExitGuard()
    {
        try
        {
            if (File.Exists(HeadlessGuardPath))
            {
                File.Delete(HeadlessGuardPath);
            }
        }
        catch { /* ignore */ }
    }

    private void ReportStatusInBackground(ClientPrefs prefs, bool isHeadless, SyncResult? result, string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(prefs.ServerUrl) || string.IsNullOrWhiteSpace(prefs.ProfileId))
        {
            return;
        }

        _ = SendStatusSafeAsync(prefs, isHeadless, result, errorMessage, timeoutSeconds: 10);
    }

    private async Task SendStatusSafeAsync(
        ClientPrefs prefs,
        bool isHeadless,
        SyncResult? result,
        string? errorMessage,
        int timeoutSeconds)
    {
        if (string.IsNullOrWhiteSpace(prefs.ServerUrl) || string.IsNullOrWhiteSpace(prefs.ProfileId))
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            string outcome = !string.IsNullOrEmpty(errorMessage)
                ? "error"
                : (result is { RestartRequired: true } ? "restart_pending" : "compliant");

            var payload = new ClientStatusPayload
            {
                ClientType = isHeadless ? "headless" : "player",
                ClientVersion = _pluginVersion,
                Outcome = outcome,
                SyncFingerprint = result?.SyncFingerprint ?? string.Empty,
                ManifestUpdatedAt = result?.Manifest?.UpdatedAt,
                Added = result?.Added ?? 0,
                Updated = result?.Updated ?? 0,
                Removed = result?.Removed ?? 0,
                SkippedConfig = result?.SkippedConfig ?? 0,
                UnmanagedCount = result?.UnmanagedCount ?? 0,
                EnabledOptionalMods = isHeadless ? new List<string>() : new List<string>(prefs.EnabledOptionalMods),
                ErrorMessage = errorMessage
            };

            await _syncEngine.ReportStatusAsync(prefs.ServerUrl, prefs.ProfileId, payload, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Status reporting is best-effort; never interrupt gameplay or startup if server is older/unreachable.
        }
    }

    private ClientPrefs ResolveAndPersistRuntimePrefs()
    {
        ClientPrefs prefs = _prefsStore.LoadPrefs();
        bool changed = false;

        // Always prefer the live SPT server URL (RequestHandler.Host) when available so a stale
        // or copied ebifetch-prefs.json (e.g. moved between prod/test/headless) cannot break sync.
        string sptHost = (RequestHandler.Host ?? string.Empty).Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(sptHost) &&
            !string.Equals(prefs.ServerUrl, sptHost, StringComparison.OrdinalIgnoreCase))
        {
            prefs.ServerUrl = sptHost;
            changed = true;
        }

        string sessionId = (RequestHandler.SessionId ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(sessionId) &&
            !string.Equals(prefs.ProfileId, sessionId, StringComparison.Ordinal))
        {
            prefs.ProfileId = sessionId;
            changed = true;
        }

        if (changed || !File.Exists(_prefsStore.PrefsPath))
        {
            _prefsStore.SavePrefs(prefs);
        }

        return prefs;
    }

    private void BindOptionalModToggles(ManifestDto manifest, ClientPrefs prefs)
    {
        if (manifest.Mods == null) return;

        var enabledSet = new HashSet<string>(prefs.EnabledOptionalMods, StringComparer.OrdinalIgnoreCase);

        var optionalMods = manifest.Mods
            .Where(kv => kv.Value != null &&
                         string.Equals(kv.Value.Tier, "optional", StringComparison.OrdinalIgnoreCase) &&
                         kv.Value.Files != null &&
                         kv.Value.Files.Any(f =>
                             string.Equals(f.Side, "client", StringComparison.OrdinalIgnoreCase) ||
                             (manifest.SyncServerModsToClients && string.Equals(f.Side, "server", StringComparison.OrdinalIgnoreCase))))
            .OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _suppressConfigEvents = true;
        try
        {
            foreach (var kv in optionalMods)
            {
                string modId = kv.Key;
                ManifestModDto mod = kv.Value;
                bool isEnabled = enabledSet.Contains(modId);

                if (!_optionalModEntries.TryGetValue(modId, out var entry))
                {
                    string tooltip = BuildTooltip(mod);
                    entry = Config.Bind(
                        OptionalModsCategory,
                        modId,
                        isEnabled,
                        new ConfigDescription(
                            tooltip,
                            null,
                            new ConfigurationManagerAttributes
                            {
                                DispName = string.IsNullOrWhiteSpace(mod.Name) ? modId : mod.Name,
                                Description = tooltip
                            }));

                    string capturedId = modId;
                    string capturedName = string.IsNullOrWhiteSpace(mod.Name) ? modId : mod.Name;
                    entry.SettingChanged += (_, _) => OnOptionalModToggled(capturedId, capturedName, entry.Value);
                    _optionalModEntries[modId] = entry;
                }

                // Always mirror ebifetch-prefs.json so F12 never drifts from ebifetch-ui.
                entry.Value = isEnabled;
            }
        }
        finally
        {
            _suppressConfigEvents = false;
        }
    }

    private void OnOptionalModToggled(string modId, string modName, bool enabled)
    {
        if (_suppressConfigEvents) return;

        ClientPrefs prefs = _prefsStore.LoadPrefs();
        prefs.EnabledOptionalMods.RemoveAll(id => string.Equals(id, modId, StringComparison.OrdinalIgnoreCase));
        if (enabled)
        {
            prefs.EnabledOptionalMods.Add(modId);
        }

        _prefsStore.SavePrefs(prefs);
        string verb = enabled ? "Enabled" : "Disabled";
        Log.LogInfo($"EbiFetch: {verb} optional mod '{modName}' ({modId}). Restart SPT to apply.");
        NotifyUser($"EbiFetch: {verb} '{modName}'. Restart SPT to apply file changes.");
    }

    private void StartBackgroundLogUpload(ClientPrefs prefs, bool notifyUser = false)
    {
        string serverUrl = prefs.ServerUrl;
        string profileId = prefs.ProfileId;
        string token = !string.IsNullOrWhiteSpace(prefs.UploadToken) ? prefs.UploadToken : _uploadTokenEntry.Value;
        string sptRoot = BepInEx.Paths.GameRootPath;
        string bepInExRoot = BepInEx.Paths.BepInExRootPath;
        string consoleLogPath = Application.consoleLogPath;

        Task.Run(async () =>
        {
            try
            {
                using var http = SyncEngine.CreateSptHttpClient();
                var uploader = new LogUploader(http);
                var uploaded = await uploader.UploadAsync(
                    serverUrl, profileId, token, sptRoot, bepInExRoot, consoleLogPath, _cts.Token);

                if (uploaded.Count > 0)
                {
                    Log.LogInfo($"EbiFetch: uploaded client log(s) for profile {profileId}: {string.Join(", ", uploaded)}");
                    if (notifyUser) _overlay.ShowToast($"EbiFetch: Uploaded {uploaded.Count} log file(s).");
                }
                else if (notifyUser)
                {
                    _overlay.ShowToast("EbiFetch: No log files found to upload.");
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning($"EbiFetch: client log upload failed: {ex.Message}");
                if (notifyUser) _overlay.ShowToast($"EbiFetch: Log upload failed ({ex.Message}).", 8f);
            }
        }, _cts.Token);
    }

    private void NotifyUser(string message)
    {
        _overlay.ShowToast(message);
        try
        {
            NotificationManager.DisplayMessageNotification(
                message, ENotificationDurationType.Long, ENotificationIconType.Default, null);
        }
        catch
        {
            // NotificationManager may not be ready during early boot; IMGUI toast covers it.
        }
    }

    private static string BuildTooltip(ManifestModDto mod)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(mod.Description)) parts.Add(mod.Description.Trim());
        if (!string.IsNullOrWhiteSpace(mod.Version)) parts.Add($"Version: {mod.Version.Trim()}");
        if (!string.IsNullOrWhiteSpace(mod.ForgeUrl)) parts.Add($"Forge: {mod.ForgeUrl.Trim()}");
        parts.Add("Toggle updates ebifetch-prefs.json; restart SPT to apply file changes.");
        return string.Join("\n", parts);
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}

public sealed class EbiFetchBehaviour : MonoBehaviour
{
    public EbiFetchBehaviour(IntPtr pointer) : base(pointer)
    {
    }

    private void Start()
    {
        if (Plugin.Instance is { } plugin)
        {
            StartCoroutine(plugin.RunStartupSyncCoroutine().WrapToIl2Cpp());
        }
    }

    private void OnGUI()
    {
        Plugin.Instance?.DrawOverlay();
    }

    private void OnApplicationQuit()
    {
        Plugin.Instance?.HandleApplicationQuit();
    }

    private void OnDestroy()
    {
        Plugin.Instance?.HandleDestroy();
    }
}
