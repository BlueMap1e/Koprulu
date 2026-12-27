using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static class CampaignInstallExecutors
{
    public static ActiveCampaignInfo ExecuteCampaignSlotTransaction(
        InstalledManifestStore manifestStore,
        string sourceDir,
        CampaignPackage effectivePackage,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        IEnumerable<string>? protectedMods,
        bool preserveExistingMaps,
        bool moveFromStaging)
    {
        var ownerId = InstalledManifestOwnerIds.ForSlot(effectivePackage.Campaign);
        using var tx = new FileTransactionEngine(
            FileTransactionEngine.CreateBackupRoot(sc2RootPath),
            targetRoot: sc2RootPath,
            manifestStore: manifestStore,
            ownerId: ownerId,
            ownerTitle: effectivePackage.Title,
            ownerSourcePath: effectivePackage.SourcePath,
            mergeWithExistingManifest: preserveExistingMaps);
        try
        {
            if (!preserveExistingMaps)
            {
                progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在备份并清理 {effectivePackage.Campaign.ToDisplayName()} 旧战役文件..." });
                CampaignDeploymentHelper.ClearOrBackupCampaignFolder(effectivePackage.Campaign, sc2RootPath, clearPrologue: effectivePackage.Campaign == CampaignType.LotV, tx);
            }
            else
            {
                progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在准备向 {effectivePackage.Campaign.ToDisplayName()} 增量覆盖..." });
            }

            ActiveCampaignInfo? previousInfo = null;
            bool hasPreviousCustom = preserveExistingMaps
                                     && currentActiveState != null
                                     && currentActiveState.TryGetValue(effectivePackage.Campaign, out previousInfo)
                                     && previousInfo.IsCustom;
            bool preserveExistingMetadata = preserveExistingMaps
                                            && (hasPreviousCustom || File.Exists(Path.Combine(sc2RootPath, effectivePackage.Campaign.GetCampaignRelativeFolder(), "metadata.txt")));

            var deployResult = CampaignDeploymentHelper.DeployFromSourceDirectory(
                sourceDir, effectivePackage, sc2RootPath, progress, ct, modsOnly: false,
                startPct: moveFromStaging ? 68 : 20, moveFromStaging: moveFromStaging, tx: tx,
                preserveExistingMaps: preserveExistingMetadata);

            var installedMods = deployResult.InstalledMods;

            if (!preserveExistingMaps)
            {
                ModReferenceManager.CleanupUnusedCampaignMods(
                    manifestStore, effectivePackage.Campaign, sc2RootPath, currentActiveState, installedMods, progress, protectedMods, tx, ownerId);
            }
            else if (previousInfo != null && previousInfo.InstalledMods.Count > 0)
            {
                installedMods = previousInfo.InstalledMods
                    .Concat(installedMods)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            tx.Commit();
            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已激活: {effectivePackage.Title}" });

            if (hasPreviousCustom && previousInfo != null)
            {
                var patches = previousInfo.AppliedPatches.ToList();
                if (!patches.Contains(effectivePackage.Title, StringComparer.OrdinalIgnoreCase))
                    patches.Add(effectivePackage.Title);

                return new ActiveCampaignInfo
                {
                    Campaign = effectivePackage.Campaign,
                    Title = previousInfo.Title,
                    Author = previousInfo.Author,
                    Version = previousInfo.Version,
                    FormatBadge = previousInfo.FormatBadge,
                    SourcePath = previousInfo.SourcePath,
                    ActivatedAt = previousInfo.ActivatedAt,
                    InstalledMods = installedMods,
                    AppliedPatches = patches,
                    ConflictWarnings = deployResult.ConflictWarnings
                };
            }

            return new ActiveCampaignInfo
            {
                Campaign = effectivePackage.Campaign,
                Title = effectivePackage.Title,
                Author = effectivePackage.Author,
                Version = effectivePackage.Version,
                FormatBadge = effectivePackage.FormatBadge,
                SourcePath = effectivePackage.SourcePath,
                ActivatedAt = DateTime.Now,
                InstalledMods = installedMods,
                ConflictWarnings = deployResult.ConflictWarnings
            };
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public static ActiveExtraModInfo ExecuteExtraModTransaction(
        InstalledManifestStore manifestStore,
        string sourceDir,
        CampaignPackage modPackage,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool moveFromStaging)
    {
        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var ownerId = InstalledManifestOwnerIds.ForExtraMod(modPackage.Id);
        List<string> installedMods;
        List<string> conflictWarnings = [];

        using var tx = new FileTransactionEngine(
            FileTransactionEngine.CreateBackupRoot(sc2RootPath),
            targetRoot: sc2RootPath,
            manifestStore: manifestStore,
            ownerId: ownerId,
            ownerTitle: modPackage.Title,
            ownerSourcePath: modPackage.SourcePath);
        try
        {
            if (!modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                var modName = Path.GetFileName(modPackage.SourcePath);
                CampaignPathMapper.CleanConflictingPayloadTarget(modsRoot, modName, isFolderPayload: false, tx);
                var destPath = PathSafety.CombineUnderRoot(modsRoot, modName);
                ModReferenceManager.DetectModFileConflict(modPackage.SourcePath, destPath, modName, conflictWarnings);
                progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署 Mod: {modName}" });
                CampaignFileOps.CopyFileOverwrite(modPackage.SourcePath, destPath, tx);
                installedMods = [modName];
            }
            else if (modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                var modName = Path.GetFileName(modPackage.SourcePath);
                var files = PathSafety.EnumerateFilesSkippingReparsePoints(modPackage.SourcePath, ct);
                if (files.Count > 0)
                {
                    CampaignPathMapper.CleanConflictingPayloadTarget(modsRoot, modName, isFolderPayload: true, tx);
                    for (int i = 0; i < files.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var file = files[i];
                        progress?.Report(new InstallProgress { Percentage = 20 + 75.0 * (i + 1) / files.Count, Message = $"正在部署 Mod: {Path.GetFileName(file)}" });
                        var rel = Path.GetRelativePath(modPackage.SourcePath, file);
                        var destPath = PathSafety.CombineUnderRoot(modsRoot, Path.Combine(modName, rel));
                        CampaignFileOps.CopyFileOverwrite(file, destPath, tx);
                    }
                    installedMods = [modName];
                }
                else
                {
                    installedMods = [];
                }
            }
            else
            {
                var deploy = CampaignDeploymentHelper.DeployFromSourceDirectory(
                    sourceDir, modPackage, sc2RootPath, progress, ct, modsOnly: true,
                    startPct: moveFromStaging ? 65 : 20, moveFromStaging: moveFromStaging, tx: tx);
                installedMods = deploy.InstalledMods;
                conflictWarnings = deploy.ConflictWarnings;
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
                InstalledMods = installedMods,
                ConflictWarnings = conflictWarnings
            };
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public static ActiveLauncherCampaignInfo ExecuteLauncherTransaction(
        InstalledManifestStore manifestStore,
        string sourceDir,
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool moveFromStaging)
    {
        var ownerId = InstalledManifestOwnerIds.ForLauncherCampaign(package.Id);
        using var tx = new FileTransactionEngine(
            FileTransactionEngine.CreateBackupRoot(sc2RootPath),
            targetRoot: sc2RootPath,
            manifestStore: manifestStore,
            ownerId: ownerId,
            ownerTitle: package.Title,
            ownerSourcePath: package.SourcePath);
        try
        {
            DeployResult deployResult;
            if (!package.IsDirectory && package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
                deployResult = CampaignDeploymentHelper.DeployStandaloneMapFile(package, sc2RootPath, progress, tx);
            else if (package.IsDirectory && package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
                deployResult = CampaignDeploymentHelper.DeployStandaloneMapDirectory(package, sc2RootPath, progress, ct, tx);
            else
                deployResult = CampaignDeploymentHelper.DeployFromSourceDirectory(
                    sourceDir, package, sc2RootPath, progress, ct, modsOnly: false,
                    startPct: moveFromStaging ? 65 : 20, moveFromStaging: moveFromStaging, tx: tx);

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
                LauncherMapRelativePath = (package.LauncherMapRelativePath ?? deployResult.InstalledMaps[0]).Replace('/', Path.DirectorySeparatorChar),
                ActivatedAt = DateTime.Now,
                AvailableMaps = package.SwitcherMapCandidates.Select(m => m.Replace('/', Path.DirectorySeparatorChar)).ToList(),
                InstalledMaps = deployResult.InstalledMaps,
                InstalledMods = deployResult.InstalledMods,
                ConflictWarnings = deployResult.ConflictWarnings
            };
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }
}
