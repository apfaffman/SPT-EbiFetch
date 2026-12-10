using System.Text.Json;
using EbiFetch.Server.Models;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

public static class ActivityActions
{
    public const string Install = "install";
    public const string Update = "update";
    public const string Delete = "delete";
    public const string Config = "config";
}

public sealed record ActivityEntry(
    DateTimeOffset TimestampUtc,
    string Action,
    string? ModId,
    string? ModName,
    string Summary,
    string? Details = null);

/// <summary>
/// Persists a capped audit trail of recent server mod changes (installs, updates, deletions,
/// and sync-policy edits) in data/activity.jsonl for display in the :6969 SIC UI.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ActivityLogService(ServerPathService paths, ILogger<ActivityLogService> logger)
{
    public const int MaxRetainedEntries = 200;
    private const int TrimThreshold = 250;

    private static readonly JsonSerializerOptions LineJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly Lock _gate = new();
    private readonly List<ActivityEntry> _entries = [];
    private bool _loaded;
    private int _linesOnDisk;

    public void Load()
    {
        lock (_gate)
        {
            LoadLocked();
        }
    }

    public void Record(
        string action,
        string? modId,
        string? modName,
        string summary,
        string? details = null)
    {
        var entry = new ActivityEntry(
            DateTimeOffset.UtcNow,
            action,
            string.IsNullOrWhiteSpace(modId) ? null : modId.Trim(),
            string.IsNullOrWhiteSpace(modName) ? null : modName.Trim(),
            summary.Trim(),
            string.IsNullOrWhiteSpace(details) ? null : details.Trim());

        lock (_gate)
        {
            if (!_loaded)
            {
                LoadLocked();
            }

            _entries.Add(entry);
            if (_entries.Count > MaxRetainedEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxRetainedEntries);
            }

            try
            {
                Directory.CreateDirectory(paths.DataDir);
                if (_linesOnDisk + 1 > TrimThreshold)
                {
                    RewriteLocked();
                }
                else
                {
                    string line = JsonSerializer.Serialize(entry, LineJsonOptions) + Environment.NewLine;
                    File.AppendAllText(paths.ActivityLogPath, line);
                    _linesOnDisk++;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "EbiFetch: failed to persist activity log entry.");
            }
        }
    }

    /// <summary>Returns recent activity entries ordered newest-first.</summary>
    public IReadOnlyList<ActivityEntry> GetRecent(int limit = MaxRetainedEntries)
    {
        lock (_gate)
        {
            if (!_loaded)
            {
                LoadLocked();
            }

            int take = Math.Clamp(limit, 1, MaxRetainedEntries);
            int count = Math.Min(_entries.Count, take);
            var result = new List<ActivityEntry>(count);
            for (int i = _entries.Count - 1; i >= _entries.Count - count; i--)
            {
                result.Add(_entries[i]);
            }

            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _linesOnDisk = 0;
            _loaded = true;
            try
            {
                if (File.Exists(paths.ActivityLogPath))
                {
                    File.Delete(paths.ActivityLogPath);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "EbiFetch: failed to clear activity log file.");
            }
        }
    }

    private void LoadLocked()
    {
        _entries.Clear();
        _linesOnDisk = 0;
        _loaded = true;

        if (!File.Exists(paths.ActivityLogPath))
        {
            return;
        }

        try
        {
            foreach (string rawLine in File.ReadLines(paths.ActivityLogPath))
            {
                if (string.IsNullOrWhiteSpace(rawLine))
                {
                    continue;
                }

                _linesOnDisk++;
                try
                {
                    var parsed = JsonSerializer.Deserialize<ActivityEntry>(rawLine, LineJsonOptions);
                    if (parsed is not null)
                    {
                        _entries.Add(parsed);
                    }
                }
                catch (JsonException)
                {
                    // Skip malformed lines without failing startup.
                }
            }

            if (_entries.Count > MaxRetainedEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxRetainedEntries);
                RewriteLocked();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "EbiFetch: failed to read activity log at {Path}.", paths.ActivityLogPath);
        }
    }

    private void RewriteLocked()
    {
        Directory.CreateDirectory(paths.DataDir);
        string tmp = $"{paths.ActivityLogPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var writer = new StreamWriter(tmp, append: false))
            {
                foreach (var entry in _entries)
                {
                    writer.WriteLine(JsonSerializer.Serialize(entry, LineJsonOptions));
                }
            }

            File.Move(tmp, paths.ActivityLogPath, overwrite: true);
            _linesOnDisk = _entries.Count;
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best-effort */ }
            throw;
        }
    }
}
