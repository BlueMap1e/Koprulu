using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static class ArchiveInspector
{
    public static CampaignPackage? InspectArchive(
        string archivePath,
        ISevenZipService sevenZip,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var fileInfo = new FileInfo(archivePath);
            var (totalSizeBytes, _) = ArchiveVolumeHelper.GetArchiveVolumeStats(archivePath);
            var guessedPassword = sevenZip.GuessPassword(archivePath);
            ArchiveListing listing;
            string? listingPassword = null;

            try
            {
                listing = sevenZip.ListArchive(archivePath, ct: ct);
            }
            catch (ArchivePasswordException) when (!string.IsNullOrEmpty(guessedPassword))
            {
                listing = sevenZip.ListArchive(archivePath, guessedPassword, ct);
                listingPassword = guessedPassword;
            }

            var entryNames = listing.FilePaths;
            if (entryNames.Count == 0)
                return null;

            bool isEncrypted = listing.IsEncrypted || listingPassword != null;
            var externalMeta = TryDetectExternalProtocol(
                entryNames,
                markerPath => sevenZip.ReadEntryBytes(archivePath, markerPath, listingPassword ?? guessedPassword, ct)
                              ?? sevenZip.ReadEntryBytes(archivePath, markerPath, ct: ct));
            if (externalMeta != null)
            {
                var extPkg = CampaignClassifier.BuildExternalManagedPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: totalSizeBytes,
                    lastModified: fileInfo.LastWriteTime,
                    externalMeta: externalMeta,
                    entryPaths: entryNames);
                if (isEncrypted)
                {
                    extPkg.IsEncrypted = true;
                    extPkg.SuggestedPassword = guessedPassword;
                }
                return extPkg;
            }

            string? metadataText = null;
            bool isMetadataEncrypted = false;
            var metadataPath = PayloadPathHelper.FindPackageMetadataPath(entryNames);
            if (metadataPath != null)
            {
                var bytes = sevenZip.ReadEntryBytes(archivePath, metadataPath, listingPassword ?? guessedPassword, ct)
                            ?? sevenZip.ReadEntryBytes(archivePath, metadataPath, ct: ct);
                if (bytes != null)
                {
                    metadataText = MetadataParser.DecodeTextSmart(bytes);
                }
                else
                {
                    isMetadataEncrypted = true;
                    isEncrypted = true;
                }
            }

            CampaignPackage? pkg;
            if (metadataText != null)
            {
                pkg = CampaignClassifier.BuildCcmPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: totalSizeBytes,
                    lastModified: fileInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: entryNames);
            }
            else if (isMetadataEncrypted)
            {
                pkg = CampaignClassifier.BuildCcmPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: totalSizeBytes,
                    lastModified: fileInfo.LastWriteTime,
                    metadataText: string.Empty,
                    entryPaths: entryNames);
                pkg.IsMetadataEncrypted = true;
                pkg.Author = "加密 CCM 包";
                pkg.Description = "该 CCM 压缩包内容已加密，安装解密后将自动补全完整元数据。";
                if (pkg.Campaign == CampaignType.Unknown)
                    pkg.Campaign = CampaignClassifier.InferCampaignFromName(pkg.Title);
            }
            else
            {
                pkg = CampaignClassifier.BuildStandardPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: totalSizeBytes,
                    lastModified: fileInfo.LastWriteTime,
                    entryPaths: entryNames);
            }

            if (pkg != null && isEncrypted)
            {
                pkg.IsEncrypted = true;
                pkg.SuggestedPassword = guessedPassword;
            }

            return pkg;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArchivePasswordException)
        {
            var fileInfo = new FileInfo(archivePath);
            var title = CampaignClassifier.CleanTitleFromPath(archivePath);
            return new CampaignPackage
            {
                Id = archivePath,
                Title = title,
                Author = "加密压缩包",
                Version = "-",
                Description = "该压缩包已启用文件名加密，安装时将先解密再自动识别真实战役/Mod类型。",
                Format = PackageFormat.Standard,
                Kind = PackageKind.EncryptedPending,
                SourcePath = archivePath,
                IsDirectory = false,
                IsEncrypted = true,
                SuggestedPassword = sevenZip.GuessPassword(archivePath),
                SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
                LastModified = fileInfo.Exists ? fileInfo.LastWriteTime : DateTime.Now,
                Campaign = CampaignType.Unknown
            };
        }
        catch
        {
            return null;
        }
    }

    public static CampaignPackage? InspectDirectory(string dirPath, string? sourcePathHint = null)
    {
        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            var effectiveSourcePath = !string.IsNullOrWhiteSpace(sourcePathHint) ? sourcePathHint : dirPath;
            var effectiveIsDirectory = string.IsNullOrWhiteSpace(sourcePathHint) || Directory.Exists(effectiveSourcePath);
            var relativeEntries = PathSafety.EnumerateFilesSkippingReparsePoints(dirPath)
                .Select(f => Path.GetRelativePath(dirPath, f).Replace('\\', '/'))
                .ToList();

            var externalMeta = TryDetectExternalProtocol(
                relativeEntries,
                markerPath =>
                {
                    var fullMarker = PathSafety.CombineUnderRoot(dirPath, markerPath);
                    return File.Exists(fullMarker) ? File.ReadAllBytes(fullMarker) : null;
                });
            if (externalMeta != null)
            {
                return CampaignClassifier.BuildExternalManagedPackage(
                    sourcePath: effectiveSourcePath,
                    isDirectory: effectiveIsDirectory,
                    sizeBytes: 0,
                    lastModified: dirInfo.LastWriteTime,
                    externalMeta: externalMeta,
                    entryPaths: relativeEntries);
            }

            var metadataRel = PayloadPathHelper.FindPackageMetadataPath(relativeEntries);
            if (metadataRel != null)
            {
                var metadataText = MetadataParser.DecodeTextSmart(File.ReadAllBytes(Path.Combine(dirPath, metadataRel.Replace('/', Path.DirectorySeparatorChar))));
                return CampaignClassifier.BuildCcmPackage(
                    sourcePath: effectiveSourcePath,
                    isDirectory: effectiveIsDirectory,
                    sizeBytes: 0,
                    lastModified: dirInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: relativeEntries);
            }

            if (dirPath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                var modName = Path.GetFileName(dirPath);
                var modPkg = new CampaignPackage
                {
                    Id = dirPath,
                    Title = Path.GetFileNameWithoutExtension(modName),
                    Author = "Mod 补丁包",
                    Version = "-",
                    Format = PackageFormat.Standard,
                    Kind = PackageKind.ModPatch,
                    SourcePath = dirPath,
                    IsDirectory = true,
                    SizeBytes = 0,
                    LastModified = dirInfo.LastWriteTime,
                    Campaign = CampaignType.Unknown
                };
                modPkg.ModDependencies.Add(modName);
                return modPkg;
            }

            if (dirPath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            {
                var mapName = Path.GetFileName(dirPath);
                var title = CampaignClassifier.CleanTitleFromFileName(Path.GetFileNameWithoutExtension(mapName));
                var customSubdir = PayloadPathHelper.BuildCustomCampaignsSubdir(title);
                var relMap = $"{customSubdir}/{mapName}";
                var inferred = CampaignClassifier.InferCampaignFromPaths([mapName]);
                if (inferred == CampaignType.Unknown)
                    inferred = CampaignClassifier.InferCampaignFromName(title);

                return new CampaignPackage
                {
                    Id = dirPath,
                    Title = title,
                    Author = "SC2Switcher 独立地图",
                    Version = "-",
                    Format = PackageFormat.Standard,
                    Kind = PackageKind.LauncherCampaign,
                    SourcePath = dirPath,
                    IsDirectory = true,
                    MapCount = 1,
                    SizeBytes = 0,
                    LastModified = dirInfo.LastWriteTime,
                    Campaign = inferred,
                    MapsSubdir = customSubdir,
                    LauncherMapRelativePath = relMap,
                    SwitcherMapCandidates = [relMap]
                };
            }

            return CampaignClassifier.BuildStandardPackage(
                sourcePath: effectiveSourcePath,
                isDirectory: effectiveIsDirectory,
                sizeBytes: 0,
                lastModified: dirInfo.LastWriteTime,
                entryPaths: relativeEntries);
        }
        catch
        {
            return null;
        }
    }

    public static CampaignPackage InspectStandaloneMapFile(string mapFilePath)
    {
        var fileInfo = new FileInfo(mapFilePath);
        var mapName = Path.GetFileName(mapFilePath);
        var title = CampaignClassifier.CleanTitleFromPath(mapFilePath);
        var customSubdir = PayloadPathHelper.BuildCustomCampaignsSubdir(title);
        var relMap = $"{customSubdir}/{mapName}";
        var inferred = CampaignClassifier.InferCampaignFromPaths([mapName]);
        if (inferred == CampaignType.Unknown)
            inferred = CampaignClassifier.InferCampaignFromName(title);

        return new CampaignPackage
        {
            Id = mapFilePath,
            Title = title,
            Author = "SC2Switcher 独立地图",
            Version = "-",
            Format = PackageFormat.Standard,
            Kind = PackageKind.LauncherCampaign,
            SourcePath = mapFilePath,
            IsDirectory = false,
            MapCount = 1,
            SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
            LastModified = fileInfo.Exists ? fileInfo.LastWriteTime : DateTime.Now,
            Campaign = inferred,
            MapsSubdir = customSubdir,
            LauncherMapRelativePath = relMap,
            SwitcherMapCandidates = [relMap]
        };
    }

    public static CampaignPackage InspectStandaloneModFile(string modFilePath)
    {
        var fileInfo = new FileInfo(modFilePath);
        var modName = Path.GetFileName(modFilePath);
        var pkg = new CampaignPackage
        {
            Id = modFilePath,
            Title = Path.GetFileNameWithoutExtension(modName),
            Author = "Mod 补丁包",
            Version = "-",
            Format = PackageFormat.Standard,
            Kind = PackageKind.ModPatch,
            SourcePath = modFilePath,
            IsDirectory = false,
            SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
            LastModified = fileInfo.Exists ? fileInfo.LastWriteTime : DateTime.Now,
            Campaign = CampaignType.Unknown
        };
        pkg.ModDependencies.Add(modName);
        return pkg;
    }

    private static ExternalProtocolMetadata? TryDetectExternalProtocol(
        IReadOnlyCollection<string> entryPaths,
        Func<string, byte[]?> readBytes)
    {
        var patchPath = PayloadPathHelper.FindMarkerFilePath(
            entryPaths,
            ["miyin-patch.json", "miyin-patch-aggregate.json"],
            maxDepth: 1);
        if (patchPath != null)
        {
            var bytes = readBytes(patchPath);
            if (bytes != null)
            {
                var parsed = MetadataParser.TryParseMiyinPatchMetadata(MetadataParser.DecodeTextSmart(bytes));
                if (parsed != null)
                    return parsed;
            }
        }

        var miyinMetaPath = PayloadPathHelper.FindMarkerFilePath(
            entryPaths,
            ["metadata.json"],
            maxDepth: 1);
        if (miyinMetaPath != null)
        {
            var bytes = readBytes(miyinMetaPath);
            if (bytes != null)
            {
                var parsed = MetadataParser.TryParseMiyinMetadataJson(MetadataParser.DecodeTextSmart(bytes));
                if (parsed != null)
                    return parsed;
            }
        }

        var companionManifestPath = PayloadPathHelper.FindMarkerFilePath(
            entryPaths,
            ["package.json"],
            maxDepth: 1);
        if (companionManifestPath != null)
        {
            var bytes = readBytes(companionManifestPath);
            if (bytes != null)
            {
                var parsed = MetadataParser.TryParseCompanionManifestJson(MetadataParser.DecodeTextSmart(bytes));
                if (parsed != null)
                    return parsed;
            }
        }

        return null;
    }
}
