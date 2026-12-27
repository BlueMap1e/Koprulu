using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed class FileTransactionRollbackException(
    string message,
    string backupDirectory,
    Exception innerException) : IOException(message, innerException)
{
    public string BackupDirectory { get; } = backupDirectory;
}

/// <summary>
/// Same-volume prepare -> backup -> commit -> rollback transaction engine for file/directory deployments,
/// optionally paired with an <see cref="InstalledManifestStore"/> owner ledger.
/// </summary>
internal sealed class FileTransactionEngine : IDisposable
{
    private readonly string _backupRoot;
    private readonly string? _targetRoot;
    private readonly InstalledManifestStore? _manifestStore;
    private readonly string? _ownerId;
    private readonly string? _ownerTitle;
    private readonly string? _ownerSourcePath;
    private readonly bool _mergeWithExistingManifest;

    private readonly Stack<Action> _undoActions = new();
    private readonly HashSet<string> _touchedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _backedUpExistingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _trackedNewFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<InstalledManifestEntry> _deployedEntries = [];
    private int _backupSeq;
    private bool _committed;
    private bool _rolledBack;

    public FileTransactionEngine(
        string backupRoot,
        string? targetRoot = null,
        InstalledManifestStore? manifestStore = null,
        string? ownerId = null,
        string? ownerTitle = null,
        string? ownerSourcePath = null,
        bool mergeWithExistingManifest = false)
    {
        if (string.IsNullOrWhiteSpace(backupRoot))
            throw new ArgumentException("备份目录路径不能为空。", nameof(backupRoot));

        _backupRoot = Path.GetFullPath(backupRoot);
        _targetRoot = string.IsNullOrWhiteSpace(targetRoot) ? null : NormalizePath(targetRoot);
        _manifestStore = manifestStore;
        _ownerId = ownerId;
        _ownerTitle = ownerTitle;
        _ownerSourcePath = ownerSourcePath;
        _mergeWithExistingManifest = mergeWithExistingManifest;
    }

    public string BackupRoot => _backupRoot;

