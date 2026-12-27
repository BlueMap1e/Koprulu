namespace Koprulu.Core.Services;

/// <summary>
/// Lightweight same-volume backup-and-rollback transaction for file/directory deployments.
/// Tracks newly created entries and moves overwritten/cleared entries to a temporary backup root
/// so failures or cancellations can restore the prior disk state cleanly.
/// </summary>
internal sealed class RollbackTransaction : IDisposable
{
    private readonly string _backupRoot;
    private readonly Stack<Action> _undoActions = new();
    private readonly HashSet<string> _touchedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _trackedNewFiles = new(StringComparer.OrdinalIgnoreCase);
    private int _backupSeq;
    private bool _committed;
    private bool _rolledBack;

    public RollbackTransaction(string backupRoot)
    {
        if (string.IsNullOrWhiteSpace(backupRoot))
            throw new ArgumentException("备份目录路径不能为空。", nameof(backupRoot));

        _backupRoot = Path.GetFullPath(backupRoot);
    }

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
            MoveExistingFileToBackup(fullPath);
        }
        else if (Directory.Exists(fullPath))
        {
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
        EnsureDirectoryCreated(Path.GetDirectoryName(fullDest));
        BackupExistingBeforeWrite(fullDest);

        if (File.Exists(sourcePath) && !PathSafety.IsReparsePoint(sourcePath))
            File.SetAttributes(sourcePath, FileAttributes.Normal);

        if (File.Exists(fullDest))
            File.SetAttributes(fullDest, FileAttributes.Normal);

        File.Move(sourcePath, fullDest, overwrite: true);
        TrackNewFileForUndo(fullDest);
    }

    public void CopyFileWithBackup(string sourcePath, string destPath)
    {
        var fullDest = NormalizePath(destPath);
        EnsureDirectoryCreated(Path.GetDirectoryName(fullDest));
        BackupExistingBeforeWrite(fullDest);

        if (File.Exists(fullDest))
            File.SetAttributes(fullDest, FileAttributes.Normal);

        File.Copy(sourcePath, fullDest, overwrite: true);
        TrackNewFileForUndo(fullDest);
    }

    public void Commit()
    {
        _committed = true;
        CleanupBackupRootBestEffort();
    }

    public void Rollback()
    {
        if (_committed || _rolledBack)
            return;

        _rolledBack = true;
        bool allRestored = true;

        while (_undoActions.Count > 0)
        {
            var action = _undoActions.Pop();
            try
            {
                action();
            }
            catch
            {
                allRestored = false;
            }
        }

        if (allRestored)
        {
            CleanupBackupRootBestEffort();
        }
    }

    public void Dispose()
    {
        if (!_committed && !_rolledBack)
        {
            Rollback();
        }
    }

    private void BackupExistingBeforeWrite(string fullDest)
    {
        if (!_touchedPaths.Add(fullDest))
            return;

        if (File.Exists(fullDest))
        {
            MoveExistingFileToBackup(fullDest);
        }
        else if (Directory.Exists(fullDest))
        {
            MoveExistingDirectoryToBackup(fullDest);
        }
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
