using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed record DropClassification(
    List<string> PackageFiles,
    List<string> PackageDirectories,
    List<string> GeneralDirectories,
    int IgnoredCount);

public sealed record ImportSummary(
    int ImportedItemCount,
    long TotalBytesCopied,
    int SkippedSameLocationCount);

public sealed class PackageImporter
{
    private const int CopyBufferSize = 1024 * 1024;
    private const string TempSuffix = ".koprulu_import.tmp";

    public static DropClassification ClassifyDroppedPaths(IEnumerable<string> paths)
    {
        var packageFiles = new List<string>();
        var packageDirs = new List<string>();
        var generalDirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int ignoredCount = 0;

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                ignoredCount++;
                continue;
            }

            if (!seen.Add(fullPath))
                continue;

            if (Directory.Exists(fullPath))
            {
                if (PackageScanner.IsUnpackedPackageDirectory(fullPath))
                    packageDirs.Add(fullPath);
                else
                    generalDirs.Add(fullPath);
            }
            else if (File.Exists(fullPath))
            {
                if (PackageScanner.IsSupportedPackageFile(fullPath))
                    packageFiles.Add(fullPath);
                else
                    ignoredCount++;
            }
            else
            {
                ignoredCount++;
            }
        }

        return new DropClassification(packageFiles, packageDirs, generalDirs, ignoredCount);
    }

    public static (List<string> PackageFiles, List<string> PackageDirectories) CollectImportableItemsFromDirectory(
        string rootDirectory,
        CancellationToken ct = default)
    {
        var files = new List<string>();
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(rootDirectory))
        {
            CollectRecursive(rootDirectory, isRoot: true, seen, files, dirs, ct);
        }

        return (files, dirs);
    }

    private static void CollectRecursive(
        string dirPath,
        bool isRoot,
        HashSet<string> seen,
        List<string> files,
        List<string> dirs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!isRoot && PackageScanner.IsUnpackedPackageDirectory(dirPath))
        {
            if (seen.Add(dirPath))
                dirs.Add(dirPath);
            return;
        }

        IEnumerable<string> dirFiles;
        try
        {
            dirFiles = Directory.EnumerateFiles(dirPath, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
        {
            return;
        }

        foreach (var file in dirFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (PathSafety.IsReparsePoint(file))
                continue;
            if (PackageScanner.IsSupportedPackageFile(file) && seen.Add(file))
            {
                files.Add(file);
            }
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(dirPath, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
        {
            return;
        }

        foreach (var sub in subDirs)
        {
            if (PathSafety.IsReparsePoint(sub))
                continue;
            CollectRecursive(sub, isRoot: false, seen, files, dirs, ct);
        }
    }

    public async Task<ImportSummary> ImportAsync(
        IReadOnlyList<string> packageFiles,
        IReadOnlyList<string> packageDirectories,
        string targetLibraryDirectory,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetLibraryDirectory))
            throw new ArgumentException("目标战役库目录不能为空。", nameof(targetLibraryDirectory));

        return await Task.Run(() =>
        {
            Directory.CreateDirectory(targetLibraryDirectory);
            var libFull = NormalizeDirectoryPath(targetLibraryDirectory);

            var uniqueFiles = packageFiles
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var uniqueDirs = packageDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(NormalizeDirectoryPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var copyJobs = new List<(string SourceFile, string DestFile, long SizeBytes, string ItemLabel, int ItemIndex)>();
            int itemIndex = 0;
            int totalTopLevelItems = uniqueFiles.Count + uniqueDirs.Count;
            int skippedCount = 0;
            var importedItemIndices = new HashSet<int>();

            foreach (var file in uniqueFiles)
            {
                ct.ThrowIfCancellationRequested();
                itemIndex++;
                if (!File.Exists(file)) continue;

                var fileName = Path.GetFileName(file);
                var dest = Path.GetFullPath(Path.Combine(libFull, fileName));
                if (string.Equals(Path.GetFullPath(file), dest, StringComparison.OrdinalIgnoreCase))
                {
                    skippedCount++;
                    continue;
                }

                long size = new FileInfo(file).Length;
                copyJobs.Add((file, dest, size, fileName, itemIndex));
                importedItemIndices.Add(itemIndex);
            }

            foreach (var dir in uniqueDirs)
            {
                ct.ThrowIfCancellationRequested();
                itemIndex++;
                if (!Directory.Exists(dir)) continue;

                var dirFull = NormalizeDirectoryPath(dir);
                var dirName = Path.GetFileName(dirFull);
                var destRoot = NormalizeDirectoryPath(Path.Combine(libFull, dirName));

                if (string.Equals(dirFull, destRoot, StringComparison.OrdinalIgnoreCase) ||
                    IsSubPathOrEqual(libFull, dirFull))
                {
                    skippedCount++;
                    continue;
                }

                var dirFiles = PathSafety.EnumerateFilesSkippingReparsePoints(dirFull, ct)
                    .Where(f => !f.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (dirFiles.Count == 0)
                {
                    Directory.CreateDirectory(destRoot);
                    importedItemIndices.Add(itemIndex);
                    continue;
                }

                foreach (var srcFile in dirFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(dirFull, srcFile);
                    var destFile = Path.Combine(destRoot, rel);
                    long size = new FileInfo(srcFile).Length;
                    copyJobs.Add((srcFile, destFile, size, dirName, itemIndex));
                }
                importedItemIndices.Add(itemIndex);
            }

            long totalBytes = copyJobs.Sum(j => j.SizeBytes);
            long copiedBytes = 0;
            int lastReportedPct = -1;
            var buffer = new byte[CopyBufferSize];

            using var tx = new FileTransactionEngine(FileTransactionEngine.CreateBackupRoot(libFull, ".koprulu_import_backup_"));
            try
            {
                foreach (var job in copyJobs)
                {
                    ct.ThrowIfCancellationRequested();

                    var destDir = Path.GetDirectoryName(job.DestFile);
                    if (!string.IsNullOrEmpty(destDir))
                        tx.EnsureDirectoryCreated(destDir);

                    var tmpDest = job.DestFile + TempSuffix;
                    try
                    {
                        using (var srcStream = new FileStream(
                            job.SourceFile, FileMode.Open, FileAccess.Read, FileShare.Read,
                            CopyBufferSize, FileOptions.SequentialScan))
                        using (var dstStream = new FileStream(
                            tmpDest, FileMode.Create, FileAccess.Write, FileShare.None,
                            CopyBufferSize, FileOptions.SequentialScan))
                        {
                            int read;
                            while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                dstStream.Write(buffer, 0, read);
                                copiedBytes += read;

                                if (progress != null)
                                {
                                    double pct = totalBytes > 0
                                        ? 100.0 * copiedBytes / totalBytes
                                        : 100.0;
                                    int roundedPct = (int)Math.Clamp(pct, 0, 100);
                                    if (roundedPct != lastReportedPct)
                                    {
                                        lastReportedPct = roundedPct;
                                        progress.Report(new InstallProgress
                                        {
                                            Percentage = pct,
                                            Message = $"正在导入 ({job.ItemIndex}/{Math.Max(1, totalTopLevelItems)}): {job.ItemLabel} ({roundedPct}%)"
                                        });
                                    }
                                }
                            }

                            dstStream.Flush();
                        }

                        tx.MoveFileWithBackup(tmpDest, job.DestFile);
                    }
                    catch
                    {
                        try { if (File.Exists(tmpDest)) File.Delete(tmpDest); } catch { /* best-effort */ }
                        throw;
                    }
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }

            progress?.Report(new InstallProgress { Percentage = 100, Message = "导入完成" });
            return new ImportSummary(importedItemIndices.Count, copiedBytes, skippedCount);
        }, ct);
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsSubPathOrEqual(string candidateChild, string parent)
    {
        if (string.Equals(candidateChild, parent, StringComparison.OrdinalIgnoreCase))
            return true;

        var prefix = parent + Path.DirectorySeparatorChar;
        return candidateChild.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