    public static string CreateBackupRoot(string preferredRoot, string prefix = ".koprulu_backup_")
    {
        var name = prefix + Guid.NewGuid().ToString("N")[..12];
        var candidate = Path.Combine(preferredRoot, name);
        try
        {
            Directory.CreateDirectory(candidate);
            return candidate;
        }
        catch
        {
            var fallback = Path.Combine(Path.GetTempPath(), "Koprulu_Backup_" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    public void BackupAndRemoveTarget(string targetPath)
    {
        var fullPath = NormalizePath(targetPath);
        if (!_touchedPaths.Add(fullPath))
            return;

        if (File.Exists(fullPath))
        {
            _backedUpExistingPaths.Add(fullPath);
            MoveExistingFileToBackup(fullPath);
        }
        else if (Directory.Exists(fullPath))
        {
            _backedUpExistingPaths.Add(fullPath);
            MoveExistingDirectoryToBackup(fullPath);
        }
    }

    public void EnsureDirectoryCreated(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return;

        var fullDir = NormalizePath(dirPath);
        if (Directory.Exists(fullDir))
            return;

        var toCreate = new Stack<string>();
        var cursor = fullDir;
        while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor))
        {
            toCreate.Push(cursor);
            var parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                break;
            cursor = parent;
        }

        while (toCreate.Count > 0)
        {
            var dir = toCreate.Pop();
            if (Directory.Exists(dir))
                continue;

            Directory.CreateDirectory(dir);
            _undoActions.Push(() =>
            {
                if (Directory.Exists(dir) &&
                    !PathSafety.IsReparsePoint(dir) &&
                    !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                }
            });
        }
    }

    public void MoveFileWithBackup(string sourcePath, string destPath)
    {
        var fullDest = NormalizePath(destPath);
        if (_targetRoot != null)
            fullDest = PathSafety.EnsureUnderRoot(_targetRoot, fullDest);

        EnsureDirectoryCreated(Path.GetDirectoryName(fullDest));
        bool hadPrior = BackupExistingBeforeWrite(fullDest);

        if (File.Exists(sourcePath) && !PathSafety.IsReparsePoint(sourcePath))
            File.SetAttributes(sourcePath, FileAttributes.Normal);

        if (File.Exists(fullDest))
            File.SetAttributes(fullDest, FileAttributes.Normal);

        File.Move(sourcePath, fullDest, overwrite: true);
        TrackNewFileForUndo(fullDest);
        RecordDeployedEntry(fullDest, hadPrior);
    }

    public void CopyFileWithBackup(string sourcePath, string destPath)
    {
        var fullDest = NormalizePath(destPath);
        if (_targetRoot != null)
            fullDest = PathSafety.EnsureUnderRoot(_targetRoot, fullDest);

        EnsureDirectoryCreated(Path.GetDirectoryName(fullDest));
        bool hadPrior = BackupExistingBeforeWrite(fullDest);

        if (File.Exists(fullDest))
            File.SetAttributes(fullDest, FileAttributes.Normal);

        File.Copy(sourcePath, fullDest, overwrite: true);
        TrackNewFileForUndo(fullDest);
        RecordDeployedEntry(fullDest, hadPrior);
    }

    public void Commit()
    {
        if (_committed)
            return;

        if (_manifestStore != null && !string.IsNullOrWhiteSpace(_ownerId))
        {
            _manifestStore.RecordOwnerDeployment(
                _ownerId,
                _ownerTitle ?? _ownerId,
                _ownerSourcePath,
                _deployedEntries,
                mergeWithExisting: _mergeWithExistingManifest);
        }

        _committed = true;
        CleanupBackupRootBestEffort();
    }

    public void Rollback()
    {
        if (_committed || _rolledBack)
            return;

        _rolledBack = true;
        Exception? firstFailure = null;

        while (_undoActions.Count > 0)
        {
            var action = _undoActions.Pop();
            try
            {
                action();
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        if (firstFailure == null)
        {
            CleanupBackupRootBestEffort();
            return;
        }

        // Preserve _backupRoot on rollback failure so user can recover manually.
        throw new FileTransactionRollbackException(
            $"回滚失败，原始文件备份已保留在: {_backupRoot} ({firstFailure.Message})",
            _backupRoot,
            firstFailure);
    }

    public void Dispose()
    {
        if (!_committed && !_rolledBack)
        {
            try
            {
                Rollback();
            }
            catch
            {
                // Avoid masking original exception inside using-block Dispose
            }
        }
    }

    private void RecordDeployedEntry(string fullDest, bool hadPrior)
    {
        if (_targetRoot == null || _manifestStore == null || string.IsNullOrWhiteSpace(_ownerId))
            return;

        var rel = InstalledManifestStore.NormalizeRelativePath(Path.GetRelativePath(_targetRoot, fullDest));
        var fi = new FileInfo(fullDest);
        _deployedEntries.Add(new InstalledManifestEntry
        {
            RelativePath = rel,
            EntryType = InstalledManifestEntryType.File,
            SizeBytes = fi.Exists ? fi.Length : 0,
            LastWriteTimeUtcTicks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
            HadPriorTarget = hadPrior
        });
    }

    private bool BackupExistingBeforeWrite(string fullDest)
    {
        if (!_touchedPaths.Add(fullDest))
            return _backedUpExistingPaths.Contains(fullDest);

        if (File.Exists(fullDest))
        {
            _backedUpExistingPaths.Add(fullDest);
            MoveExistingFileToBackup(fullDest);
            return true;
        }

        if (Directory.Exists(fullDest))
        {
            _backedUpExistingPaths.Add(fullDest);
            MoveExistingDirectoryToBackup(fullDest);
            return true;
        }

        return false;
    }

    private void TrackNewFileForUndo(string fullDest)
    {
        if (!_trackedNewFiles.Add(fullDest))
            return;

        _undoActions.Push(() =>
        {
            if (File.Exists(fullDest))
            {
                if (!PathSafety.IsReparsePoint(fullDest))
                    File.SetAttributes(fullDest, FileAttributes.Normal);
                File.Delete(fullDest);
            }
        });
    }

    private void MoveExistingFileToBackup(string originalFile)
    {
        Directory.CreateDirectory(_backupRoot);
        var backupPath = Path.Combine(_backupRoot, $"{++_backupSeq}_{Path.GetFileName(originalFile)}");

        if (!PathSafety.IsReparsePoint(originalFile))
            File.SetAttributes(originalFile, FileAttributes.Normal);

        File.Move(originalFile, backupPath);

        _undoActions.Push(() =>
        {
            var parent = Path.GetDirectoryName(originalFile);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            if (File.Exists(originalFile))
            {
                File.SetAttributes(originalFile, FileAttributes.Normal);
                File.Delete(originalFile);
            }
            else if (Directory.Exists(originalFile))
            {
                PathSafety.DeleteDirectoryNoFollow(originalFile);
            }

            if (File.Exists(backupPath))
                File.Move(backupPath, originalFile);
        });
    }

    private void MoveExistingDirectoryToBackup(string originalDir)
    {
        Directory.CreateDirectory(_backupRoot);
        var backupPath = Path.Combine(_backupRoot, $"{++_backupSeq}_{Path.GetFileName(originalDir)}");
        MoveDirectoryCrossVolumeSafe(originalDir, backupPath);

        _undoActions.Push(() =>
        {
            var parent = Path.GetDirectoryName(originalDir);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            if (File.Exists(originalDir))
            {
                File.SetAttributes(originalDir, FileAttributes.Normal);
                File.Delete(originalDir);
            }
            else if (Directory.Exists(originalDir))
            {
                PathSafety.DeleteDirectoryNoFollow(originalDir);
            }

            if (Directory.Exists(backupPath))
                MoveDirectoryCrossVolumeSafe(backupPath, originalDir);
        });
    }

    private static void MoveDirectoryCrossVolumeSafe(string sourceDir, string destDir)
    {
        try
        {
            Directory.Move(sourceDir, destDir);
        }
        catch (IOException)
        {
            CopyDirectorySkippingReparsePoints(sourceDir, destDir);
            PathSafety.DeleteDirectoryNoFollow(sourceDir);
        }
    }

    private static void CopyDirectorySkippingReparsePoints(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in PathSafety.EnumerateFilesSkippingReparsePoints(sourceDir))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var target = Path.Combine(destDir, rel);
            var targetParent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetParent))
                Directory.CreateDirectory(targetParent);
            File.Copy(file, target, overwrite: true);
        }
    }

    private void CleanupBackupRootBestEffort()
    {
        try
        {
            if (Directory.Exists(_backupRoot))
                PathSafety.DeleteDirectoryNoFollow(_backupRoot);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
