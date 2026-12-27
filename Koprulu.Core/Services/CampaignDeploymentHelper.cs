using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal sealed record DeployResult(List<string> InstalledMods, List<string> InstalledMaps, List<string> ConflictWarnings);

internal static class CampaignDeploymentHelper
{
    public static CampaignPackage BackfillEncryptedCcmMetadata(CampaignPackage original, string stagingDir)
    {
        var entries = PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir)
            .Select(f => PayloadPathHelper.Normalize(Path.GetRelativePath(stagingDir, f)))
            .ToList();
        var metaRel = PayloadPathHelper.FindPackageMetadataPath(entries);
        if (metaRel == null)
            return original;

        var metaFile = Path.Combine(stagingDir, metaRel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(metaFile))
            return original;

        var meta = MetadataParser.ParseCcmMetadata(MetadataParser.DecodeTextSmart(File.ReadAllBytes(metaFile)));
        var resolvedCampaign = original.Campaign != CampaignType.Unknown
            ? original.Campaign
            : (meta.Campaign != CampaignType.Unknown ? meta.Campaign : PackageScanner.InferCampaignFromPaths(entries));

        return new CampaignPackage
        {
            Id = original.Id,
            Title = !string.IsNullOrWhiteSpace(meta.Title) ? meta.Title : original.Title,
            Author = !string.IsNullOrWhiteSpace(meta.Author) ? meta.Author : "未知",
            Version = !string.IsNullOrWhiteSpace(meta.Version) ? meta.Version : original.Version,
            Description = meta.Description ?? original.Description,
            Campaign = resolvedCampaign,
            Format = PackageFormat.Ccm,
            Kind = original.Kind,
            SourcePath = original.SourcePath,
            IsDirectory = original.IsDirectory,
            HasLotvPrologue = original.HasLotvPrologue || meta.HasLotvPrologue,
            MapCount = original.MapCount,
            MapsSubdir = original.MapsSubdir,
            LauncherMapRelativePath = original.LauncherMapRelativePath,
            SwitcherMapCandidates = [.. original.SwitcherMapCandidates],
            ModDependencies = [.. original.ModDependencies],
            IsEncrypted = original.IsEncrypted,
            IsMetadataEncrypted = false,
            SizeBytes = original.SizeBytes,
            LastModified = original.LastModified
        };
    }

    public static void ClearOrBackupCampaignFolder(
        CampaignType campaign,
        string sc2RootPath,
        bool clearPrologue,
        FileTransactionEngine? tx)
    {
        var targetDir = Path.Combine(sc2RootPath, campaign.GetCampaignRelativeFolder());
        if (!Directory.Exists(targetDir)) return;

        void RemoveEntry(string path, bool isDir)
        {
            if (tx != null) tx.BackupAndRemoveTarget(path);
            else if (isDir) CampaignFileOps.DeleteDirectorySafe(path);
            else CampaignFileOps.DeleteFileSafe(path);
        }

        if (campaign == CampaignType.WoL)
        {
            foreach (var file in Directory.EnumerateFiles(targetDir).ToList())
                RemoveEntry(file, isDir: false);

            foreach (var subDir in Directory.EnumerateDirectories(targetDir).ToList())
            {
                if (!CampaignPathMapper.ProtectedCampaignSubdirs.Contains(Path.GetFileName(subDir)))
                    RemoveEntry(subDir, isDir: true);
            }
            return;
        }

        foreach (var file in Directory.EnumerateFiles(targetDir).ToList())
            RemoveEntry(file, isDir: false);

        foreach (var subDir in Directory.EnumerateDirectories(targetDir).ToList())
        {
            if (campaign == CampaignType.HotS && Path.GetFileName(subDir).Equals("evolution", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var evoFile in Directory.EnumerateFiles(subDir).ToList())
                    RemoveEntry(evoFile, isDir: false);
                foreach (var evoDir in Directory.EnumerateDirectories(subDir).ToList())
                    RemoveEntry(evoDir, isDir: true);
            }
            else
            {
                RemoveEntry(subDir, isDir: true);
            }
        }

        if (campaign == CampaignType.LotV && clearPrologue)
        {
            var prologueDir = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");
            if (Directory.Exists(prologueDir))
            {
                foreach (var file in Directory.EnumerateFiles(prologueDir).ToList())
                    RemoveEntry(file, isDir: false);
                foreach (var dir in Directory.EnumerateDirectories(prologueDir).ToList())
                    RemoveEntry(dir, isDir: true);
            }
        }
    }

    public static DeployResult DeployStandaloneMapFile(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        FileTransactionEngine? tx = null)
    {
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        var installedMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapRel = package.LauncherMapRelativePath!.Replace('\\', '/');
        var destPath = CampaignPathMapper.ResolveLauncherMapDestPath(mapsRoot, mapRel, installedMaps, tx);

        progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署独立地图: {Path.GetFileName(package.SourcePath)}" });
        CampaignFileOps.CopyFileOverwrite(package.SourcePath, destPath, tx);
        return new DeployResult([], [.. installedMaps], []);
    }

    public static DeployResult DeployStandaloneMapDirectory(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        FileTransactionEngine? tx = null)
    {
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        var installedMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapFolderRel = package.LauncherMapRelativePath!.Replace('\\', '/').TrimEnd('/');
        var files = PathSafety.EnumerateFilesSkippingReparsePoints(package.SourcePath, ct);

        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var rel = PayloadPathHelper.Normalize(Path.GetRelativePath(package.SourcePath, file));
            var fullRel = $"{mapFolderRel}/{rel}";
            if (i == files.Count - 1 || i % 10 == 0)
            {
                progress?.Report(new InstallProgress
                {
                    Percentage = 20 + 75.0 * (i + 1) / Math.Max(1, files.Count),
                    Message = $"正在部署独立地图: {Path.GetFileName(file)}"
                });
            }

            var destPath = CampaignPathMapper.ResolveLauncherMapDestPath(mapsRoot, fullRel, installedMaps, tx);
            CampaignFileOps.CopyFileOverwrite(file, destPath, tx);
        }

        return new DeployResult([], [.. installedMaps], []);
    }

    public static string ExtractArchiveToStaging(
        ISevenZipService sevenZip,
        string archivePath,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        string? archivePassword = null)
    {
        var stagingDir = CreateArchiveStagingDirectory(sc2RootPath);
        try
        {
            progress?.Report(new InstallProgress { Percentage = 18, Message = "正在使用 7-Zip 解压归档..." });
            var extractProgress = progress == null
                ? null
                : new SynchronousProgress<int>(pct => progress.Report(new InstallProgress
                {
                    Percentage = 18 + 0.47 * pct,
                    Message = $"正在解压归档 ({pct}%)..."
                }));
            sevenZip.ExtractAll(archivePath, stagingDir, ct, extractProgress, archivePassword);
            return stagingDir;
        }
        catch
        {
            CleanupStagingDirectoryBestEffort(stagingDir);
            throw;
        }
    }

    public static void CleanupStagingDirectoryBestEffort(string? stagingDir)
    {
        if (!string.IsNullOrEmpty(stagingDir) && Directory.Exists(stagingDir))
        {
            try { CampaignFileOps.DeleteDirectorySafe(stagingDir); } catch { /* best-effort */ }
        }
    }

    public static string CreateArchiveStagingDirectory(string sc2RootPath)
    {
        var folderName = ".koprulu_stage_" + Guid.NewGuid().ToString("N")[..12];
        var sameDriveCandidate = Path.Combine(sc2RootPath, folderName);
        try
        {
            Directory.CreateDirectory(sameDriveCandidate);
            return sameDriveCandidate;
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "Koprulu_Stage_" + Guid.NewGuid().ToString("N")[..12]);
        }
    }

    public static DeployResult DeployFromSourceDirectory(
        string sourceDir,
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly,
        double startPct,
        bool moveFromStaging = false,
        FileTransactionEngine? tx = null,
        bool preserveExistingMaps = false)
    {
        var allFiles = PathSafety.EnumerateFilesSkippingReparsePoints(sourceDir, ct);
        if (allFiles.Count == 0) return new DeployResult([], [], []);

        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        var campaignRoot = (modsOnly || package.IsLauncherCampaign)
            ? string.Empty
            : Path.Combine(sc2RootPath, package.Campaign.GetCampaignRelativeFolder());
        var prologueRoot = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");

        var normalizedList = allFiles
            .Select(f => PayloadPathHelper.Normalize(Path.GetRelativePath(sourceDir, f)))
            .ToList();

        string? ccmPrefix = !modsOnly && (package.Format == PackageFormat.Ccm || package.IsEncrypted)
            ? CampaignPathMapper.GetCcmPrefix(normalizedList)
            : null;
        bool useCcmLayout = package.Format == PackageFormat.Ccm || (package.IsEncrypted && ccmPrefix != null);

        var replacedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanedMapConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflictWarnings = new List<string>();

        for (int i = 0; i < allFiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = allFiles[i];
            var normalized = normalizedList[i];

            if (i == allFiles.Count - 1 || i % 10 == 0)
            {
                double pct = startPct + ((95.0 - startPct) * (i + 1) / allFiles.Count);
                progress?.Report(new InstallProgress { Percentage = pct, Message = $"正在部署: {Path.GetFileName(file)}" });
            }

            var destPath = CampaignPathMapper.ResolveDestPath(
                package, useCcmLayout, normalized, ccmPrefix, modsRoot, mapsRoot, campaignRoot, prologueRoot,
                replacedMods, installedMaps, cleanedMapConflicts, modsOnly, tx, preserveExistingMaps);

            if (destPath == null) continue;

            destPath = PathSafety.EnsureUnderRoot(sc2RootPath, destPath);
            if (destPath.StartsWith(Path.GetFullPath(modsRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                destPath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                ModReferenceManager.DetectModFileConflict(file, destPath, Path.GetRelativePath(modsRoot, destPath), conflictWarnings);
            }

            if (moveFromStaging)
                CampaignFileOps.MoveFileOverwrite(file, destPath, tx);
            else
                CampaignFileOps.CopyFileOverwrite(file, destPath, tx);
        }

        return new DeployResult(
            [.. replacedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)],
            [.. installedMaps.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)],
            conflictWarnings);
    }

    public static int CleanupOrphanStagingDirectories(string? sc2RootPath = null, TimeSpan? maxAge = null, string? tempRootOverride = null)
    {
        var threshold = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(1));
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(sc2RootPath) && Directory.Exists(sc2RootPath))
            roots.Add(sc2RootPath);

        var tempRoot = string.IsNullOrWhiteSpace(tempRootOverride) ? Path.GetTempPath() : tempRootOverride;
        if (Directory.Exists(tempRoot))
            roots.Add(tempRoot);

        int cleaned = 0;
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { continue; }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                bool isStaleTempDir =
                    name.StartsWith(".koprulu_stage_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Koprulu_Stage_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".koprulu_backup_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Koprulu_Backup_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".koprulu_import_backup_", StringComparison.OrdinalIgnoreCase);

                if (!isStaleTempDir || PathSafety.IsReparsePoint(dir))
                    continue;

                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) > threshold)
                        continue;

                    PathSafety.DeleteDirectoryNoFollow(dir);
                    cleaned++;
                }
                catch { /* Skip locked */ }
            }
        }

        return cleaned;
    }
}
