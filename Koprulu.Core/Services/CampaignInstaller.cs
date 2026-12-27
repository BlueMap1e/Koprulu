using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed class CampaignInstaller
{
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

            if (!preserveExistingMaps)
            {
                progress?.Report(new InstallProgress { Percentage = 15, Message = $"正在清理 {package.Campaign.ToDisplayName()} 旧战役文件..." });
                ClearCampaignFolder(package.Campaign, sc2RootPath, clearPrologue: package.HasLotvPrologue);
            }
            else
            {
                progress?.Report(new InstallProgress { Percentage = 15, Message = $"正在准备向 {package.Campaign.ToDisplayName()} 增量覆盖..." });
            }

            List<string> installedMods = package.IsDirectory
                ? InstallFromDirectory(package, sc2RootPath, progress, ct)
                : InstallFromArchive(package, sc2RootPath, progress, ct, archivePassword: archivePassword);

            if (!preserveExistingMaps)
            {
                CleanupUnusedCampaignMods(package.Campaign, sc2RootPath, currentActiveState, installedMods, progress, protectedMods);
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
            ClearCampaignFolder(campaign, sc2RootPath, clearPrologue: campaign == CampaignType.LotV);

            CleanupUnusedCampaignMods(campaign, sc2RootPath, currentActiveState, [], progress, protectedMods);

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

            if (!modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                var modName = Path.GetFileName(modPackage.SourcePath);
                CleanConflictingPayloadTarget(modsRoot, modName, isFolderPayload: false);
                var destPath = Path.Combine(modsRoot, modName);
                progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署 Mod: {modName}" });
                CopyFileOverwrite(modPackage.SourcePath, destPath);
                installedMods = [modName];
            }
            else if (modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                var modName = Path.GetFileName(modPackage.SourcePath);
                CleanConflictingPayloadTarget(modsRoot, modName, isFolderPayload: true);
                var files = PathSafety.EnumerateFilesSkippingReparsePoints(modPackage.SourcePath, ct);
                int i = 0;
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    i++;
                    progress?.Report(new InstallProgress { Percentage = 20 + 75.0 * i / Math.Max(1, files.Count), Message = $"正在部署 Mod: {Path.GetFileName(file)}" });
                    var rel = Path.GetRelativePath(modPackage.SourcePath, file);
                    var destPath = PathSafety.CombineUnderRoot(modsRoot, Path.Combine(modName, rel));
                    var destDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                    CopyFileOverwrite(file, destPath);
                }
                installedMods = [modName];
            }
            else
            {
                installedMods = modPackage.IsDirectory
                    ? InstallFromDirectory(modPackage, sc2RootPath, progress, ct, modsOnly: true)
                    : InstallFromArchive(modPackage, sc2RootPath, progress, ct, modsOnly: true, archivePassword: archivePassword);
            }

            if (installedMods.Count == 0)
                throw new InvalidOperationException("该补丁包中未找到可部署的 .SC2Mod 文件。");

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已安装 Mod 补丁: {modPackage.Title}" });
            return new ActiveExtraModInfo
            {
                Id = modPackage.Id,
                Title = modPackage.Title,
                SourcePath = modPackage.SourcePath,
                ActivatedAt = DateTime.Now,
                InstalledMods = installedMods
            };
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

            DeployResult deployResult;
            if (!package.IsDirectory && package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            {
                deployResult = DeployStandaloneMapFile(package, sc2RootPath, progress);
            }
            else if (package.IsDirectory && package.SourcePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            {
                deployResult = DeployStandaloneMapDirectory(package, sc2RootPath, progress, ct);
            }
            else
            {
                deployResult = package.IsDirectory
                    ? DeployDirectoryWithResult(package, sc2RootPath, progress, ct, modsOnly: false)
                    : DeployArchiveWithResult(package, sc2RootPath, progress, ct, modsOnly: false, archivePassword: archivePassword);
            }

            if (deployResult.InstalledMaps.Count == 0)
                throw new InvalidOperationException("该 Switcher 战役包中未找到可部署的 Maps 子目录地图。");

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

            foreach (var fullPath in validatedMapPaths)
            {
                if (File.Exists(fullPath)) DeleteFileSafe(fullPath);
                else if (Directory.Exists(fullPath)) DeleteDirectorySafe(fullPath);
            }

            if (validatedSubdirPath != null && Directory.Exists(validatedSubdirPath))
            {
                PruneEmptyDirectories(validatedSubdirPath);
            }

            var modsToKeep = CollectModsToKeep(currentActiveState, activeExtraMods, remainingList);
            DeleteUnusedMods(sc2RootPath, launcherInfo.InstalledMods, modsToKeep);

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
            var modsToKeep = CollectModsToKeep(currentActiveState, remainingExtraMods, activeLauncherCampaigns);
            DeleteUnusedMods(sc2RootPath, modInfo.InstalledMods, modsToKeep);

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已卸载 Mod 补丁: {modInfo.Title}" });
        });
    }

    private static HashSet<string> CollectModsToKeep(
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IEnumerable<ActiveExtraModInfo>? extraMods,
        IEnumerable<ActiveLauncherCampaignInfo>? launcherCampaigns)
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
        return modsToKeep;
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

    private static void CleanupUnusedCampaignMods(
        CampaignType targetCampaign,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState,
        IReadOnlyCollection<string> newlyInstalledMods,
        IProgress<InstallProgress>? progress,
        IEnumerable<string>? protectedMods = null)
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

        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var pathsToDelete = new List<(string ModName, string ModPath)>();
        foreach (var oldMod in previousInfo.InstalledMods)
        {
            if (modsToKeep.Contains(oldMod)) continue;
            pathsToDelete.Add((oldMod, PathSafety.CombineUnderRoot(modsRoot, oldMod)));
        }

        foreach (var (oldMod, modPath) in pathsToDelete)
        {
            if (File.Exists(modPath))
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
                if (savedState != null && savedState.TryGetValue(campaign, out var saved) && !string.IsNullOrEmpty(saved.SourcePath))
                {
                    info.SourcePath = saved.SourcePath;
                    info.ActivatedAt = saved.ActivatedAt;
                    info.InstalledMods = saved.InstalledMods;
                }
                result[campaign] = info;
                continue;
            }

            bool hasMaps = Directory.Exists(folder) && HasCampaignMaps(campaign, folder);
            if (hasMaps)
            {
                if (savedState != null && savedState.TryGetValue(campaign, out var saved) && saved.IsCustom)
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

    private static bool HasCampaignMaps(CampaignType campaign, string folder)
    {
        if (campaign == CampaignType.WoL)
        {
            return Directory.EnumerateFiles(folder, "*.SC2Map", SearchOption.TopDirectoryOnly).Any();
        }

        return Directory.EnumerateFiles(folder, "*.SC2Map", SearchOption.AllDirectories).Any();
    }

    private static ActiveCampaignInfo ReadMetadataAsActive(CampaignType campaign, string metadataPath)
    {
        var info = new ActiveCampaignInfo
        {
            Campaign = campaign,
            Title = "自定义战役",
            Author = "未知",
            Version = "-",
            FormatBadge = "CCM"
        };

        foreach (var line in File.ReadLines(metadataPath))
        {
            var parts = line.Split('=', 2);
            if (parts.Length != 2) continue;
            var key = parts[0].Trim().ToLowerInvariant();
            var val = parts[1].Trim();
            if (key == "title" && !string.IsNullOrEmpty(val)) info.Title = val;
            else if (key == "author" && !string.IsNullOrEmpty(val)) info.Author = val;
            else if (key == "version" && !string.IsNullOrEmpty(val)) info.Version = val;
        }

        return info;
    }

    private static void ClearCampaignFolder(CampaignType campaign, string sc2RootPath, bool clearPrologue)
    {
        var targetDir = Path.Combine(sc2RootPath, campaign.GetCampaignRelativeFolder());
        if (!Directory.Exists(targetDir)) return;

        if (campaign == CampaignType.WoL)
        {
            foreach (var file in Directory.EnumerateFiles(targetDir))
            {
                DeleteFileSafe(file);
            }

            foreach (var subDir in Directory.EnumerateDirectories(targetDir))
            {
                var name = Path.GetFileName(subDir);
                if (!ProtectedCampaignSubdirs.Contains(name))
                {
                    DeleteDirectorySafe(subDir);
                }
            }
        }
        else
        {
            foreach (var file in Directory.EnumerateFiles(targetDir))
            {
                DeleteFileSafe(file);
            }

            foreach (var subDir in Directory.EnumerateDirectories(targetDir))
            {
                if (campaign == CampaignType.HotS && Path.GetFileName(subDir).Equals("evolution", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var evoFile in Directory.EnumerateFiles(subDir))
                    {
                        DeleteFileSafe(evoFile);
                    }
                }
                else
                {
                    DeleteDirectorySafe(subDir);
                }
            }

            if (campaign == CampaignType.LotV && clearPrologue)
            {
                var prologueDir = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");
                if (Directory.Exists(prologueDir))
                {
                    foreach (var file in Directory.EnumerateFiles(prologueDir))
                    {
                        DeleteFileSafe(file);
                    }
                }
            }
        }
    }

    private sealed record DeployResult(List<string> InstalledMods, List<string> InstalledMaps);

    private static DeployResult DeployStandaloneMapFile(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress)
    {
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        var installedMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapRel = package.LauncherMapRelativePath!.Replace('\\', '/');
        var destPath = ResolveLauncherMapDestPath(mapsRoot, mapRel, installedMaps);
        var destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署独立地图: {Path.GetFileName(package.SourcePath)}" });
        CopyFileOverwrite(package.SourcePath, destPath);
        return new DeployResult([], [.. installedMaps]);
    }

    private static DeployResult DeployStandaloneMapDirectory(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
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

            var destPath = ResolveLauncherMapDestPath(mapsRoot, fullRel, installedMaps);
            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            CopyFileOverwrite(file, destPath);
        }

        return new DeployResult([], [.. installedMaps]);
    }

    private static List<string> InstallFromArchive(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false,
        string? archivePassword = null)
        => DeployArchiveWithResult(package, sc2RootPath, progress, ct, modsOnly, archivePassword).InstalledMods;

    private static DeployResult DeployArchiveWithResult(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false,
        string? archivePassword = null)
    {
        var stagingDir = CreateArchiveStagingDirectory(sc2RootPath);
        try
        {
            progress?.Report(new InstallProgress { Percentage = 18, Message = "正在使用 7-Zip 解压归档..." });
            var extractProgress = progress == null
                ? null
                : new Progress<int>(pct => progress.Report(new InstallProgress
                {
                    Percentage = 18 + 0.47 * pct,
                    Message = $"正在解压归档 ({pct}%)..."
                }));
            SevenZipClient.ExtractAll(package.SourcePath, stagingDir, ct, extractProgress, archivePassword);
            return DeployFromSourceDirectory(stagingDir, package, sc2RootPath, progress, ct, modsOnly, startPct: 65, moveFromStaging: true);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { DeleteDirectorySafe(stagingDir); } catch { /* best-effort temp cleanup */ }
            }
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

    private static List<string> InstallFromDirectory(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false)
        => DeployDirectoryWithResult(package, sc2RootPath, progress, ct, modsOnly).InstalledMods;

    private static DeployResult DeployDirectoryWithResult(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false)
    {
        return DeployFromSourceDirectory(package.SourcePath, package, sc2RootPath, progress, ct, modsOnly, startPct: 20, moveFromStaging: false);
    }

    private static DeployResult DeployFromSourceDirectory(
        string sourceDir,
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly,
        double startPct,
        bool moveFromStaging = false)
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
                package, useCcmLayout, normalized, ccmPrefix, modsRoot, mapsRoot, campaignRoot, mapsCampaignBase, prologueRoot, replacedMods, installedMaps, modsOnly);

            if (destPath == null) continue;

            destPath = PathSafety.EnsureUnderRoot(sc2RootPath, destPath);
            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            if (moveFromStaging)
                MoveFileOverwrite(file, destPath);
            else
                CopyFileOverwrite(file, destPath);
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
        bool modsOnly)
    {
        if (modsOnly)
        {
            if (TryStripPrefix(normalized, "Mods/", out var modOnlyRel))
                return ResolveModDestPath(modsRoot, modOnlyRel, replacedMods);

            if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var modOnlyPayloadRel, out _))
                return ResolveModDestPath(modsRoot, modOnlyPayloadRel, replacedMods);

            return null;
        }

        if (package.IsLauncherCampaign)
        {
            if (TryStripPrefix(normalized, "Mods/", out var launcherModRel))
                return ResolveModDestPath(modsRoot, launcherModRel, replacedMods);

            if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var launcherModPayloadRel, out _))
                return ResolveModDestPath(modsRoot, launcherModPayloadRel, replacedMods);

            if (TryStripPrefix(normalized, "Maps/", out var mapsRel) &&
                !mapsRel.StartsWith("campaign/", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveLauncherMapDestPath(mapsRoot, mapsRel, installedMaps);
            }

            if (!string.IsNullOrWhiteSpace(package.MapsSubdir) &&
                PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var looseMapRel, out _))
            {
                var rel = $"{package.MapsSubdir.Replace('\\', '/').TrimEnd('/')}/{looseMapRel}";
                return ResolveLauncherMapDestPath(mapsRoot, rel, installedMaps);
            }

            return null;
        }

        if (useCcmLayout)
        {
            var rel = (!string.IsNullOrEmpty(ccmPrefix) && normalized.StartsWith(ccmPrefix, StringComparison.OrdinalIgnoreCase))
                ? normalized[ccmPrefix.Length..]
                : normalized;

            if (TryStripPrefix(rel, "Mods/", out var ccmModRel))
                return ResolveModDestPath(modsRoot, ccmModRel, replacedMods);

            if (PayloadPathHelper.TryExtractPayloadSegment(rel, ".SC2Mod", out _, out var modPayloadRel, out _))
                return ResolveModDestPath(modsRoot, modPayloadRel, replacedMods);

            if (TryStripPrefix(rel, "lotvprologue/", out var prologueRel))
                return PathSafety.CombineUnderRoot(prologueRoot, prologueRel);

            return PathSafety.CombineUnderRoot(campaignRoot, rel);
        }

        // Standard non-CCM package
        if (TryStripPrefix(normalized, "Mods/", out var modRel))
            return ResolveModDestPath(modsRoot, modRel, replacedMods);

        if (TryStripPrefix(normalized, "Maps/campaign/", out var campRel))
            return PathSafety.CombineUnderRoot(mapsCampaignBase, campRel);

        if (package.Campaign == CampaignType.HotS && TryStripPrefix(normalized, "evolution/", out var evoRel))
            return PathSafety.CombineUnderRoot(Path.Combine(campaignRoot, "evolution"), evoRel);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var stdModPayloadRel, out _))
            return ResolveModDestPath(modsRoot, stdModPayloadRel, replacedMods);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var mapRelFromPayload, out _))
            return PathSafety.CombineUnderRoot(campaignRoot, mapRelFromPayload);

        return null;
    }

    private static string ResolveModDestPath(string modsRoot, string modRelativeToModsRoot, HashSet<string> replacedMods)
    {
        var fullModDest = PathSafety.CombineUnderRoot(modsRoot, modRelativeToModsRoot);
        var modTargetRel = PayloadPathHelper.TryExtractPayloadSegment(modRelativeToModsRoot, ".SC2Mod", out var root, out _, out _)
            ? root
            : modRelativeToModsRoot.Split('/', 2)[0];

        var trackedKey = modTargetRel.Replace('/', Path.DirectorySeparatorChar);
        if (replacedMods.Add(trackedKey))
        {
            bool isFolderMod = modRelativeToModsRoot.Length > modTargetRel.Length;
            CleanConflictingPayloadTarget(modsRoot, trackedKey, isFolderMod);
        }

        return fullModDest;
    }

    private static string ResolveLauncherMapDestPath(string mapsRoot, string mapRelativeToMapsRoot, HashSet<string> installedMaps)
    {
        var fullMapDest = PathSafety.CombineUnderRoot(mapsRoot, mapRelativeToMapsRoot);
        if (PayloadPathHelper.TryExtractPayloadSegment(mapRelativeToMapsRoot, ".SC2Map", out var mapRoot, out _, out _))
        {
            var trackedKey = mapRoot.Replace('/', Path.DirectorySeparatorChar);
            if (installedMaps.Add(trackedKey))
            {
                bool isFolderMap = mapRelativeToMapsRoot.Length > mapRoot.Length;
                CleanConflictingPayloadTarget(mapsRoot, trackedKey, isFolderMap);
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

    private static void CleanConflictingPayloadTarget(string baseRoot, string targetRelPath, bool isFolderPayload)
    {
        var targetPath = PathSafety.CombineUnderRoot(baseRoot, targetRelPath);
        if (isFolderPayload && File.Exists(targetPath))
        {
            DeleteFileSafe(targetPath);
        }
        else if (!isFolderPayload && Directory.Exists(targetPath))
        {
            DeleteDirectorySafe(targetPath);
        }
    }

    private static void MoveFileOverwrite(string sourcePath, string destPath) =>
        ExecuteIoWithLockHint(() =>
        {
            if (File.Exists(destPath))
                File.SetAttributes(destPath, FileAttributes.Normal);
            File.Move(sourcePath, destPath, overwrite: true);
        }, "写入文件", destPath);

    private static void CopyFileOverwrite(string sourcePath, string destPath) =>
        ExecuteIoWithLockHint(() =>
        {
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
