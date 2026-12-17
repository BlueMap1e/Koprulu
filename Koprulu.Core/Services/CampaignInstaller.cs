using System.IO.Compression;
using Koprulu.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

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
        IEnumerable<string>? protectedMods = null)
    {
        if (package.Campaign == CampaignType.Unknown)
            throw new InvalidOperationException("无法确定该战役包的所属战役，请先在战役库中指定战役分类。");

        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            progress?.Report(new InstallProgress { Percentage = 5, Message = "正在校验游戏目录..." });
            EnsureGameDirectories(sc2RootPath);

            progress?.Report(new InstallProgress { Percentage = 15, Message = $"正在清理 {package.Campaign.ToDisplayName()} 旧战役文件..." });
            ClearCampaignFolder(package.Campaign, sc2RootPath, clearPrologue: package.HasLotvPrologue);

            List<string> installedMods = package.IsDirectory
                ? InstallFromDirectory(package, sc2RootPath, progress, ct)
                : InstallFromArchive(package, sc2RootPath, progress, ct);

            CleanupUnusedCampaignMods(package.Campaign, sc2RootPath, currentActiveState, installedMods, progress, protectedMods);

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
        CancellationToken ct = default)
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
                CleanConflictingModTarget(modsRoot, modName, isFolderMod: false);
                var destPath = Path.Combine(modsRoot, modName);
                progress?.Report(new InstallProgress { Percentage = 60, Message = $"正在部署 Mod: {modName}" });
                CopyFileOverwrite(modPackage.SourcePath, destPath);
                installedMods = [modName];
            }
            else if (modPackage.IsDirectory && modPackage.SourcePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                var modName = Path.GetFileName(modPackage.SourcePath);
                CleanConflictingModTarget(modsRoot, modName, isFolderMod: true);
                var files = Directory.EnumerateFiles(modPackage.SourcePath, "*", SearchOption.AllDirectories).ToList();
                int i = 0;
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    i++;
                    progress?.Report(new InstallProgress { Percentage = 20 + 75.0 * i / Math.Max(1, files.Count), Message = $"正在部署 Mod: {Path.GetFileName(file)}" });
                    var rel = Path.GetRelativePath(modPackage.SourcePath, file);
                    var destPath = Path.Combine(modsRoot, modName, rel);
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
                    : InstallFromArchive(modPackage, sc2RootPath, progress, ct, modsOnly: true);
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

    public async Task UninstallExtraModAsync(
        ActiveExtraModInfo modInfo,
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? currentActiveState = null,
        IEnumerable<ActiveExtraModInfo>? remainingExtraMods = null,
        IProgress<InstallProgress>? progress = null)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        await Task.Run(() =>
        {
            var modsToKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (currentActiveState != null)
            {
                foreach (var info in currentActiveState.Values)
                    foreach (var m in info.InstalledMods)
                        modsToKeep.Add(m);
            }
            if (remainingExtraMods != null)
            {
                foreach (var extra in remainingExtraMods)
                    foreach (var m in extra.InstalledMods)
                        modsToKeep.Add(m);
            }

            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            foreach (var mod in modInfo.InstalledMods)
            {
                if (modsToKeep.Contains(mod)) continue;
                var modPath = Path.Combine(modsRoot, mod);
                if (File.Exists(modPath)) DeleteFileSafe(modPath);
                else if (Directory.Exists(modPath)) DeleteDirectorySafe(modPath);
            }

            progress?.Report(new InstallProgress { Percentage = 100, Message = $"已卸载 Mod 补丁: {modInfo.Title}" });
        });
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
        foreach (var oldMod in previousInfo.InstalledMods)
        {
            if (modsToKeep.Contains(oldMod)) continue;

            var modPath = Path.Combine(modsRoot, oldMod);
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

    private static List<string> InstallFromArchive(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false)
    {
        return package.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? InstallFromZip(package, sc2RootPath, progress, ct, modsOnly)
            : InstallFromSharpCompressArchive(package, sc2RootPath, progress, ct, modsOnly);
    }

    private static List<string> InstallFromZip(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false)
    {
        using var stream = new FileStream(package.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        var fileEntries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (fileEntries.Count == 0) return [];

        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var campaignRoot = modsOnly ? string.Empty : Path.Combine(sc2RootPath, package.Campaign.GetCampaignRelativeFolder());
        var mapsCampaignBase = Path.Combine(sc2RootPath, @"Maps\Campaign");
        var prologueRoot = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");

        string? ccmPrefix = !modsOnly && package.Format == PackageFormat.Ccm
            ? GetCcmPrefix(fileEntries.Select(e => e.FullName.Replace('\\', '/')))
            : null;

        var replacedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int processed = 0;
        foreach (var entry in fileEntries)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            double pct = 20 + (75.0 * processed / fileEntries.Count);
            progress?.Report(new InstallProgress { Percentage = pct, Message = $"正在部署: {entry.Name}" });

            var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
            var destPath = ResolveArchiveEntryDestPath(
                package, normalized, ccmPrefix, modsRoot, campaignRoot, mapsCampaignBase, prologueRoot, replacedMods, modsOnly);

            if (destPath == null) continue;

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            ExtractEntryOverwrite(entry, destPath);
        }

        return [.. replacedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)];
    }

    private static List<string> InstallFromSharpCompressArchive(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false)
    {
        using var stream = new FileStream(package.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = ArchiveFactory.OpenArchive(stream);

        var fileEntries = archive.Entries
            .Where(e => !e.IsDirectory && !string.IsNullOrEmpty(e.Key))
            .ToList();
        if (fileEntries.Count == 0) return [];

        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var campaignRoot = modsOnly ? string.Empty : Path.Combine(sc2RootPath, package.Campaign.GetCampaignRelativeFolder());
        var mapsCampaignBase = Path.Combine(sc2RootPath, @"Maps\Campaign");
        var prologueRoot = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");

        string? ccmPrefix = !modsOnly && package.Format == PackageFormat.Ccm
            ? GetCcmPrefix(fileEntries.Select(e => e.Key!.Replace('\\', '/').TrimStart('/')))
            : null;

        var replacedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int processed = 0;
        using var reader = archive.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.Entry.IsDirectory || string.IsNullOrEmpty(reader.Entry.Key))
                continue;

            processed++;
            var normalized = reader.Entry.Key.Replace('\\', '/').TrimStart('/');
            double pct = 20 + (75.0 * Math.Min(processed, fileEntries.Count) / fileEntries.Count);
            progress?.Report(new InstallProgress { Percentage = pct, Message = $"正在部署: {Path.GetFileName(normalized)}" });

            var destPath = ResolveArchiveEntryDestPath(
                package, normalized, ccmPrefix, modsRoot, campaignRoot, mapsCampaignBase, prologueRoot, replacedMods, modsOnly);

            if (destPath == null) continue;

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            ExtractSharpCompressEntryOverwrite(reader, destPath);
        }

        return [.. replacedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)];
    }

    private static string? GetCcmPrefix(IEnumerable<string> normalizedPaths)
    {
        var metaPath = normalizedPaths.FirstOrDefault(p =>
            Path.GetFileName(p).Equals("metadata.txt", StringComparison.OrdinalIgnoreCase));
        if (metaPath == null)
            return null;

        var idx = metaPath.LastIndexOf('/');
        return idx >= 0 ? metaPath[..(idx + 1)] : string.Empty;
    }

    private static string? ResolveArchiveEntryDestPath(
        CampaignPackage package,
        string normalized,
        string? ccmPrefix,
        string modsRoot,
        string campaignRoot,
        string mapsCampaignBase,
        string prologueRoot,
        HashSet<string> replacedMods,
        bool modsOnly = false)
    {
        if (modsOnly)
        {
            if (TryStripPrefix(normalized, "Mods/", out var modOnlyRel))
            {
                var topName = modOnlyRel.Split('/', 2)[0];
                if (replacedMods.Add(topName))
                    CleanConflictingModTarget(modsRoot, topName, isFolderMod: modOnlyRel.Contains('/'));
                return Path.Combine(modsRoot, modOnlyRel.Replace('/', Path.DirectorySeparatorChar));
            }
            if (TryExtractSc2ModRelative(normalized, out var modOnlyRelPath, out var modOnlyTopName))
            {
                if (replacedMods.Add(modOnlyTopName))
                    CleanConflictingModTarget(modsRoot, modOnlyTopName, isFolderMod: modOnlyRelPath.Contains('/'));
                return Path.Combine(modsRoot, modOnlyRelPath.Replace('/', Path.DirectorySeparatorChar));
            }
            return null;
        }

        if (package.Format == PackageFormat.Ccm)
        {
            var rel = (!string.IsNullOrEmpty(ccmPrefix) && normalized.StartsWith(ccmPrefix, StringComparison.OrdinalIgnoreCase))
                ? normalized[ccmPrefix.Length..]
                : normalized;

            if (TryExtractSc2ModRelative(rel, out var modRelPath, out var modTopName))
            {
                if (replacedMods.Add(modTopName))
                {
                    CleanConflictingModTarget(modsRoot, modTopName, isFolderMod: modRelPath.Contains('/'));
                }
                return Path.Combine(modsRoot, modRelPath.Replace('/', Path.DirectorySeparatorChar));
            }
            if (TryStripPrefix(rel, "lotvprologue/", out var prologueRel))
            {
                return Path.Combine(prologueRoot, prologueRel.Replace('/', Path.DirectorySeparatorChar));
            }
            return Path.Combine(campaignRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        // Standard non-CCM package
        if (TryStripPrefix(normalized, "Mods/", out var modRel))
        {
            var topName = modRel.Split('/', 2)[0];
            if (replacedMods.Add(topName))
            {
                CleanConflictingModTarget(modsRoot, topName, isFolderMod: modRel.Contains('/'));
            }
            return Path.Combine(modsRoot, modRel.Replace('/', Path.DirectorySeparatorChar));
        }
        if (TryStripPrefix(normalized, "Maps/campaign/", out var campRel))
        {
            return Path.Combine(mapsCampaignBase, campRel.Replace('/', Path.DirectorySeparatorChar));
        }
        if (TryExtractSc2ModRelative(normalized, out var stdModRelPath, out var stdModTopName))
        {
            if (replacedMods.Add(stdModTopName))
            {
                CleanConflictingModTarget(modsRoot, stdModTopName, isFolderMod: stdModRelPath.Contains('/'));
            }
            return Path.Combine(modsRoot, stdModRelPath.Replace('/', Path.DirectorySeparatorChar));
        }
        if (normalized.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(campaignRoot, Path.GetFileName(normalized));
        }

        return null;
    }

    private static List<string> InstallFromDirectory(
        CampaignPackage package,
        string sc2RootPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        bool modsOnly = false)
    {
        var sourceDir = package.SourcePath;
        var allFiles = Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories).ToList();
        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var campaignRoot = modsOnly ? string.Empty : Path.Combine(sc2RootPath, package.Campaign.GetCampaignRelativeFolder());
        var mapsCampaignBase = Path.Combine(sc2RootPath, @"Maps\Campaign");
        var replacedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int processed = 0;
        foreach (var file in allFiles)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            double pct = 20 + (75.0 * processed / Math.Max(1, allFiles.Count));
            progress?.Report(new InstallProgress { Percentage = pct, Message = $"正在复制: {Path.GetFileName(file)}" });

            var rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
            string? destPath = null;

            if (TryStripPrefix(rel, "Mods/", out var modRel))
            {
                var topName = modRel.Split('/', 2)[0];
                if (replacedMods.Add(topName))
                    CleanConflictingModTarget(modsRoot, topName, isFolderMod: modRel.Contains('/'));
                destPath = Path.Combine(modsRoot, modRel.Replace('/', Path.DirectorySeparatorChar));
            }
            else if (TryExtractSc2ModRelative(rel, out var modRelPath, out var modTopName))
            {
                if (replacedMods.Add(modTopName))
                    CleanConflictingModTarget(modsRoot, modTopName, isFolderMod: modRelPath.Contains('/'));
                destPath = Path.Combine(modsRoot, modRelPath.Replace('/', Path.DirectorySeparatorChar));
            }
            else if (!modsOnly && TryStripPrefix(rel, "Maps/campaign/", out var campRel))
            {
                destPath = Path.Combine(mapsCampaignBase, campRel.Replace('/', Path.DirectorySeparatorChar));
            }
            else if (!modsOnly)
            {
                destPath = Path.Combine(campaignRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            }

            if (destPath == null) continue;

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            CopyFileOverwrite(file, destPath);
        }

        return [.. replacedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)];
    }

    private static bool TryExtractSc2ModRelative(string normalizedPath, out string modRelativePath, out string modTopName)
    {
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                modTopName = segments[i];
                modRelativePath = string.Join('/', segments.Skip(i));
                return true;
            }
        }

        modRelativePath = string.Empty;
        modTopName = string.Empty;
        return false;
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

    private static void CleanConflictingModTarget(string modsRoot, string modTopName, bool isFolderMod)
    {
        var targetPath = Path.Combine(modsRoot, modTopName);
        if (isFolderMod && File.Exists(targetPath))
        {
            DeleteFileSafe(targetPath);
        }
        else if (!isFolderMod && Directory.Exists(targetPath))
        {
            DeleteDirectorySafe(targetPath);
        }
    }

    private static void CopyFileOverwrite(string sourcePath, string destPath)
    {
        try
        {
            if (File.Exists(destPath))
            {
                File.SetAttributes(destPath, FileAttributes.Normal);
            }
            File.Copy(sourcePath, destPath, overwrite: true);
        }
        catch (IOException ex)
        {
            throw new IOException($"无法写入文件 {Path.GetFileName(destPath)}，请确认《星际争霸 II》已完全关闭。", ex);
        }
    }

    private static void ExtractEntryOverwrite(ZipArchiveEntry entry, string destPath)
    {
        try
        {
            if (File.Exists(destPath))
            {
                File.SetAttributes(destPath, FileAttributes.Normal);
            }
            entry.ExtractToFile(destPath, overwrite: true);
        }
        catch (IOException ex)
        {
            throw new IOException($"无法写入文件 {Path.GetFileName(destPath)}，请确认《星际争霸 II》已完全关闭。", ex);
        }
    }

    private static void ExtractSharpCompressEntryOverwrite(IReader reader, string destPath)
    {
        try
        {
            if (File.Exists(destPath))
            {
                File.SetAttributes(destPath, FileAttributes.Normal);
            }
            reader.WriteEntryToFile(destPath, new ExtractionOptions { Overwrite = true });
        }
        catch (IOException ex)
        {
            throw new IOException($"无法写入文件 {Path.GetFileName(destPath)}，请确认《星际争霸 II》已完全关闭。", ex);
        }
    }

    private static void DeleteFileSafe(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (IOException ex)
        {
            throw new IOException($"无法删除文件 {Path.GetFileName(path)}，请确认《星际争霸 II》已完全关闭。", ex);
        }
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(path, recursive: true);
        }
        catch (IOException ex)
        {
            throw new IOException($"无法清理目录 {Path.GetFileName(path)}，请确认《星际争霸 II》已完全关闭。", ex);
        }
    }
}
