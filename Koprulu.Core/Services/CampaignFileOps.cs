using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static class CampaignFileOps
{
    public static void MoveFileOverwrite(string sourcePath, string destPath, FileTransactionEngine? tx = null) =>
        ExecuteIoWithLockHint(() =>
        {
            if (tx != null)
            {
                tx.MoveFileWithBackup(sourcePath, destPath);
                return;
            }

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            if (File.Exists(destPath))
                File.SetAttributes(destPath, FileAttributes.Normal);
            File.Move(sourcePath, destPath, overwrite: true);
        }, "写入文件", destPath);

    public static void CopyFileOverwrite(string sourcePath, string destPath, FileTransactionEngine? tx = null) =>
        ExecuteIoWithLockHint(() =>
        {
            if (tx != null)
            {
                tx.CopyFileWithBackup(sourcePath, destPath);
                return;
            }

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            if (File.Exists(destPath))
                File.SetAttributes(destPath, FileAttributes.Normal);
            File.Copy(sourcePath, destPath, overwrite: true);
        }, "写入文件", destPath);

    public static void DeleteFileSafe(string path) =>
        ExecuteIoWithLockHint(() =>
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }, "删除文件", path);

    public static void DeleteDirectorySafe(string path) =>
        ExecuteIoWithLockHint(() =>
        {
            PathSafety.DeleteDirectoryNoFollow(path);
        }, "清理目录", path);

    public static void ExecuteIoWithLockHint(Action ioAction, string operation, string targetPath)
    {
        try
        {
            ioAction();
        }
        catch (IOException ex)
        {
            throw new IOException(ClassifyIoExceptionMessage(ex, operation, targetPath), ex);
        }
    }

    public static string ClassifyIoExceptionMessage(IOException ex, string operation, string targetPath)
    {
        var name = Path.GetFileName(targetPath);
        const int ErrorSharingViolation = unchecked((int)0x80070020);
        const int ErrorLockViolation = unchecked((int)0x80070021);
        const int ErrorDiskFull = unchecked((int)0x80070070);
        const int ErrorHandleDiskFull = unchecked((int)0x80070027);
        const int ErrorFilenameExcedRange = unchecked((int)0x800700CE);

        return ex.HResult switch
        {
            ErrorSharingViolation or ErrorLockViolation =>
                $"无法{operation} {name}，文件正被占用，请确认《星际争霸 II》或地图编辑器已完全关闭。",
            ErrorDiskFull or ErrorHandleDiskFull =>
                $"无法{operation} {name}，目标磁盘空间不足。",
            ErrorFilenameExcedRange =>
                $"无法{operation} {name}，目标路径过长，请将游戏目录或战役包移至较短路径。",
            _ => $"无法{operation} {name}：{ex.Message}"
        };
    }
}
