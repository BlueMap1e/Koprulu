using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed record PendingEncryptedInstallResult(
    CampaignPackage ResolvedPackage,
    ActiveCampaignInfo? ActiveCampaign = null,
    ActiveExtraModInfo? ExtraMod = null,
    ActiveLauncherCampaignInfo? LauncherCampaign = null);

public sealed class CampaignInstaller
{
    private readonly ISevenZipService _sevenZip;
    private readonly InstalledManifestStore _manifestStore;
    private readonly Func<bool> _isGameRunningCheck;

    public CampaignInstaller(
        ISevenZipService? sevenZipService = null,
        InstalledManifestStore? manifestStore = null,
        Func<bool>? isGameRunningCheck = null)
    {
        _sevenZip = sevenZipService ?? new SevenZipClient();
        _manifestStore = manifestStore ?? new InstalledManifestStore();
        _isGameRunningCheck = isGameRunningCheck ?? StarCraftLocator.IsStarCraftRunning;
    }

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
                info.Attributes &= ~FileAttributes.ReadOnly;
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
        bool preserveExistingMaps = false,
        bool allowWhenGameRunning = false)
    {
        EnsureNotExternalManaged(package);

        if (package.Campaign == CampaignType.Unknown && !(package.IsMetadataEncrypted && !package.IsDirectory))
            throw new InvalidOperationException("无法确定该战役包的所属战役，请先在战役库中指定战役分类。");

        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            EnsureGameNotRunning(allowWhenGameRunning);
            progress?.Report(new InstallProgress { Percentage = 5, Message = "正在校验游戏目录..." });
            EnsureGameDirectories(sc2RootPath);

            string? stagingDir = null;
            try
            {
                string sourceDir;
                bool moveFromStaging;
                var effectivePackage = package;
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
                    stagingDir = CampaignDeploymentHelper.ExtractArchiveToStaging(_sevenZip, package.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件，已保留原有战役。");

                    if (package.IsMetadataEncrypted)
                        effectivePackage = CampaignDeploymentHelper.BackfillEncryptedCcmMetadata(package, stagingDir);

                    if (effectivePackage.Campaign == CampaignType.Unknown)
                        throw new InvalidOperationException("无法确定该战役包的所属战役，请先在战役库中指定战役分类。");

                    sourceDir = stagingDir;
                    moveFromStaging = true;
                }

                return CampaignInstallExecutors.ExecuteCampaignSlotTransaction(
                    _manifestStore, sourceDir, effectivePackage, sc2RootPath, currentActiveState, progress, ct, protectedMods, preserveExistingMaps, moveFromStaging);
            }
            finally
            {
                CampaignDeploymentHelper.CleanupStagingDirectoryBestEffort(stagingDir);
            }
        }, ct);
    }

    public async Task<PendingEncryptedInstallResult> InstallEncryptedPendingAsync(
        CampaignPackage pendingPackage,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState = null,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        IEnumerable<string>? protectedMods = null,
        string? archivePassword = null,
        Func<CampaignPackage, CampaignType?>? campaignResolver = null,
        Func<CampaignPackage, Task<bool?>>? partialPatchDecider = null,
        bool allowWhenGameRunning = false)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(async () =>
        {
            EnsureGameNotRunning(allowWhenGameRunning);
            progress?.Report(new InstallProgress { Percentage = 5, Message = "正在校验游戏目录..." });
            EnsureGameDirectories(sc2RootPath);

            string? stagingDir = null;
            try
            {
                stagingDir = CampaignDeploymentHelper.ExtractArchiveToStaging(_sevenZip, pendingPackage.SourcePath, sc2RootPath, progress, ct, archivePassword);
                if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                    throw new InvalidOperationException("压缩包中未包含任何有效文件，已保留原有战役。");

                var inspected = ArchiveInspector.InspectDirectory(stagingDir, sourcePathHint: pendingPackage.SourcePath)
                    ?? throw new InvalidOperationException("无法识别加密压缩包内容：未包含有效的 .SC2Map 或 .SC2Mod。");

                EnsureNotExternalManaged(inspected);

                var effectiveCampaign = pendingPackage.Campaign != CampaignType.Unknown
                    ? pendingPackage.Campaign
                    : inspected.Campaign;

                if (inspected.Kind == PackageKind.Campaign && effectiveCampaign == CampaignType.Unknown)
                    effectiveCampaign = campaignResolver?.Invoke(inspected) ?? CampaignType.Unknown;

                var resolved = new CampaignPackage
                {
                    Id = pendingPackage.Id,
                    Title = !string.IsNullOrWhiteSpace(pendingPackage.Title) && inspected.Format == PackageFormat.Standard
                        ? pendingPackage.Title
                        : inspected.Title,
                    Author = inspected.Author,
                    Version = inspected.Version,
                    Description = inspected.Description,
                    Campaign = effectiveCampaign,
                    Format = inspected.Format,
                    Kind = inspected.Kind,
                    SourcePath = pendingPackage.SourcePath,
                    IsDirectory = false,
                    HasLotvPrologue = inspected.HasLotvPrologue,
                    MapCount = inspected.MapCount,
                    MapsSubdir = inspected.MapsSubdir,
                    LauncherMapRelativePath = inspected.LauncherMapRelativePath,
                    SwitcherMapCandidates = [.. inspected.SwitcherMapCandidates],
                    ModDependencies = [.. inspected.ModDependencies],
                    IsEncrypted = true,
                    SizeBytes = pendingPackage.SizeBytes,
                    LastModified = pendingPackage.LastModified
                };

                if (resolved.IsModPatch)
                    return new PendingEncryptedInstallResult(resolved, ExtraMod: CampaignInstallExecutors.ExecuteExtraModTransaction(_manifestStore, stagingDir, resolved, sc2RootPath, progress, ct, moveFromStaging: true));

                if (resolved.IsLauncherCampaign)
                    return new PendingEncryptedInstallResult(resolved, LauncherCampaign: CampaignInstallExecutors.ExecuteLauncherTransaction(_manifestStore, stagingDir, resolved, sc2RootPath, progress, ct, moveFromStaging: true));

                if (resolved.Campaign == CampaignType.Unknown)
                    throw new InvalidOperationException("无法确定该解密战役包的所属战役，请先在战役库中指定战役分类。");

                bool preserveExistingMaps = false;
                if (resolved.IsPartialCampaignWarning && partialPatchDecider != null)
                {
                    var decision = await partialPatchDecider(resolved).ConfigureAwait(false);
                    if (decision is null)
                        throw new OperationCanceledException("已取消本次局部地图补丁安装。");

                    preserveExistingMaps = decision.Value;
                }

                var active = CampaignInstallExecutors.ExecuteCampaignSlotTransaction(
                    _manifestStore, stagingDir, resolved, sc2RootPath, currentActiveState, progress, ct, protectedMods, preserveExistingMaps, moveFromStaging: true);
                return new PendingEncryptedInstallResult(resolved, ActiveCampaign: active);
            }
            finally
            {
                CampaignDeploymentHelper.CleanupStagingDirectoryBestEffort(stagingDir);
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
        IEnumerable<string>? protectedMods = null,
        bool allowWhenGameRunning = false)
    {
        if (campaign == CampaignType.Unknown)
            throw new ArgumentException("无效的战役类型", nameof(campaign));

        return await Task.Run(() =>
        {
            EnsureGameNotRunning(allowWhenGameRunning);
            progress?.Report(new InstallProgress { Percentage = 20, Message = $"正在清理 {campaign.ToDisplayName()} 自定义地图..." });
            EnsureGameDirectories(sc2RootPath);
            var ownerId = InstalledManifestOwnerIds.ForSlot(campaign);
            CampaignDeploymentHelper.ClearOrBackupCampaignFolder(campaign, sc2RootPath, clearPrologue: campaign == CampaignType.LotV, tx: null);

            ModReferenceManager.DeleteExclusiveManifestEntries(_manifestStore, sc2RootPath, ownerId);
            ModReferenceManager.CleanupUnusedCampaignMods(
                _manifestStore, campaign, sc2RootPath, currentActiveState, [], progress, protectedMods, tx: null, currentOwnerId: ownerId);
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
        string? archivePassword = null,
        bool allowWhenGameRunning = false)
    {
        EnsureNotExternalManaged(modPackage);

        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            EnsureGameNotRunning(allowWhenGameRunning);
            progress?.Report(new InstallProgress { Percentage = 10, Message = "正在校验 Mods 目录..." });
            EnsureGameDirectories(sc2RootPath);

            string? stagingDir = null;
            try
            {
                bool isArchive = !modPackage.IsDirectory && !modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase);
                if (isArchive)
                {
                    stagingDir = CampaignDeploymentHelper.ExtractArchiveToStaging(_sevenZip, modPackage.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件。");
                }

                return CampaignInstallExecutors.ExecuteExtraModTransaction(_manifestStore, stagingDir ?? modPackage.SourcePath, modPackage, sc2RootPath, progress, ct, moveFromStaging: isArchive);
            }
            finally
            {
                CampaignDeploymentHelper.CleanupStagingDirectoryBestEffort(stagingDir);
            }
        }, ct);
    }

    public async Task<ActiveLauncherCampaignInfo> InstallLauncherCampaignAsync(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? archivePassword = null,
        bool allowWhenGameRunning = false)
    {
        EnsureNotExternalManaged(package);

        if (!package.IsLauncherCampaign || string.IsNullOrWhiteSpace(package.LauncherMapRelativePath))
            throw new InvalidOperationException("该包不是有效的 Switcher 独立地图战役包。");

        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            EnsureGameNotRunning(allowWhenGameRunning);
            progress?.Report(new InstallProgress { Percentage = 10, Message = "正在校验 Maps 与 Mods 目录..." });
            EnsureGameDirectories(sc2RootPath);

            string? stagingDir = null;
            try
            {
                bool isArchive = !package.IsDirectory && !package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase);
                if (isArchive)
                {
                    stagingDir = CampaignDeploymentHelper.ExtractArchiveToStaging(_sevenZip, package.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件。");
                }

                return CampaignInstallExecutors.ExecuteLauncherTransaction(_manifestStore, stagingDir ?? package.SourcePath, package, sc2RootPath, progress, ct, moveFromStaging: isArchive);
            }
            finally
            {
                CampaignDeploymentHelper.CleanupStagingDirectoryBestEffort(stagingDir);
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
            EnsureGameNotRunning(allowWhenGameRunning: false);
            var ownerId = InstalledManifestOwnerIds.ForLauncherCampaign(launcherInfo.Id);
            var remainingList = remainingLauncherCampaigns?.ToList() ?? [];
            var protectedMapFiles = new HashSet<string>(
                remainingList.SelectMany(rem => rem.InstalledMaps),
                StringComparer.OrdinalIgnoreCase);

            var mapsRoot = Path.Combine(sc2RootPath, "Maps");
            var validatedMapPaths = launcherInfo.InstalledMaps
                .Where(m => !protectedMapFiles.Contains(m))
                .Select(m => PathSafety.CombineUnderRoot(mapsRoot, m))
                .ToList();

            string? validatedSubdirPath = !string.IsNullOrWhiteSpace(launcherInfo.MapsSubdir)
                ? PathSafety.CombineUnderRoot(mapsRoot, launcherInfo.MapsSubdir, allowEqual: true)
                : null;

            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            foreach (var mod in launcherInfo.InstalledMods)
                PathSafety.CombineUnderRoot(modsRoot, mod);

            ModReferenceManager.DeleteExclusiveManifestEntries(_manifestStore, sc2RootPath, ownerId);

            foreach (var fullPath in validatedMapPaths)
            {
                if (File.Exists(fullPath)) CampaignFileOps.DeleteFileSafe(fullPath);
                else if (Directory.Exists(fullPath)) CampaignFileOps.DeleteDirectorySafe(fullPath);
            }

            if (validatedSubdirPath != null && Directory.Exists(validatedSubdirPath))
                ModReferenceManager.PruneEmptyDirectories(validatedSubdirPath);

            var modsToKeep = ModReferenceManager.CollectModsToKeep(_manifestStore, currentActiveState, activeExtraMods, remainingList, ownerId);
            ModReferenceManager.DeleteUnusedMods(sc2RootPath, launcherInfo.InstalledMods, modsToKeep);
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
            EnsureGameNotRunning(allowWhenGameRunning: false);
            var ownerId = InstalledManifestOwnerIds.ForExtraMod(modInfo.Id);
            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            foreach (var mod in modInfo.InstalledMods)
                PathSafety.CombineUnderRoot(modsRoot, mod);

            ModReferenceManager.DeleteExclusiveManifestEntries(_manifestStore, sc2RootPath, ownerId);

            var modsToKeep = ModReferenceManager.CollectModsToKeep(_manifestStore, currentActiveState, remainingExtraMods, activeLauncherCampaigns, ownerId);
            ModReferenceManager.DeleteUnusedMods(sc2RootPath, modInfo.InstalledMods, modsToKeep);
            _manifestStore.RemoveOwner(ownerId);

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已卸载 Mod 补丁: {modInfo.Title}" });
        });
    }

    public static int ArchiveUnusedMods(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo> currentActiveState,
        IEnumerable<string>? protectedMods = null) =>
        ModReferenceManager.ArchiveUnusedMods(sc2RootPath, currentActiveState, protectedMods);

    public static Dictionary<CampaignType, ActiveCampaignInfo> DetectActiveCampaigns(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? savedState = null) =>
        DiskStateReconciler.DetectActiveCampaigns(sc2RootPath, savedState);

    public static bool ReconcileStateWithDisk(
        string sc2RootPath,
        List<ActiveExtraModInfo> extraMods,
        List<ActiveLauncherCampaignInfo> launcherCampaigns,
        InstalledManifestStore? manifestStore = null) =>
        DiskStateReconciler.ReconcileStateWithDisk(sc2RootPath, extraMods, launcherCampaigns, manifestStore);

    internal static string ClassifyIoExceptionMessage(IOException ex, string operation, string targetPath) =>
        CampaignFileOps.ClassifyIoExceptionMessage(ex, operation, targetPath);

    public static int CleanupOrphanStagingDirectories(string? sc2RootPath = null, TimeSpan? maxAge = null, string? tempRootOverride = null) =>
        CampaignDeploymentHelper.CleanupOrphanStagingDirectories(sc2RootPath, maxAge, tempRootOverride);

    private void EnsureGameNotRunning(bool allowWhenGameRunning)
    {
        if (!allowWhenGameRunning && _isGameRunningCheck())
            throw new InvalidOperationException("检测到《星际争霸 II》或地图编辑器正在运行，请先关闭后再操作。");
    }

    private static void EnsureNotExternalManaged(CampaignPackage package)
    {
        if (package.IsExternalManaged)
        {
            throw new InvalidOperationException(
                package.ExternalManagementNotice ??
                $"「{package.Title}」使用外置启动器或专用补丁协议，Koprulu 不予部署，请使用其配套启动器或按原说明手动处理。");
        }
    }
}
