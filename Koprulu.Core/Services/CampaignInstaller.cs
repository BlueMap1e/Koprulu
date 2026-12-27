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

    private void EnsureGameNotRunning(bool allowWhenGameRunning)
    {
        if (!allowWhenGameRunning && _isGameRunningCheck())
        {
            throw new InvalidOperationException("检测到《星际争霸 II》或地图编辑器正在运行，请先关闭后再操作。");
        }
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
        bool preserveExistingMaps = false,
        bool allowWhenGameRunning = false)
    {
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
                    stagingDir = ExtractArchiveToStaging(package.SourcePath, sc2RootPath, progress, ct, archivePassword);
                    if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                        throw new InvalidOperationException("压缩包中未包含任何有效文件，已保留原有战役。");

                    if (package.IsMetadataEncrypted)
                    {
                        effectivePackage = BackfillEncryptedCcmMetadata(package, stagingDir);
                    }

                    if (effectivePackage.Campaign == CampaignType.Unknown)
                        throw new InvalidOperationException("无法确定该战役包的所属战役，请先在战役库中指定战役分类。");

                    sourceDir = stagingDir;
                    moveFromStaging = true;
                }

                var ownerId = InstalledManifestOwnerIds.ForSlot(effectivePackage.Campaign);
                using var tx = new FileTransactionEngine(
                    FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                    targetRoot: sc2RootPath,
                    manifestStore: _manifestStore,
                    ownerId: ownerId,
                    ownerTitle: effectivePackage.Title,
                    ownerSourcePath: effectivePackage.SourcePath,
                    mergeWithExistingManifest: preserveExistingMaps);
                try
                {
                    if (!preserveExistingMaps)
                    {
                        progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在备份并清理 {effectivePackage.Campaign.ToDisplayName()} 旧战役文件..." });
                        BackupAndClearCampaignFolder(effectivePackage.Campaign, sc2RootPath, clearPrologue: effectivePackage.Campaign == CampaignType.LotV, tx);
                    }
                    else
                    {
                        progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在准备向 {effectivePackage.Campaign.ToDisplayName()} 增量覆盖..." });
                    }

                    var deployResult = DeployFromSourceDirectory(
                        sourceDir,
                        effectivePackage,
                        sc2RootPath,
                        progress,
                        ct,
                        modsOnly: false,
                        startPct: moveFromStaging ? 68 : 20,
                        moveFromStaging: moveFromStaging,
                        tx: tx);

                    var installedMods = deployResult.InstalledMods;
                    ActiveCampaignInfo? previousInfo = null;
                    bool hasPreviousCustom = preserveExistingMaps
                                             && currentActiveState != null
                                             && currentActiveState.TryGetValue(effectivePackage.Campaign, out previousInfo)
                                             && previousInfo.IsCustom;

                    if (!preserveExistingMaps)
                    {
                        CleanupUnusedCampaignMods(effectivePackage.Campaign, sc2RootPath, currentActiveState, installedMods, progress, protectedMods, tx, ownerId);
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
                        {
                            patches.Add(effectivePackage.Title);
                        }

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
            finally
            {
                CleanupStagingDirectoryBestEffort(stagingDir);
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
        Func<CampaignPackage, bool>? partialPatchDecider = null,
        bool allowWhenGameRunning = false)
    {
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
                stagingDir = ExtractArchiveToStaging(pendingPackage.SourcePath, sc2RootPath, progress, ct, archivePassword);
                if (PathSafety.EnumerateFilesSkippingReparsePoints(stagingDir, ct).Count == 0)
                    throw new InvalidOperationException("压缩包中未包含任何有效文件，已保留原有战役。");

                var inspected = PackageScanner.InspectDirectory(stagingDir)
                    ?? throw new InvalidOperationException("无法识别加密压缩包内容：未包含有效的 .SC2Map 或 .SC2Mod。");

                var effectiveCampaign = pendingPackage.Campaign != CampaignType.Unknown
                    ? pendingPackage.Campaign
                    : inspected.Campaign;

                if (inspected.Kind == PackageKind.Campaign && effectiveCampaign == CampaignType.Unknown)
                {
                    effectiveCampaign = campaignResolver?.Invoke(inspected) ?? CampaignType.Unknown;
                }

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
                {
                    var ownerId = InstalledManifestOwnerIds.ForExtraMod(resolved.Id);
                    using var tx = new FileTransactionEngine(
                        FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                        targetRoot: sc2RootPath,
                        manifestStore: _manifestStore,
                        ownerId: ownerId,
                        ownerTitle: resolved.Title,
                        ownerSourcePath: resolved.SourcePath);
                    try
                    {
                        var deploy = DeployFromSourceDirectory(stagingDir, resolved, sc2RootPath, progress, ct, modsOnly: true, startPct: 65, moveFromStaging: true, tx: tx);
                        if (deploy.InstalledMods.Count == 0)
                            throw new InvalidOperationException("该补丁包中未找到可部署的 .SC2Mod 文件。");
                        tx.Commit();
                        progress?.Report(new InstallProgress { Percentage = 100, Message = $"已安装 Mod 补丁: {resolved.Title}" });
                        return new PendingEncryptedInstallResult(
                            resolved,
                            ExtraMod: new ActiveExtraModInfo
                            {
                                Id = resolved.Id,
                                Title = resolved.Title,
                                SourcePath = resolved.SourcePath,
                                ActivatedAt = DateTime.Now,
                                InstalledMods = deploy.InstalledMods,
                                ConflictWarnings = deploy.ConflictWarnings
                            });
                    }
                    catch
                    {
                        tx.Rollback();
                        throw;
                    }
                }

                if (resolved.IsLauncherCampaign)
                {
                    var ownerId = InstalledManifestOwnerIds.ForLauncherCampaign(resolved.Id);
                    using var tx = new FileTransactionEngine(
                        FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                        targetRoot: sc2RootPath,
                        manifestStore: _manifestStore,
                        ownerId: ownerId,
                        ownerTitle: resolved.Title,
                        ownerSourcePath: resolved.SourcePath);
                    try
                    {
                        var deploy = DeployFromSourceDirectory(stagingDir, resolved, sc2RootPath, progress, ct, modsOnly: false, startPct: 65, moveFromStaging: true, tx: tx);
                        if (deploy.InstalledMaps.Count == 0)
                            throw new InvalidOperationException("该 Switcher 战役包中未找到可部署的 Maps 子目录地图。");
                        tx.Commit();
                        progress?.Report(new InstallProgress { Percentage = 100, Message = $"已安装 Switcher 战役: {resolved.Title}" });
                        return new PendingEncryptedInstallResult(
                            resolved,
                            LauncherCampaign: new ActiveLauncherCampaignInfo
                            {
                                Id = resolved.Id,
                                Title = resolved.Title,
                                Campaign = resolved.Campaign,
                                SourcePath = resolved.SourcePath,
                                MapsSubdir = resolved.MapsSubdir ?? string.Empty,
                                LauncherMapRelativePath = (resolved.LauncherMapRelativePath ?? deploy.InstalledMaps[0]).Replace('/', Path.DirectorySeparatorChar),
                                ActivatedAt = DateTime.Now,
                                AvailableMaps = resolved.SwitcherMapCandidates.Select(m => m.Replace('/', Path.DirectorySeparatorChar)).ToList(),
                                InstalledMaps = deploy.InstalledMaps,
                                InstalledMods = deploy.InstalledMods,
                                ConflictWarnings = deploy.ConflictWarnings
                            });
                    }
                    catch
                    {
                        tx.Rollback();
                        throw;
                    }
                }

                if (resolved.Campaign == CampaignType.Unknown)
                    throw new InvalidOperationException("无法确定该解密战役包的所属战役，请先在战役库中指定战役分类。");

                bool preserveExistingMaps = resolved.IsPartialCampaignWarning && (partialPatchDecider?.Invoke(resolved) ?? false);
                var slotOwnerId = InstalledManifestOwnerIds.ForSlot(resolved.Campaign);
                using var slotTx = new FileTransactionEngine(
                    FileTransactionEngine.CreateBackupRoot(sc2RootPath),
                    targetRoot: sc2RootPath,
                    manifestStore: _manifestStore,
                    ownerId: slotOwnerId,
                    ownerTitle: resolved.Title,
                    ownerSourcePath: resolved.SourcePath,
                    mergeWithExistingManifest: preserveExistingMaps);
                try
                {
                    if (!preserveExistingMaps)
                    {
                        progress?.Report(new InstallProgress { Percentage = 66, Message = $"正在备份并清理 {resolved.Campaign.ToDisplayName()} 旧战役文件..." });
                        BackupAndClearCampaignFolder(resolved.Campaign, sc2RootPath, clearPrologue: resolved.Campaign == CampaignType.LotV, slotTx);
                    }

                    var deploy = DeployFromSourceDirectory(stagingDir, resolved, sc2RootPath, progress, ct, modsOnly: false, startPct: 68, moveFromStaging: true, tx: slotTx);
                    var installedMods = deploy.InstalledMods;
                    ActiveCampaignInfo? previousInfo = null;
                    bool hasPreviousCustom = preserveExistingMaps
                                             && currentActiveState != null
                                             && currentActiveState.TryGetValue(resolved.Campaign, out previousInfo)
                                             && previousInfo.IsCustom;

                    if (!preserveExistingMaps)
                    {
                        CleanupUnusedCampaignMods(resolved.Campaign, sc2RootPath, currentActiveState, installedMods, progress, protectedMods, slotTx, slotOwnerId);
                    }
                    else if (previousInfo != null && previousInfo.InstalledMods.Count > 0)
                    {
                        installedMods = previousInfo.InstalledMods
                            .Concat(installedMods)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }

                    slotTx.Commit();
                    progress?.Report(new InstallProgress { Percentage = 100, Message = $"已激活: {resolved.Title}" });

                    ActiveCampaignInfo activeInfo;
                    if (hasPreviousCustom && previousInfo != null)
                    {
                        var patches = previousInfo.AppliedPatches.ToList();
                        if (!patches.Contains(resolved.Title, StringComparer.OrdinalIgnoreCase))
                            patches.Add(resolved.Title);

                        activeInfo = new ActiveCampaignInfo
                        {
                            Campaign = resolved.Campaign,
                            Title = previousInfo.Title,
                            Author = previousInfo.Author,
                            Version = previousInfo.Version,
                            FormatBadge = previousInfo.FormatBadge,
                            SourcePath = previousInfo.SourcePath,
                            ActivatedAt = previousInfo.ActivatedAt,
                            InstalledMods = installedMods,
                            AppliedPatches = patches,
                            ConflictWarnings = deploy.ConflictWarnings
                        };
                    }
                    else
                    {
                        activeInfo = new ActiveCampaignInfo
                        {
                            Campaign = resolved.Campaign,
                            Title = resolved.Title,
                            Author = resolved.Author,
                            Version = resolved.Version,
                            FormatBadge = resolved.FormatBadge,
                            SourcePath = resolved.SourcePath,
                            ActivatedAt = DateTime.Now,
                            InstalledMods = installedMods,
                            ConflictWarnings = deploy.ConflictWarnings
                        };
                    }

                    return new PendingEncryptedInstallResult(resolved, ActiveCampaign: activeInfo);
                }
                catch
                {
                    slotTx.Rollback();
                    throw;
                }
            }
            finally
            {
                CleanupStagingDirectoryBestEffort(stagingDir);
            }
        }, ct);
    }

    private static CampaignPackage BackfillEncryptedCcmMetadata(CampaignPackage original, string stagingDir)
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

        var text = MetadataParser.DecodeTextSmart(File.ReadAllBytes(metaFile));
        var meta = MetadataParser.ParseCcmMetadata(text);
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
        string? archivePassword = null,
        bool allowWhenGameRunning = false)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        return await Task.Run(() =>
        {
            EnsureGameNotRunning(allowWhenGameRunning);
            progress?.Report(new InstallProgress { Percentage = 10, Message = "正在校验 Mods 目录..." });
            EnsureGameDirectories(sc2RootPath);

            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            List<string> installedMods;
            List<string> conflictWarnings = [];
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
                        DetectModFileConflict(modPackage.SourcePath, destPath, modName, conflictWarnings);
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
                        var deploy = DeployFromSourceDirectory(
                            stagingDir, modPackage, sc2RootPath, progress, ct, modsOnly: true, startPct: 65, moveFromStaging: true, tx: tx);
                        installedMods = deploy.InstalledMods;
                        conflictWarnings = deploy.ConflictWarnings;
                    }
                    else
                    {
                        var deploy = DeployFromSourceDirectory(
                            modPackage.SourcePath, modPackage, sc2RootPath, progress, ct, modsOnly: true, startPct: 20, moveFromStaging: false, tx: tx);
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
        string? archivePassword = null,
        bool allowWhenGameRunning = false)
    {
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
            EnsureGameNotRunning(allowWhenGameRunning: false);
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
            EnsureGameNotRunning(allowWhenGameRunning: false);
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
        var modsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Mods"));
        var mapsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Maps"));
        var pathsToDelete = new List<string>();
        foreach (var mod in candidateMods)
        {
            if (modsToKeep.Contains(mod)) continue;
            pathsToDelete.Add(PathSafety.CombineUnderRoot(modsRoot, mod));
        }

        var parentDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var modPath in pathsToDelete)
        {
            var parent = Path.GetDirectoryName(modPath);
            if (File.Exists(modPath))
            {
                DeleteFileSafe(modPath);
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
            else if (Directory.Exists(modPath))
            {
                DeleteDirectorySafe(modPath);
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
        }

        foreach (var parent in parentDirs.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsUpToRoots(parent, modsRoot, mapsRoot);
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
    /// Moves any .SC2Mod in StarCraft II\Mods\ (including nested subdirectories) that is not tracked as needed
    /// by currently active campaigns or extra Mod patches into StarCraft II\Mods\.disabled\ so StarCraft II won't load unused legacy mods.
    /// </summary>
    public static int ArchiveUnusedMods(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo> currentActiveState,
        IEnumerable<string>? protectedMods = null)
    {
        var modsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Mods"));
        if (!Directory.Exists(modsRoot))
            return 0;

        var activeMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in currentActiveState.Values)
        {
            foreach (var mod in info.InstalledMods)
                activeMods.Add(mod.Replace('/', Path.DirectorySeparatorChar));
        }
        if (protectedMods != null)
        {
            foreach (var mod in protectedMods)
                activeMods.Add(mod.Replace('/', Path.DirectorySeparatorChar));
        }

        var disabledDir = Path.Combine(modsRoot, ".disabled");
        var parentDirsToPrune = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int movedCount = 0;

        foreach (var (fullPath, relPath, isDirectory) in EnumerateModUnits(modsRoot))
        {
            var relKey = relPath.Replace('/', Path.DirectorySeparatorChar);
            if (activeMods.Contains(relKey))
                continue;

            var dest = PathSafety.CombineUnderRoot(disabledDir, relKey);
            var destParent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destParent))
                Directory.CreateDirectory(destParent);

            if (File.Exists(dest)) DeleteFileSafe(dest);
            else if (Directory.Exists(dest)) DeleteDirectorySafe(dest);

            if (isDirectory)
                Directory.Move(fullPath, dest);
            else
                File.Move(fullPath, dest);

            var srcParent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(srcParent))
                parentDirsToPrune.Add(srcParent);

            movedCount++;
        }

        var mapsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Maps"));
        foreach (var parent in parentDirsToPrune.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsUpToRoots(parent, modsRoot, mapsRoot);
        }

        return movedCount;
    }

    private static List<(string FullPath, string RelativePath, bool IsDirectory)> EnumerateModUnits(string modsRoot)
    {
        var units = new List<(string, string, bool)>();
        var stack = new Stack<string>();
        stack.Push(modsRoot);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (PathSafety.IsReparsePoint(current))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*.SC2Mod", SearchOption.TopDirectoryOnly).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
            {
                files = [];
            }

            foreach (var file in files)
            {
                if (!PathSafety.IsReparsePoint(file))
                {
                    units.Add((file, Path.GetRelativePath(modsRoot, file), false));
                }
            }

            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
            {
                dirs = [];
            }

            foreach (var dir in dirs)
            {
                if (PathSafety.IsReparsePoint(dir))
                    continue;

                var name = Path.GetFileName(dir);
                if (name.Equals(".disabled", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (name.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
                {
                    units.Add((dir, Path.GetRelativePath(modsRoot, dir), true));
                }
                else
                {
                    stack.Push(dir);
                }
            }
        }

        return units;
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

        var modsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Mods"));
        var mapsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Maps"));
        var pathsToDelete = new List<(string ModName, string ModPath)>();
        foreach (var oldMod in previousInfo.InstalledMods)
        {
            if (modsToKeep.Contains(oldMod)) continue;
            pathsToDelete.Add((oldMod, PathSafety.CombineUnderRoot(modsRoot, oldMod)));
        }

        var parentDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oldMod, modPath) in pathsToDelete)
        {
            var parent = Path.GetDirectoryName(modPath);
            if (tx != null)
            {
                if (File.Exists(modPath) || Directory.Exists(modPath))
                {
                    tx.BackupAndRemoveTarget(modPath);
                    progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
                    if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
                }
            }
            else if (File.Exists(modPath))
            {
                DeleteFileSafe(modPath);
                progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
            else if (Directory.Exists(modPath))
            {
                DeleteDirectorySafe(modPath);
                progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
        }

        foreach (var parent in parentDirs.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsUpToRoots(parent, modsRoot, mapsRoot);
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
                    info.AppliedPatches = saved.AppliedPatches;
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
                    foreach (var evoDir in Directory.EnumerateDirectories(subDir).ToList())
                    {
                        RemoveEntry(evoDir, isDir: true);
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
                    foreach (var dir in Directory.EnumerateDirectories(prologueDir).ToList())
                    {
                        RemoveEntry(dir, isDir: true);
                    }
                }
            }
        }
    }

    private sealed record DeployResult(List<string> InstalledMods, List<string> InstalledMaps, List<string> ConflictWarnings);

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
        return new DeployResult([], [.. installedMaps], []);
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

        return new DeployResult([], [.. installedMaps], []);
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
            ? GetCcmPrefix(normalizedList)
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

            var destPath = ResolveDestPath(
                package, useCcmLayout, normalized, ccmPrefix, modsRoot, mapsRoot, campaignRoot, prologueRoot, replacedMods, installedMaps, cleanedMapConflicts, modsOnly, tx);

            if (destPath == null) continue;

            destPath = PathSafety.EnsureUnderRoot(sc2RootPath, destPath);
            if (destPath.StartsWith(Path.GetFullPath(modsRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                destPath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                DetectModFileConflict(file, destPath, Path.GetRelativePath(modsRoot, destPath), conflictWarnings);
            }

            if (moveFromStaging)
                MoveFileOverwrite(file, destPath, tx);
            else
                CopyFileOverwrite(file, destPath, tx);
        }

        return new DeployResult(
            [.. replacedMods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)],
            [.. installedMaps.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)],
            conflictWarnings);
    }

    private static void DetectModFileConflict(string sourceFile, string destFile, string modDisplayKey, List<string> warnings)
    {
        try
        {
            if (!File.Exists(destFile))
                return;

            var srcLen = new FileInfo(sourceFile).Length;
            var dstLen = new FileInfo(destFile).Length;
            if (srcLen != dstLen)
            {
                warnings.Add($"Mod 覆盖提示：{modDisplayKey} 与游戏目录已有同名文件大小不一致（旧 {dstLen} B -> 新 {srcLen} B），已覆盖更新。");
            }
        }
        catch
        {
            // Conflict hint is non-fatal
        }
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
        string prologueRoot,
        HashSet<string> replacedMods,
        HashSet<string> installedMaps,
        HashSet<string> cleanedMapConflicts,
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
            {
                return package.Campaign == CampaignType.LotV
                    ? ResolveCampaignMapDestPath(prologueRoot, prologueRel, cleanedMapConflicts, tx)
                    : null;
            }

            if (package.Campaign == CampaignType.WoL && IsInsideProtectedCampaignSubdir(rel))
                return null;

            return ResolveCampaignMapDestPath(campaignRoot, rel, cleanedMapConflicts, tx);
        }

        // Standard non-CCM package (strictly isolated to package.Campaign slot)
        if (TryStripPrefix(normalized, "Mods/", out var modRel))
            return ResolveModDestPath(modsRoot, modRel, replacedMods, tx);

        if (TryStripPrefix(normalized, "Maps/campaign/", out var campRel))
        {
            if (!TryMapToIsolatedCampaignSlot(package.Campaign, campRel, out var isolatedRel, out var isPrologue))
                return null;

            var targetBase = isPrologue ? prologueRoot : campaignRoot;
            return ResolveCampaignMapDestPath(targetBase, isolatedRel, cleanedMapConflicts, tx);
        }

        if (package.Campaign == CampaignType.HotS && TryStripPrefix(normalized, "evolution/", out var evoRel))
            return ResolveCampaignMapDestPath(Path.Combine(campaignRoot, "evolution"), evoRel, cleanedMapConflicts, tx);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var stdModPayloadRel, out _))
            return ResolveModDestPath(modsRoot, stdModPayloadRel, replacedMods, tx);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var mapRelFromPayload, out _))
            return ResolveCampaignMapDestPath(campaignRoot, mapRelFromPayload, cleanedMapConflicts, tx);

        return null;
    }

    private static bool IsInsideProtectedCampaignSubdir(string relativePath)
    {
        var slashIdx = relativePath.IndexOf('/');
        if (slashIdx <= 0)
            return false;

        var firstSegment = relativePath[..slashIdx];
        return ProtectedCampaignSubdirs.Contains(firstSegment);
    }

    private static bool TryMapToIsolatedCampaignSlot(
        CampaignType targetCampaign,
        string campRel,
        out string isolatedRel,
        out bool isPrologue)
    {
        isPrologue = false;
        isolatedRel = string.Empty;

        var slashIdx = campRel.IndexOf('/');
        if (slashIdx > 0)
        {
            var firstSeg = campRel[..slashIdx];
            if (ProtectedCampaignSubdirs.Contains(firstSeg))
            {
                var rem = campRel[(slashIdx + 1)..];
                if (string.IsNullOrEmpty(rem))
                    return false;

                if (firstSeg.Equals("swarm", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.HotS) return false;
                    isolatedRel = rem;
                    return true;
                }

                if (firstSeg.Equals("void", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.LotV) return false;
                    isolatedRel = rem;
                    return true;
                }

                if (firstSeg.Equals("voidprologue", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.LotV) return false;
                    isPrologue = true;
                    isolatedRel = rem;
                    return true;
                }

                if (firstSeg.Equals("nova", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.NCO) return false;
                    isolatedRel = rem;
                    return true;
                }
            }
        }

        // Map paths without a slot prefix (e.g. Maps/campaign/thanson01.SC2Map) stay confined to targetCampaign's slot root
        isolatedRel = campRel;
        return true;
    }

    private static string ResolveCampaignMapDestPath(
        string targetBaseDir,
        string relInsideTargetDir,
        HashSet<string> cleanedMapConflicts,
        FileTransactionEngine? tx)
    {
        var fullDest = PathSafety.CombineUnderRoot(targetBaseDir, relInsideTargetDir);
        if (PayloadPathHelper.TryExtractPayloadSegment(relInsideTargetDir, ".SC2Map", out var mapRoot, out _, out _))
        {
            var conflictKey = $"{targetBaseDir}|{mapRoot}";
            if (cleanedMapConflicts.Add(conflictKey))
            {
                bool isFolderMap = relInsideTargetDir.Length > mapRoot.Length;
                CleanConflictingPayloadTarget(targetBaseDir, mapRoot.Replace('/', Path.DirectorySeparatorChar), isFolderMap, tx);
            }
        }

        return fullDest;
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

    internal static void ExecuteIoWithLockHint(Action ioAction, string operation, string targetPath)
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

    internal static string ClassifyIoExceptionMessage(IOException ex, string operation, string targetPath)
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
            try
            {
                dirs = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).ToList();
            }
            catch
            {
                continue;
            }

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
                    var lastActivity = Directory.GetLastWriteTimeUtc(dir);
                    if (lastActivity > threshold)
                        continue;

                    PathSafety.DeleteDirectoryNoFollow(dir);
                    cleaned++;
                }
                catch
                {
                    // Skip directories still locked or inaccessible
                }
            }
        }

        return cleaned;
    }
}
