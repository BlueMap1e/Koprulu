using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed class CampaignInstaller
{
    private readonly ISevenZipService _sevenZip;
    private readonly InstalledManifestStore _manifestStore;

    public CampaignInstaller(
        ISevenZipService? sevenZipService = null,
        InstalledManifestStore? manifestStore = null)
    {
        _sevenZip = sevenZipService ?? new SevenZipClient();
        _manifestStore = manifestStore ?? new InstalledManifestStore();
    }

    private static readonly HashSet<string> ProtectedCampaignSubdirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "swarm", "void", "voidprologue", "nova"
    };

    public static void EnsureGameDirectories(string sc2RootPath)
    {
        string[] dirs =
        [
            Path.Combine(sc2RootPath, @"Maps\Campaign"),
            Path.Combine(sc2RootPath, @"Maps\Campaign\swarm"),
            Path.Combine(sc2RootPath, @"Maps\Campaign\swarm\evolution"),
            Path.Combine(sc2RootPath, @"Maps\Campaign\void"),
            Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue"),
            Path.Combine(sc2RootPath, @"Maps\Campaign\nova"),
            Path.Combine(sc2RootPath, @"Maps\CustomCampaigns"),
            Path.Combine(sc2RootPath, "Mods")
        ];

        foreach (var dir in dirs)
        {
            Directory.CreateDirectory(dir);
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
            {
                info.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
    }

    public async Task<ActiveCampaignInfo> InstallAsync(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
        => await InstallAsync(package, sc2RootPath, null, progress, ct);

    public async Task<ActiveCampaignInfo> InstallAsync(
        CampaignPackage package,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? protectedMods = null,
        string? archivePassword = null,
        bool preserveExistingMaps = false)
    {
        if (package.Campaign == CampaignType.Unknown)
            throw new InvalidOperationException("无法确定该战役包的所属战役，请先在战役库中指定战役分类。");

        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            progress?.Report(new InstallProgress { Percentage = 5, Message = "正在校验游戏目录..." });
            EnsureGameDirectories(sc2RootPath);

            string? stagingDir = null;
            try
            {
                string sourceDir;
                bool moveFromStaging;
                if (package.IsDirectory)
                {
                    if (!Directory.Exists(package.SourcePath))
                        throw new DirectoryNotFoundException($"找不到战役包目录: {package.SourcePath}");
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(package.SourcePath, ct).Count == 0)
                        throw new InvalidOperationException("战役包目录中未包含任何有效文件，已保留原有战役。");

                    sourceDir = package.SourcePath;
                    moveFromStaging = false;
                }
                else
                {
                    stagingDir = ExtractArchiveToStaging(package.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件，已保留原有战役。");

                    sourceDir = stagingDir;
                    moveFromStaging = true;
                }

                var ownerId = InstalledManifestOwnerIds.ForSlot(package.Campaign);
                using var tx = new FileTransactionEngine(
                    FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                    targetRoot: sc2RootPath,
                    manifestStore: _manifestStore,
                    ownerId: ownerId,
                    ownerTitle: package.Title,
                    ownerSourcePath: package.SourcePath,
                    mergeWithExistingManifest: preserveExistingMaps);
                try
                {
                    if (!preserveExistingMaps)
                    {
                        progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在备份并清理 {package.Campaign.ToDisplayName()} 旧战役文件..." });
                        BackupAndClearCampaignFolder(package.Campaign, sc2RootPath, clearPrologue: package.HasLotvPrologue, tx);
                    }
                    else
                    {
                        progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在准备向 {package.Campaign.ToDisplayName()} 增量覆盖..." });
                    }

                    var deployResult = DeployFromSourceDirectory(
                        sourceDir,
                        package,
                        sc2RootPath,
                        progress,
                        ct,
                        modsOnly: false,
                        startPct: moveFromStaging ? 68 : 20,
                        moveFromStaging: moveFromStaging,
                        tx: tx);

                    var installedMods = deployResult.InstalledMods;
                    if (!preserveExistingMaps)
                    {
                        CleanupUnusedCampaignMods(package.Campaign, sc2RootPath, currentActiveState, installedMods, progress, protectedMods, tx, ownerId);
                    }
                    else if (currentActiveState != null &&
                             currentActiveState.TryGetValue(package.Campaign, out var previousInfo) &&
                             previousInfo.InstalledMods.Count > 0)
                    {
                        installedMods = previousInfo.InstalledMods
                            .Concat(installedMods)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }

                    tx.Commit();
                    progress?.Report(new InstallProgress { Percentage = 100, Message = $"已激活: {package.Title}" });

                    return new ActiveCampaignInfo
                    {
                        Campaign = package.Campaign,
                        Title = package.Title,
                        Author = package.Author,
                        Version = package.Version,
                        FormatBadge = package.FormatBadge,
                        SourcePath = package.SourcePath,
                        ActivatedAt = DateTime.Now,
                        InstalledMods = installedMods
                    };
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            finally
            {
                CleanupStagingDirectoryBestEffort(stagingDir);
            }
        }, ct);
    }

    public async Task<ActiveCampaignInfo> RestoreDefaultAsync(
        CampaignType campaign,
        string sc2RootPath,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
        => await RestoreDefaultAsync(campaign, sc2RootPath, null, progress, ct);

    public async Task<ActiveCampaignInfo> RestoreDefaultAsync(
        CampaignType campaign,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? protectedMods = null)
    {
        if (campaign == CampaignType.Unknown)
            throw new ArgumentException("无效的战役类型", nameof(campaign));

        return await Task.Run(() =>
        {
            progress?.Report(new InstallProgress { Percentage = 20, Message = $"正在清理 {campaign.ToDisplayName()} 自定义地图..." });
            EnsureGameDirectories(sc2RootPath);
            var ownerId = InstalledManifestOwnerIds.ForSlot(campaign);
            ClearCampaignFolder(campaign, sc2RootPath, clearPrologue: campaign == CampaignType.LotV);

            DeleteExclusiveManifestEntries(sc2RootPath, ownerId);
            CleanupUnusedCampaignMods(campaign, sc2RootPath, currentActiveState, [], progress, protectedMods, tx: null, currentOwnerId: ownerId);
            _manifestStore.RemoveOwner(ownerId);

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"{campaign.ToDisplayName()} 已还原为暴雪原版" });

            return new ActiveCampaignInfo
            {
                Campaign = campaign,
                Title = "暴雪原版战役",
                Author = "Blizzard",
                Version = "-",
                FormatBadge = "原版",
                SourcePath = null,
                ActivatedAt = DateTime.Now,
                InstalledMods = []
            };
        }, ct);
    }

    public async Task<ActiveExtraModInfo> InstallExtraModAsync(
        CampaignPackage modPackage,
        string sc2RootPath,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? archivePassword = null)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            progress?.Report(new InstallProgress { Percentage = 10, Message = "正在校验 Mods 目录..." });
            EnsureGameDirectories(sc2RootPath);

            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            List<string> installedMods;
            string? stagingDir = null;

            try
            {
                bool isArchive = !modPackage.IsDirectory && !modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase);
                if (isArchive)
                {
                    stagingDir = ExtractArchiveToStaging(modPackage.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件。");
                }

                var ownerId = InstalledManifestOwnerIds.ForExtraMod(modPackage.Id);
                using var tx = new FileTransactionEngine(
                    FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                    targetRoot: sc2RootPath,
                    manifestStore: _manifestStore,
                    ownerId: ownerId,
                    ownerTitle: modPackage.Title,
                    ownerSourcePath: modPackage.SourcePath);
                try
                {
                    if (!modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
                    {
                        var modName = Path.GetFileName(modPackage.SourcePath);
                        CleanConflictingPayloadTarget(modsRoot, modName, isFolderPayload: false, tx);
                        var destPath = PathSafety.CombineUnderRoot(modsRoot, modName);
                        progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署 Mod: {modName}" });
                        CopyFileOverwrite(modPackage.SourcePath, destPath, tx);
                        installedMods = [modName];
                    }
                    else if (modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
                    {
                        var modName = Path.GetFileName(modPackage.SourcePath);
                        CleanConflictingPayloadTarget(modsRoot, modName, isFolderPayload: true, tx);
                        var files = PathSafety.EnumerateFilesSkippingReparsePoints(modPackage.SourcePath, ct);
                        int i = 0;
                        foreach (var file in files)
                        {
                            ct.ThrowIfCancellationRequested();
                            i++;
                            progress?.Report(new InstallProgress { Percentage = 20 + 75.0 * i / Math.Max(1, files.Count), Message = $"正在部署 Mod: {Path.GetFileName(file)}" });
                            var rel = Path.GetRelativePath(modPackage.SourcePath, file);
                            var destPath = PathSafety.CombineUnderRoot(modsRoot, Path.Combine(modName, rel));
                            CopyFileOverwrite(file, destPath, tx);
                        }
                        installedMods = [modName];
                    }
                    else if (isArchive && stagingDir != null)
                    {
                        installedMods = DeployFromSourceDirectory(
                            stagingDir, modPackage, sc2RootPath, progress, ct, modsOnly: true, startPct: 65, moveFromStaging: true, tx: tx).InstalledMods;
                    }
                    else
                    {
                        installedMods = DeployFromSourceDirectory(
                            modPackage.SourcePath, modPackage, sc2RootPath, progress, ct, modsOnly: true, startPct: 20, moveFromStaging: false, tx: tx).InstalledMods;
                    }

                    if (installedMods.Count == 0)
                        throw new InvalidOperationException("该补丁包中未找到可部署的 .SC2Mod 文件。");

                    tx.Commit();
                    progress?.Report(new InstallProgress { Percentage = 100, Message = $"已安装 Mod 补丁: {modPackage.Title}" });
                    return new ActiveExtraModInfo
                    {
                        Id = modPackage.Id,
                        Title = modPackage.Title,
                        SourcePath = modPackage.SourcePath,
                        ActivatedAt = DateTime.Now,
                        InstalledMods = installedMods
                    };
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            finally
            {
                CleanupStagingDirectoryBestEffort(stagingDir);
            }
        }, ct);
    }

    public async Task<ActiveLauncherCampaignInfo> InstallLauncherCampaignAsync(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? archivePassword = null)
    {
        if (!package.IsLauncherCampaign || string.IsNullOrWhiteSpace(package.LauncherMapRelativePath))
            throw new InvalidOperationException("该包不是有效的 Switcher 独立地图战役包。");

        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            progress?.Report(new InstallProgress { Percentage = 10, Message = "正在校验 Maps 与 Mods 目录..." });
            EnsureGameDirectories(sc2RootPath);

            string? stagingDir = null;
            try
            {
                bool isArchive = !package.IsDirectory && !package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase);
                if (isArchive)
                {
                    stagingDir = ExtractArchiveToStaging(package.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件。");
                }

                var ownerId = InstalledManifestOwnerIds.ForLauncherCampaign(package.Id);
                using var tx = new FileTransactionEngine(
                    FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                    targetRoot: sc2RootPath,
                    manifestStore: _manifestStore,
                    ownerId: ownerId,
                    ownerTitle: package.Title,
                    ownerSourcePath: package.SourcePath);
                try
                {
                    DeployResult deployResult;
                    if (!package.IsDirectory && package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
                    {
                        deployResult = DeployStandaloneMapFile(package, sc2RootPath, progress, tx);
                    }
                    else if (package.IsDirectory && package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
                    {
                        deployResult = DeployStandaloneMapDirectory(package, sc2RootPath, progress, ct, tx);
                    }
                    else if (isArchive && stagingDir != null)
                    {
                        deployResult = DeployFromSourceDirectory(
                            stagingDir, package, sc2RootPath, progress, ct, modsOnly: false, startPct: 65, moveFromStaging: true, tx: tx);
                    }
                    else
                    {
                        deployResult = DeployFromSourceDirectory(
                            package.SourcePath, package, sc2RootPath, progress, ct, modsOnly: false, startPct: 20, moveFromStaging: false, tx: tx);
                    }

                    if (deployResult.InstalledMaps.Count == 0)
                        throw new InvalidOperationException("该 Switcher 战役包中未找到可部署的 Maps 子目录地图。");

                    tx.Commit();
                    progress?.Report(new InstallProgress { Percentage = 100, Message = $"已安装 Switcher 战役: {package.Title}" });
                    return new ActiveLauncherCampaignInfo
                    {
                        Id = package.Id,
                        Title = package.Title,
                        Campaign = package.Campaign,
                        SourcePath = package.SourcePath,
                        MapsSubdir = package.MapsSubdir ?? string.Empty,
                        LauncherMapRelativePath = package.LauncherMapRelativePath.Replace('/', Path.DirectorySeparatorChar),
                        ActivatedAt = DateTime.Now,
                        AvailableMaps = package.SwitcherMapCandidates
                            .Select(m => m.Replace('/', Path.DirectorySeparatorChar))
                            .ToList(),
                        InstalledMaps = deployResult.InstalledMaps,
                        InstalledMods = deployResult.InstalledMods
                    };
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            finally
            {
                CleanupStagingDirectoryBestEffort(stagingDir);
            }
        }, ct);
    }

    public async Task UninstallLauncherCampaignAsync(
        ActiveLauncherCampaignInfo launcherInfo,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState = null,
        IEnumerable<ActiveExtraModInfo>? activeExtraMods = null,
        IEnumerable<ActiveLauncherCampaignInfo>? remainingLauncherCampaigns = null,
        IProgress<InstallProgress>? progress = null)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        await Task.Run(() =>
        {
            var ownerId = InstalledManifestOwnerIds.ForLauncherCampaign(launcherInfo.Id);
            var remainingList = remainingLauncherCampaigns?.ToList() ?? [];
            var protectedMapFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rem in remainingList)
            {
                foreach (var map in rem.InstalledMaps)
                    protectedMapFiles.Add(map);
            }

            var mapsRoot = Path.Combine(sc2RootPath, "Maps");
            var validatedMapPaths = new List<string>();
            foreach (var mapRel in launcherInfo.InstalledMaps)
            {
                if (protectedMapFiles.Contains(mapRel)) continue;
                validatedMapPaths.Add(PathSafety.CombineUnderRoot(mapsRoot, mapRel));
            }

            string? validatedSubdirPath = null;
            if (!string.IsNullOrWhiteSpace(launcherInfo.MapsSubdir))
            {
                validatedSubdirPath = PathSafety.CombineUnderRoot(mapsRoot, launcherInfo.MapsSubdir, allowEqual: true);
            }

            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            foreach (var mod in launcherInfo.InstalledMods)
            {
                PathSafety.CombineUnderRoot(modsRoot, mod);
            }

            DeleteExclusiveManifestEntries(sc2RootPath, ownerId);

            foreach (var fullPath in validatedMapPaths)
            {
                if (File.Exists(fullPath)) DeleteFileSafe(fullPath);
                else if (Directory.Exists(fullPath)) DeleteDirectorySafe(fullPath);
            }

            if (validatedSubdirPath != null && Directory.Exists(validatedSubdirPath))
            {
                PruneEmptyDirectories(validatedSubdirPath);
            }

            var modsToKeep = CollectModsToKeep(currentActiveState, activeExtraMods, remainingList, ownerId);
            DeleteUnusedMods(sc2RootPath, launcherInfo.InstalledMods, modsToKeep);
            _manifestStore.RemoveOwner(ownerId);

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已卸载 Switcher 战役: {launcherInfo.Title}" });
        });
    }

    public async Task UninstallExtraModAsync(
        ActiveExtraModInfo modInfo,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState = null,
        IEnumerable<ActiveExtraModInfo>? remainingExtraMods = null,
        IProgress<InstallProgress>? progress = null,
        IEnumerable<ActiveLauncherCampaignInfo>? activeLauncherCampaigns = null)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        await Task.Run(() =>
        {
            var ownerId = InstalledManifestOwnerIds.ForExtraMod(modInfo.Id);
            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            foreach (var mod in modInfo.InstalledMods)
            {
                PathSafety.CombineUnderRoot(modsRoot, mod);
            }

            DeleteExclusiveManifestEntries(sc2RootPath, ownerId);

            var modsToKeep = CollectModsToKeep(currentActiveState, remainingExtraMods, activeLauncherCampaigns, ownerId);
            DeleteUnusedMods(sc2RootPath, modInfo.InstalledMods, modsToKeep);
            _manifestStore.RemoveOwner(ownerId);

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已卸载 Mod 补丁: {modInfo.Title}" });
        });
    }

    private HashSet<string> CollectModsToKeep(
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IEnumerable<ActiveExtraModInfo>? extraMods,
        IEnumerable<ActiveLauncherCampaignInfo>? launcherCampaigns,
        string? excludedOwnerId = null)
    {
        var modsToKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (currentActiveState != null)
        {
            foreach (var info in currentActiveState.Values)
                foreach (var m in info.InstalledMods)
                    modsToKeep.Add(m);
        }
        if (extraMods != null)
        {
            foreach (var extra in extraMods)
                foreach (var m in extra.InstalledMods)
                    modsToKeep.Add(m);
        }
        if (launcherCampaigns != null)
        {
            foreach (var launcher in launcherCampaigns)
                foreach (var m in launcher.InstalledMods)
                    modsToKeep.Add(m);
        }

        foreach (var relPath in _manifestStore.GetReferencedPathsExcludingOwner(excludedOwnerId))
        {
            if (relPath.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase))
            {
                var modRel = relPath["Mods/".Length..];
                if (PayloadPathHelper.TryExtractPayloadSegment(modRel, ".SC2Mod", out var modRoot, out _, out _))
                {
                    modsToKeep.Add(modRoot.Replace('/', Path.DirectorySeparatorChar));
                }
            }
        }

        return modsToKeep;
    }

    private void DeleteExclusiveManifestEntries(string sc2RootPath, string ownerId)
    {
        var exclusiveRelPaths = _manifestStore.GetExclusivePathsForOwner(ownerId);
        if (exclusiveRelPaths.Count == 0)
            return;

        var modsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Mods"));
        var mapsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Maps"));
        var candidateEmptyDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rel in exclusiveRelPaths)
        {
            var fullPath = PathSafety.CombineUnderRoot(sc2RootPath, rel);
            if (File.Exists(fullPath))
            {
                DeleteFileSafe(fullPath);
                var parent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parent))
                    candidateEmptyDirs.Add(parent);
            }
            else if (Directory.Exists(fullPath))
            {
                DeleteDirectorySafe(fullPath);
                var parent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parent))
                    candidateEmptyDirs.Add(parent);
            }
        }

        foreach (var dir in candidateEmptyDirs.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsUpToRoots(dir, modsRoot, mapsRoot);
        }
    }

    private static void PruneEmptyParentsUpToRoots(string dir, string modsRoot, string mapsRoot)
    {
        var cursor = Path.GetFullPath(dir);
        while (!string.IsNullOrEmpty(cursor) && Directory.Exists(cursor))
        {
            if (string.Equals(cursor, modsRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cursor, mapsRoot, StringComparison.OrdinalIgnoreCase) ||
                PathSafety.IsReparsePoint(cursor))
            {
                break;
            }

            if (!cursor.StartsWith(modsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !cursor.StartsWith(mapsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (Directory.EnumerateFileSystemEntries(cursor).Any())
                break;

            Directory.Delete(cursor, recursive: false);
            cursor = Path.GetDirectoryName(cursor) ?? string.Empty;
        }
    }

    private static void DeleteUnusedMods(
        string sc2RootPath,
        IEnumerable<string> candidateMods,
        HashSet<string> modsToKeep)
    {
        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var pathsToDelete = new List<string>();
        foreach (var mod in candidateMods)
        {
            if (modsToKeep.Contains(mod)) continue;
            pathsToDelete.Add(PathSafety.CombineUnderRoot(modsRoot, mod));
        }

        foreach (var modPath in pathsToDelete)
        {
            if (File.Exists(modPath)) DeleteFileSafe(modPath);
            else if (Directory.Exists(modPath)) DeleteDirectorySafe(modPath);
        }
    }

    private static void PruneEmptyDirectories(string rootDir)
    {
        if (PathSafety.IsReparsePoint(rootDir))
            return;

        foreach (var sub in Directory.EnumerateDirectories(rootDir).ToList())
        {
            if (!PathSafety.IsReparsePoint(sub))
                PruneEmptyDirectories(sub);
        }
        if (!Directory.EnumerateFileSystemEntries(rootDir).Any())
        {
            Directory.Delete(rootDir, recursive: false);
        }
    }

    /// <summary>
    /// Moves any .SC2Mod in StarCraft II\Mods\ that is not tracked as needed by currently active campaigns
    /// or extra Mod patches into StarCraft II\Mods\.disabled\ so StarCraft II won't load unused legacy mods.
    /// </summary>
    public static int ArchiveUnusedMods(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo> currentActiveState,
        IEnumerable<string>? protectedMods = null)
    {
        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        if (!Directory.Exists(modsRoot))
            return 0;

        var activeMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in currentActiveState.Values)
        {
            foreach (var mod in info.InstalledMods)
                activeMods.Add(mod);
        }
        if (protectedMods != null)
        {
            foreach (var mod in protectedMods)
                activeMods.Add(mod);
        }

        var disabledDir = Path.Combine(modsRoot, ".disabled");
        int movedCount = 0;

        foreach (var file in Directory.EnumerateFiles(modsRoot, "*.SC2Mod", SearchOption.TopDirectoryOnly).ToList())
        {
            var name = Path.GetFileName(file);
            if (activeMods.Contains(name)) continue;

            Directory.CreateDirectory(disabledDir);
            var dest = Path.Combine(disabledDir, name);
            if (File.Exists(dest)) DeleteFileSafe(dest);
            File.Move(file, dest);
            movedCount++;
        }

        foreach (var dir in Directory.EnumerateDirectories(modsRoot, "*.SC2Mod", SearchOption.TopDirectoryOnly).ToList())
        {
            var name = Path.GetFileName(dir);
            if (activeMods.Contains(name)) continue;

            Directory.CreateDirectory(disabledDir);
            var dest = Path.Combine(disabledDir, name);
            if (Directory.Exists(dest)) DeleteDirectorySafe(dest);
            Directory.Move(dir, dest);
            movedCount++;
        }

        return movedCount;
    }

    private void CleanupUnusedCampaignMods(
        CampaignType targetCampaign,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IReadOnlyCollection<string> newlyInstalledMods,
        IProgress<InstallProgress>? progress,
        IEnumerable<string>? protectedMods = null,
        FileTransactionEngine? tx = null,
        string? currentOwnerId = null)
    {
        if (currentActiveState == null ||
            !currentActiveState.TryGetValue(targetCampaign, out var previousInfo) ||
            previousInfo.InstalledMods.Count == 0)
        {
            return;
        }

        var modsToKeep = new HashSet<string>(newlyInstalledMods, StringComparer.OrdinalIgnoreCase);
        foreach (var (camp, info) in currentActiveState)
        {
            if (camp == targetCampaign) continue;
            foreach (var mod in info.InstalledMods)
                modsToKeep.Add(mod);
        }
        if (protectedMods != null)
        {
            foreach (var mod in protectedMods)
                modsToKeep.Add(mod);
        }

        foreach (var relPath in _manifestStore.GetReferencedPathsExcludingOwner(currentOwnerId))
        {
            if (relPath.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase))
            {
                var modRel = relPath["Mods/".Length..];
                if (PayloadPathHelper.TryExtractPayloadSegment(modRel, ".SC2Mod", out var modRoot, out _, out _))
                {
                    modsToKeep.Add(modRoot.Replace('/', Path.DirectorySeparatorChar));
                }
            }
        }

        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var pathsToDelete = new List<(string ModName, string ModPath)>();
        foreach (var oldMod in previousInfo.InstalledMods)
        {
            if (modsToKeep.Contains(oldMod)) continue;
            pathsToDelete.Add((oldMod, PathSafety.CombineUnderRoot(modsRoot, oldMod)));
        }

        foreach (var (oldMod, modPath) in pathsToDelete)
        {
            if (tx != null)
            {
                if (File.Exists(modPath) || Directory.Exists(modPath))
                {
                    tx.BackupAndRemoveTarget(modPath);
                    progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
                }
            }
            else if (File.Exists(modPath))
            {
                DeleteFileSafe(modPath);
                progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
            }
            else if (Directory.Exists(modPath))
            {
                DeleteDirectorySafe(modPath);
                progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
            }
        }
    }

    public static Dictionary<CampaignType, ActiveCampaignInfo> DetectActiveCampaigns(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? savedState = null)
    {
        var result = new Dictionary<CampaignType, ActiveCampaignInfo>();
        CampaignType[] campaigns = [CampaignType.WoL, CampaignType.HotS, CampaignType.LotV, CampaignType.NCO];

        foreach (var campaign in campaigns)
        {
            var folder = Path.Combine(sc2RootPath, campaign.GetCampaignRelativeFolder());
            var metadataPath = Path.Combine(folder, "metadata.txt");

            if (File.Exists(metadataPath))
            {
                var info = ReadMetadataAsActive(campaign, metadataPath);
                if (savedState != null &&
                    savedState.TryGetValue(campaign, out var saved) &&
                    !string.IsNullOrEmpty(saved.SourcePath) &&
                    string.Equals(saved.FormatBadge, "CCM", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(saved.Title.Trim(), info.Title.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    info.SourcePath = saved.SourcePath;
                    info.ActivatedAt = saved.ActivatedAt;
                    info.InstalledMods = saved.InstalledMods;
                }
                result[campaign] = info;
                continue;
            }

            bool hasMaps = HasCampaignMaps(campaign, folder, sc2RootPath);
            if (hasMaps)
            {
                if (savedState != null &&
                    savedState.TryGetValue(campaign, out var saved) &&
                    saved.IsCustom &&
                    !string.Equals(saved.FormatBadge, "CCM", StringComparison.OrdinalIgnoreCase))
                {
                    result[campaign] = saved;
                }
                else
                {
                    result[campaign] = new ActiveCampaignInfo
                    {
                        Campaign = campaign,
                        Title = "已安装自定义战役（非CCM）",
                        Author = "未知",
                        Version = "-",
                        FormatBadge = "非CCM"
                    };
                }
            }
            else
            {
                result[campaign] = new ActiveCampaignInfo
                {
                    Campaign = campaign,
                    Title = "暴雪原版战役",
                    Author = "Blizzard",
                    Version = "-",
                    FormatBadge = "原版"
                };
            }
        }

        return result;
    }

    public static bool ReconcileStateWithDisk(
        string sc2RootPath,
        List<ActiveExtraModInfo> extraMods,
        List<ActiveLauncherCampaignInfo> launcherCampaigns,
        InstalledManifestStore? manifestStore = null)
    {
        if (string.IsNullOrWhiteSpace(sc2RootPath) || !Directory.Exists(sc2RootPath))
            return false;

        bool changed = false;
        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");

        for (int i = extraMods.Count - 1; i >= 0; i--)
        {
            var item = extraMods[i];
            var existingMods = FilterExistingEntries(modsRoot, item.InstalledMods);
            if (existingMods.Count == 0)
            {
                extraMods.RemoveAt(i);
                manifestStore?.RemoveOwner(InstalledManifestOwnerIds.ForExtraMod(item.Id));
                changed = true;
            }
            else if (existingMods.Count != item.InstalledMods.Count)
            {
                item.InstalledMods = existingMods;
                changed = true;
            }
        }

        for (int i = launcherCampaigns.Count - 1; i >= 0; i--)
        {
            var item = launcherCampaigns[i];
            var existingMaps = FilterExistingEntries(mapsRoot, item.InstalledMaps);
            if (existingMaps.Count == 0)
            {
                launcherCampaigns.RemoveAt(i);
                manifestStore?.RemoveOwner(InstalledManifestOwnerIds.ForLauncherCampaign(item.Id));
                changed = true;
                continue;
            }

            if (existingMaps.Count != item.InstalledMaps.Count)
            {
                item.InstalledMaps = existingMaps;
                changed = true;
            }

            var existingMods = FilterExistingEntries(modsRoot, item.InstalledMods);
            if (existingMods.Count != item.InstalledMods.Count)
            {
                item.InstalledMods = existingMods;
                changed = true;
            }

            if (item.AvailableMaps.Count > 0)
            {
                var existingAvailable = FilterExistingEntries(mapsRoot, item.AvailableMaps);
                if (existingAvailable.Count > 0 && existingAvailable.Count != item.AvailableMaps.Count)
                {
                    item.AvailableMaps = existingAvailable;
                    changed = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(item.LauncherMapRelativePath))
            {
                bool launcherExists = PathSafety.TryCombineUnderRoot(mapsRoot, item.LauncherMapRelativePath, out var launcherFull)
                                      && (File.Exists(launcherFull) || Directory.Exists(launcherFull));
                if (!launcherExists)
                {
                    item.LauncherMapRelativePath = item.AvailableMaps.FirstOrDefault() ?? existingMaps[0];
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static List<string> FilterExistingEntries(string rootDir, IEnumerable<string> relativePaths)
    {
        var kept = new List<string>();
        foreach (var rel in relativePaths)
        {
            if (PathSafety.TryCombineUnderRoot(rootDir, rel, out var full) &&
                (File.Exists(full) || Directory.Exists(full)))
            {
                kept.Add(rel);
            }
        }
        return kept;
    }

    private static bool HasCampaignMaps(CampaignType campaign, string folder, string sc2RootPath)
    {
        if (campaign == CampaignType.WoL)
        {
            return Directory.Exists(folder) &&
                   Directory.EnumerateFileSystemEntries(folder, "*.SC2Map", new EnumerationOptions
                   {
                       RecurseSubdirectories = false,
                       IgnoreInaccessible = true,
                       AttributesToSkip = FileAttributes.ReparsePoint
                   }).Any();
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        if (Directory.Exists(folder) &&
            Directory.EnumerateFileSystemEntries(folder, "*.SC2Map", options).Any())
        {
            return true;
        }

        if (campaign == CampaignType.LotV)
        {
            var prologueDir = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");
            if (Directory.Exists(prologueDir) &&
                Directory.EnumerateFileSystemEntries(prologueDir, "*.SC2Map", options).Any())
            {
                return true;
            }
        }

        return false;
    }

    private static ActiveCampaignInfo ReadMetadataAsActive(CampaignType campaign, string metadataPath)
    {
        var text = MetadataParser.DecodeTextSmart(File.ReadAllBytes(metadataPath));
        var meta = MetadataParser.ParseCcmMetadata(text);

        return new ActiveCampaignInfo
        {
            Campaign = campaign,
            Title = !string.IsNullOrEmpty(meta.Title) ? meta.Title : "自定义战役",
            Author = !string.IsNullOrEmpty(meta.Author) ? meta.Author : "未知",
            Version = !string.IsNullOrEmpty(meta.Version) ? meta.Version : "-",
            FormatBadge = "CCM"
        };
    }

    private static void ClearCampaignFolder(CampaignType campaign, string sc2RootPath, bool clearPrologue) =>
        ClearOrBackupCampaignFolder(campaign, sc2RootPath, clearPrologue, tx: null);

    private static void BackupAndClearCampaignFolder(
        CampaignType campaign,
        string sc2RootPath,
        bool clearPrologue,
        FileTransactionEngine tx) =>
        ClearOrBackupCampaignFolder(campaign, sc2RootPath, clearPrologue, tx);

    private static void ClearOrBackupCampaignFolder(
        CampaignType campaign,
        string sc2RootPath,
        bool clearPrologue,
        FileTransactionEngine? tx)
    {
        var targetDir = Path.Combine(sc2RootPath, campaign.GetCampaignRelativeFolder());
        if (!Directory.Exists(targetDir)) return;

        void RemoveEntry(string path, bool isDir)
        {
            if (tx != null)
            {
                tx.BackupAndRemoveTarget(path);
            }
            else if (isDir)
            {
                DeleteDirectorySafe(path);
            }
            else
            {
                DeleteFileSafe(path);
            }
        }

        if (campaign == CampaignType.WoL)
        {
            foreach (var file in Directory.EnumerateFiles(targetDir).ToList())
            {
                RemoveEntry(file, isDir: false);
            }

            foreach (var subDir in Directory.EnumerateDirectories(targetDir).ToList())
            {
                var name = Path.GetFileName(subDir);
                if (!ProtectedCampaignSubdirs.Contains(name))
                {
                    RemoveEntry(subDir, isDir: true);
                }
            }
        }
        else
        {
            foreach (var file in Directory.EnumerateFiles(targetDir).ToList())
            {
                RemoveEntry(file, isDir: false);
            }

            foreach (var subDir in Directory.EnumerateDirectories(targetDir).ToList())
            {
                if (campaign == CampaignType.HotS && Path.GetFileName(subDir).Equals("evolution", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var evoFile in Directory.EnumerateFiles(subDir).ToList())
                    {
                        RemoveEntry(evoFile, isDir: false);
                    }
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
                    {
                        RemoveEntry(file, isDir: false);
                    }
                }
            }
        }
    }

    private sealed record DeployResult(List<string> InstalledMods, List<string> InstalledMaps);

    private static DeployResult DeployStandaloneMapFile(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        FileTransactionEngine? tx = null)
    {
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        var installedMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapRel = package.LauncherMapRelativePath!.Replace('\\', '/');
        var destPath = ResolveLauncherMapDestPath(mapsRoot, mapRel, installedMaps, tx);

        progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署独立地图: {Path.GetFileName(package.SourcePath)}" });
        CopyFileOverwrite(package.SourcePath, destPath, tx);
        return new DeployResult([], [.. installedMaps]);
    }

    private static DeployResult DeployStandaloneMapDirectory(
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

            var destPath = ResolveLauncherMapDestPath(mapsRoot, fullRel, installedMaps, tx);
            CopyFileOverwrite(file, destPath, tx);
        }

        return new DeployResult([], [.. installedMaps]);
    }

    private string ExtractArchiveToStaging(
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
            _sevenZip.ExtractAll(archivePath, stagingDir, ct, extractProgress, archivePassword);
            return stagingDir;
        }
        catch
        {
            CleanupStagingDirectoryBestEffort(stagingDir);
            throw;
        }
    }

    private static void CleanupStagingDirectoryBestEffort(string? stagingDir)
    {
        if (!string.IsNullOrEmpty(stagingDir) && Directory.Exists(stagingDir))
        {
            try { DeleteDirectorySafe(stagingDir); } catch { /* best-effort temp cleanup */ }
        }
    }

    private static string CreateArchiveStagingDirectory(string sc2RootPath)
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

    private static DeployResult DeployFromSourceDirectory(
        string sourceDir,
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly,
        double startPct,
        bool moveFromStaging = false,
        FileTransactionEngine? tx = null)
    {
        var allFiles = PathSafety.EnumerateFilesSkippingReparsePoints(sourceDir, ct);
        if (allFiles.Count == 0) return new DeployResult([], []);

        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        var campaignRoot = (modsOnly || package.IsLauncherCampaign)
            ? string.Empty
            : Path.Combine(sc2RootPath, package.Campaign.GetCampaignRelativeFolder());
        var mapsCampaignBase = Path.Combine(sc2RootPath, @"Maps\Campaign");
        var prologueRoot = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");

        var normalizedList = allFiles
            .Select(f => PayloadPathHelper.Normalize(Path.GetRelativePath(sourceDir, f)))
            .ToList();

        string? ccmPrefix = !modsOnly && (package.Format == PackageFormat.Ccm || package.IsEncrypted)
            ? GetCcmPrefix(normalizedList)
            : null;
        bool useCcmLayout = package.Format == PackageFormat.Ccm || (package.IsEncrypted && ccmPrefix != null);

        var replacedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

            var destPath = ResolveDestPath(
                package, useCcmLayout, normalized, ccmPrefix, modsRoot, mapsRoot, campaignRoot, mapsCampaignBase, prologueRoot, replacedMods, installedMaps, modsOnly, tx);

            if (destPath == null) continue;

            destPath = PathSafety.EnsureUnderRoot(sc2RootPath, destPath);

            if (moveFromStaging)
                MoveFileOverwrite(file, destPath, tx);
            else
                CopyFileOverwrite(file, destPath, tx);
        }

        return new DeployResult(
            [.. replacedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)],
            [.. installedMaps.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)]);
    }

    private static string? GetCcmPrefix(IEnumerable<string> normalizedPaths)
    {
        var metaPath = PayloadPathHelper.FindPackageMetadataPath(normalizedPaths);
        if (metaPath == null)
            return null;

        var idx = metaPath.LastIndexOf('/');
        return idx >= 0 ? metaPath[..(idx + 1)] : string.Empty;
    }

    private static string? ResolveDestPath(
        CampaignPackage package,
        bool useCcmLayout,
        string normalized,
        string? ccmPrefix,
        string modsRoot,
        string mapsRoot,
        string campaignRoot,
        string mapsCampaignBase,
        string prologueRoot,
        HashSet<string> replacedMods,
        HashSet<string> installedMaps,
        bool modsOnly,
        FileTransactionEngine? tx = null)
    {
        if (modsOnly)
        {
            if (TryStripPrefix(normalized, "Mods/", out var modOnlyRel))
                return ResolveModDestPath(modsRoot, modOnlyRel, replacedMods, tx);

            if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var modOnlyPayloadRel, out _))
                return ResolveModDestPath(modsRoot, modOnlyPayloadRel, replacedMods, tx);

            return null;
        }

        if (package.IsLauncherCampaign)
        {
            if (TryStripPrefix(normalized, "Mods/", out var launcherModRel))
                return ResolveModDestPath(modsRoot, launcherModRel, replacedMods, tx);

            if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var launcherModPayloadRel, out _))
                return ResolveModDestPath(modsRoot, launcherModPayloadRel, replacedMods, tx);

            if (TryStripPrefix(normalized, "Maps/", out var mapsRel) &&
                !mapsRel.StartsWith("campaign/", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveLauncherMapDestPath(mapsRoot, mapsRel, installedMaps, tx);
            }

            if (!string.IsNullOrWhiteSpace(package.MapsSubdir) &&
                PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var looseMapRel, out _))
            {
                var rel = $"{package.MapsSubdir.Replace('\\', '/').TrimEnd('/')}/{looseMapRel}";
                return ResolveLauncherMapDestPath(mapsRoot, rel, installedMaps, tx);
            }

            return null;
        }

        if (useCcmLayout)
        {
            var rel = (!string.IsNullOrEmpty(ccmPrefix) && normalized.StartsWith(ccmPrefix, StringComparison.OrdinalIgnoreCase))
                ? normalized[ccmPrefix.Length..]
                : normalized;

            if (TryStripPrefix(rel, "Mods/", out var ccmModRel))
                return ResolveModDestPath(modsRoot, ccmModRel, replacedMods, tx);

            if (PayloadPathHelper.TryExtractPayloadSegment(rel, ".SC2Mod", out _, out var modPayloadRel, out _))
                return ResolveModDestPath(modsRoot, modPayloadRel, replacedMods, tx);

            if (TryStripPrefix(rel, "lotvprologue/", out var prologueRel))
                return PathSafety.CombineUnderRoot(prologueRoot, prologueRel);

            return PathSafety.CombineUnderRoot(campaignRoot, rel);
        }

        // Standard non-CCM package
        if (TryStripPrefix(normalized, "Mods/", out var modRel))
            return ResolveModDestPath(modsRoot, modRel, replacedMods, tx);

        if (TryStripPrefix(normalized, "Maps/campaign/", out var campRel))
            return PathSafety.CombineUnderRoot(mapsCampaignBase, campRel);

        if (package.Campaign == CampaignType.HotS && TryStripPrefix(normalized, "evolution/", out var evoRel))
            return PathSafety.CombineUnderRoot(Path.Combine(campaignRoot, "evolution"), evoRel);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var stdModPayloadRel, out _))
            return ResolveModDestPath(modsRoot, stdModPayloadRel, replacedMods, tx);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var mapRelFromPayload, out _))
            return PathSafety.CombineUnderRoot(campaignRoot, mapRelFromPayload);

        return null;
    }

    private static string? ResolveModDestPath(
        string modsRoot,
        string modRelativeToModsRoot,
        HashSet<string> replacedMods,
        FileTransactionEngine? tx = null)
    {
        var fullModDest = PathSafety.CombineUnderRoot(modsRoot, modRelativeToModsRoot);
        if (!PayloadPathHelper.TryExtractPayloadSegment(modRelativeToModsRoot, ".SC2Mod", out var modTargetRel, out _, out _))
        {
            // Ignore non-.SC2Mod auxiliary files inside Mods/ (e.g. Mods/CM/readme.txt) so shared parent folders are never tracked or deleted.
            return null;
        }

        var trackedKey = modTargetRel.Replace('/', Path.DirectorySeparatorChar);
        if (replacedMods.Add(trackedKey))
        {
            bool isFolderMod = modRelativeToModsRoot.Length > modTargetRel.Length;
            CleanConflictingPayloadTarget(modsRoot, trackedKey, isFolderMod, tx);
        }

        return fullModDest;
    }

    private static string ResolveLauncherMapDestPath(
        string mapsRoot,
        string mapRelativeToMapsRoot,
        HashSet<string> installedMaps,
        FileTransactionEngine? tx = null)
    {
        var fullMapDest = PathSafety.CombineUnderRoot(mapsRoot, mapRelativeToMapsRoot);
        if (PayloadPathHelper.TryExtractPayloadSegment(mapRelativeToMapsRoot, ".SC2Map", out var mapRoot, out _, out _))
        {
            var trackedKey = mapRoot.Replace('/', Path.DirectorySeparatorChar);
            if (installedMaps.Add(trackedKey))
            {
                bool isFolderMap = mapRelativeToMapsRoot.Length > mapRoot.Length;
                CleanConflictingPayloadTarget(mapsRoot, trackedKey, isFolderMap, tx);
            }
        }
        else
        {
            installedMaps.Add(mapRelativeToMapsRoot.Replace('/', Path.DirectorySeparatorChar));
        }

        return fullMapDest;
    }

    private static bool TryStripPrefix(string input, string prefix, out string remainder)
    {
        if (input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = input[prefix.Length..];
            return !string.IsNullOrEmpty(remainder);
        }

        var idx = input.IndexOf("/" + prefix, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            remainder = input[(idx + 1 + prefix.Length)..];
            return !string.IsNullOrEmpty(remainder);
        }

        remainder = string.Empty;
        return false;
    }

    private static void CleanConflictingPayloadTarget(
        string baseRoot,
        string targetRelPath,
        bool isFolderPayload,
        FileTransactionEngine? tx = null)
    {
        var targetPath = PathSafety.CombineUnderRoot(baseRoot, targetRelPath);
        if (isFolderPayload && File.Exists(targetPath))
        {
            if (tx != null) tx.BackupAndRemoveTarget(targetPath);
            else DeleteFileSafe(targetPath);
        }
        else if (!isFolderPayload && Directory.Exists(targetPath))
        {
            if (tx != null) tx.BackupAndRemoveTarget(targetPath);
            else DeleteDirectorySafe(targetPath);
        }
    }

    private static void MoveFileOverwrite(string sourcePath, string destPath, FileTransactionEngine? tx = null) =>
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

    private static void CopyFileOverwrite(string sourcePath, string destPath, FileTransactionEngine? tx = null) =>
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

    private static void DeleteFileSafe(string path) =>
        ExecuteIoWithLockHint(() =>
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }, "删除文件", path);

    private static void DeleteDirectorySafe(string path) =>
        ExecuteIoWithLockHint(() =>
        {
            PathSafety.DeleteDirectoryNoFollow(path);
        }, "清理目录", path);

    private static void ExecuteIoWithLockHint(Action ioAction, string operation, string targetPath)
    {
        try
        {
            ioAction();
        }
        catch (IOException ex)
        {
            throw new IOException($"无法{operation} {Path.GetFileName(targetPath)}，请确认《星际争霸 II》已完全关闭。", ex);
        }
    }
}
