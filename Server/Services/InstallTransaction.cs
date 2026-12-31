using System.Text.Json;
using EbiFetch.Server.Models;

namespace EbiFetch.Server.Services;

public sealed partial class ManifestStore
{
    private volatile bool _installPending;
    public bool InstallPending => _installPending;
    private readonly object _readLock = new();
    private int _readers;
    private TaskCompletionSource? _drained;

    // Allow parallel downloads and drain active readers before file replacement.
    internal IDisposable? TryReadFiles()
    {
        lock (_readLock)
        {
            if (_installPending) return null;
            _readers++;
            return new FileRead(this);
        }
    }

    private sealed class FileRead(ManifestStore store) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (store._readLock)
            {
                if (_released) return;
                _released = true;
                if (--store._readers == 0) store._drained?.TrySetResult();
            }
        }
    }

    private async Task PauseReadsAsync(CancellationToken ct)
    {
        Task wait;
        lock (_readLock)
        {
            _installPending = true;
            if (_readers == 0) return;
            _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _drained.Task;
        }
        try { await wait.WaitAsync(ct); }
        finally { lock (_readLock) _drained = null; }
    }

    private string Active => Path.Combine(paths.DataDir, "rollback-active");
    private string Preparing => Path.Combine(paths.DataDir, "rollback-preparing");
    private string Done => Path.Combine(paths.DataDir, "rollback-done");

    private void EnsureReady()
    {
        if (_installPending || Directory.Exists(Active))
            throw new IOException("EbiFetch recovery pending. Resolve filesystem errors and restart the server.");
    }

    private sealed record Backup(string? RelativePath, bool Existed);

    // Only a fully prepared directory becomes active. Renaming it to done commits
    // both the live files and the manifest, even if cleanup is interrupted.
    internal async Task<InstallTransaction> BeginInstallAsync(IEnumerable<string> files, CancellationToken ct)
    {
        EnsureReady();
        Directory.CreateDirectory(paths.DataDir);
        string prep = Path.Combine(paths.DataDir, "rollback-preparing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(prep);
        var backups = new List<Backup>();
        try
        {
            // Copy mod file backups before acquiring _gate so manifest reads do not stall during large copies.
            foreach (string rel in files.Distinct(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string path = BackupTarget(rel);
                if (Directory.Exists(path)) throw new IOException($"Directory occupies file path {path}");
                bool exists = File.Exists(path);
                if (exists) File.Copy(path, Path.Combine(prep, backups.Count.ToString()));
                backups.Add(new(rel, exists));
            }
            await _gate.WaitAsync(ct);
        }
        catch
        {
            TryDeleteDir(prep);
            throw;
        }

        try
        {
            EnsureReady();
            ClearInactive(exceptDir: prep);
            ct.ThrowIfCancellationRequested();
            string manifestPath = BackupTarget(null);
            if (Directory.Exists(manifestPath)) throw new IOException($"Directory occupies file path {manifestPath}");
            bool manifestExists = File.Exists(manifestPath);
            if (manifestExists) File.Copy(manifestPath, Path.Combine(prep, backups.Count.ToString()));
            backups.Add(new(null, manifestExists));
            File.WriteAllText(Path.Combine(prep, "journal.json"), JsonSerializer.Serialize(backups));
            ct.ThrowIfCancellationRequested();
            try
            {
                await PauseReadsAsync(ct);
                Directory.Move(prep, Active);
            }
            catch
            {
                _installPending = Directory.Exists(Active);
                throw;
            }
            return new InstallTransaction(this);
        }
        catch
        {
            if (!Directory.Exists(Active)) TryDeleteDir(prep);
            _gate.Release();
            throw;
        }
    }

    private string BackupTarget(string? rel)
    {
        if (rel is null) return paths.ManifestPath;
        if (!ArchiveNormalizer.TryCleanArchivePath(rel, out string cleaned) || cleaned != rel ||
            !ArchiveNormalizer.TryNormalizeTrackedPath(rel, out var canonical, out _) || canonical != rel)
            throw new InvalidDataException($"Invalid rollback path {rel}");
        string full = paths.ResolveSafeFullPath(rel);
        if (full.StartsWith(paths.DataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rollback cannot target EbiFetch runtime data.");
        return full;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ClearInactive(string? exceptDir = null)
    {
        foreach (var dir in new[] { Preparing, Done })
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        if (!Directory.Exists(paths.DataDir)) return;
        foreach (var dir in Directory.EnumerateDirectories(paths.DataDir, "rollback-preparing-*"))
        {
            if (exceptDir is not null && string.Equals(dir, exceptDir, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.Delete(dir, true);
        }
    }

    private void RecoverInstall()
    {
        if (Directory.Exists(Active))
        {
            _installPending = true;
            var backups = JsonSerializer.Deserialize<List<Backup>>(File.ReadAllText(Path.Combine(Active, "journal.json")));
            if (backups is null || backups.Count == 0 || backups[^1].RelativePath != null)
                throw new InvalidDataException("Invalid EbiFetch rollback journal.");
            for (int i = 0; i < backups.Count; i++)
            {
                var item = backups[i];
                string target = BackupTarget(item.RelativePath);
                if (!item.Existed)
                {
                    if (File.Exists(target)) File.Delete(target);
                    continue;
                }
                string saved = Path.Combine(Active, i.ToString());
                if (File.Exists(target) && ComputeFileSha256(saved) == ComputeFileSha256(target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(saved, temp);
                    File.Move(temp, target, true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            Directory.Move(Active, Done);
            _lastStat.Clear();
        }
        _installPending = false;
        try { ClearInactive(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal sealed class InstallTransaction(ManifestStore store) : IDisposable
    {
        private bool _committed;

        public async Task CommitAsync(Func<ManifestDocument, ManifestDocument> mutate, CancellationToken ct)
        {
            var next = mutate(Clone(store._current)) with { UpdatedAt = DateTimeOffset.UtcNow };
            await store.WriteAtomicallyLockedAsync(next, ct);
            Commit();
            store._current = next;
        }

        public void Commit()
        {
            Directory.Move(store.Active, store.Done);
            _committed = true;
            store._lastStat.Clear();
        }

        public void Dispose()
        {
            try
            {
                if (!_committed) store.RecoverInstall();
                else
                {
                    store._installPending = false;
                    try { store.ClearInactive(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            finally { store._gate.Release(); }
        }
    }
}
