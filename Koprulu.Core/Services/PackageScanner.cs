using System.Text;
using System.Text.RegularExpressions;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed partial class PackageScanner
{
    public static readonly string[] SupportedArchiveExtensions = [".zip", ".7z", ".rar"];

    public static bool IsSupportedArchive(string path) =>
        SupportedArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\s*[\(（](?:非CCM|CCM)[\)）]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SuffixTagRegex();

    public async Task<List<CampaignPackage>> ScanAsync(
        IEnumerable<string> libraryPaths,
        IReadOnlyDictionary<string, PackageOverride>? overrides = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var results = new List<CampaignPackage>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in libraryPaths)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;

                ScanDirectoryNode(root, isRoot: true, seenPaths, results, overrides, ct);
            }

            // Deduplicate: keep all distinct archives, and only drop unpacked folders that match
            // an archive with the same (Title, Version, Campaign, Format, Kind, MapCount).
            var deduped = results
                .GroupBy(p => (
                    Title: p.Title.Trim().ToLowerInvariant(),
                    Version: p.Version.Trim().ToLowerInvariant(),
                    p.Campaign,
                    p.Format,
                    p.Kind,
                    p.MapCount))
                .SelectMany(g =>
                {
                    var archives = g.Where(p => !p.IsDirectory).ToList();
                    return archives.Count > 0 ? archives : g.Take(1).ToList();
                })
                .OrderBy(p => p.Campaign)
                .ThenBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(p => p.Version, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return deduped;
        }, ct);
    }

    private static void ScanDirectoryNode(
        string directoryPath,
        bool isRoot,
        HashSet<string> seenPaths,
        List<CampaignPackage> results,
        IReadOnlyDictionary<string, PackageOverride>? overrides,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!isRoot && IsUnpackedPackageDirectory(directoryPath))
        {
            if (seenPaths.Add(directoryPath))
            {
                var pkg = InspectDirectory(directoryPath);
                if (pkg != null)
                {
                    ApplyOverride(pkg, overrides);
                    results.Add(pkg);
                }
            }
            return;
        }

        // 1. Direct files in this folder: archives, standalone .SC2Mod, standalone .SC2Map
        foreach (var filePath in Directory.EnumerateFiles(directoryPath, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();

            CampaignPackage? pkg = null;
            if (IsSupportedArchive(filePath))
            {
                if (!seenPaths.Add(filePath)) continue;
                pkg = InspectArchive(filePath);
            }
            else if (filePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                if (!seenPaths.Add(filePath)) continue;
                pkg = InspectStandaloneModFile(filePath);
            }
            else if (filePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            {
                if (!seenPaths.Add(filePath)) continue;
                pkg = InspectStandaloneMapFile(filePath);
            }

            if (pkg != null)
            {
                ApplyOverride(pkg, overrides);
                results.Add(pkg);
            }
        }

        // 2. Child directories: either unpacked/component packages or nested grouping folders
        foreach (var subDir in Directory.EnumerateDirectories(directoryPath, "*", SearchOption.TopDirectoryOnly))
        {
            ScanDirectoryNode(subDir, isRoot: false, seenPaths, results, overrides, ct);
        }
    }

    private static bool IsUnpackedPackageDirectory(string dirPath)
    {
        if (dirPath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase) ||
            dirPath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (File.Exists(Path.Combine(dirPath, "metadata.txt")))
            return true;

        if (Directory.Exists(Path.Combine(dirPath, "Maps")) ||
            Directory.Exists(Path.Combine(dirPath, "Mods")))
        {
            return true;
        }

        bool hasDirectMaps = Directory.EnumerateFiles(dirPath, "*.SC2Map", SearchOption.TopDirectoryOnly).Any();
        if (hasDirectMaps)
        {
            bool containsArchives = Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)
                .Any(IsSupportedArchive);
            if (!containsArchives)
                return true;
        }

        return false;
    }

    public static CampaignPackage? InspectZip(string zipPath) => InspectArchive(zipPath);

    public static CampaignPackage? InspectArchive(string archivePath)
    {
        try
        {
            var fileInfo = new FileInfo(archivePath);
            var guessedPassword = SevenZipClient.GuessPasswordFromFileName(archivePath);
            SevenZipClient.ArchiveListing listing;
            string? listingPassword = null;

            try
            {
                listing = SevenZipClient.ListArchive(archivePath);
            }
            catch (ArchivePasswordException) when (!string.IsNullOrEmpty(guessedPassword))
            {
                listing = SevenZipClient.ListArchive(archivePath, guessedPassword);
                listingPassword = guessedPassword;
            }

            var entryNames = listing.FilePaths;
            if (entryNames.Count == 0)
                return null;

            bool isEncrypted = listing.IsEncrypted || listingPassword != null;
            string? metadataText = null;
            var metadataPath = PayloadPathHelper.FindPackageMetadataPath(entryNames);
            if (metadataPath != null)
            {
                var bytes = SevenZipClient.ReadEntryBytes(archivePath, metadataPath, listingPassword ?? guessedPassword)
                            ?? SevenZipClient.ReadEntryBytes(archivePath, metadataPath);
                if (bytes != null)
                {
                    metadataText = DecodeTextSmart(bytes);
                }
            }

            var pkg = metadataText != null
                ? BuildCcmPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: fileInfo.Length,
                    lastModified: fileInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: entryNames)
                : BuildStandardPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: fileInfo.Length,
                    lastModified: fileInfo.LastWriteTime,
                    entryPaths: entryNames);

            if (pkg != null && isEncrypted)
            {
                pkg.IsEncrypted = true;
                pkg.SuggestedPassword = guessedPassword;
            }

            return pkg;
        }
        catch (ArchivePasswordException)
        {
            // Header-encrypted archive without a matching filename password: still surface it so the user can enter a password.
            var fileInfo = new FileInfo(archivePath);
            var title = CleanTitleFromPath(archivePath);
            return new CampaignPackage
            {
                Id = archivePath,
                Title = title,
                Author = "加密压缩包",
                Version = "-",
                Description = "该压缩包已启用文件名加密，安装时需输入解压密码。",
                Format = PackageFormat.Standard,
                Kind = PackageKind.Campaign,
                SourcePath = archivePath,
                IsDirectory = false,
                IsEncrypted = true,
                SuggestedPassword = SevenZipClient.GuessPasswordFromFileName(archivePath),
                SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
                LastModified = fileInfo.Exists ? fileInfo.LastWriteTime : DateTime.Now,
                Campaign = InferCampaignFromName(title)
            };
        }
        catch
        {
            return null;
        }
    }

    private static string DecodeTextSmart(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(936).GetString(bytes);
        }
    }

    public static CampaignPackage? InspectDirectory(string dirPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            var relativeEntries = Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dirPath, f).Replace('\\', '/'))
                .ToList();

            var metadataRel = PayloadPathHelper.FindPackageMetadataPath(relativeEntries);
            if (metadataRel != null)
            {
                var metadataText = DecodeTextSmart(File.ReadAllBytes(Path.Combine(dirPath, metadataRel.Replace('/', Path.DirectorySeparatorChar))));
                return BuildCcmPackage(
                    sourcePath: dirPath,
                    isDirectory: true,
                    sizeBytes: 0,
                    lastModified: dirInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: relativeEntries);
            }

            // Support top-level or nested .SC2Mod component directories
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

            // Support .SC2Map component directories as standalone Switcher maps
            if (dirPath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            {
                var mapName = Path.GetFileName(dirPath);
                var title = SuffixTagRegex().Replace(Path.GetFileNameWithoutExtension(mapName), "").Trim();
                if (string.IsNullOrEmpty(title))
                    title = Path.GetFileNameWithoutExtension(mapName);
                var customSubdir = PayloadPathHelper.BuildCustomCampaignsSubdir(title);
                var relMap = $"{customSubdir}/{mapName}";
                var inferred = InferCampaignFromPaths([mapName]);
                if (inferred == CampaignType.Unknown)
                    inferred = InferCampaignFromName(title);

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

            // Treat as standard campaign or ModPatch if it contains .SC2Map or .SC2Mod
            return BuildStandardPackage(
                sourcePath: dirPath,
                isDirectory: true,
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
        var title = CleanTitleFromPath(mapFilePath);
        var customSubdir = PayloadPathHelper.BuildCustomCampaignsSubdir(title);
        var relMap = $"{customSubdir}/{mapName}";
        var inferred = InferCampaignFromPaths([mapName]);
        if (inferred == CampaignType.Unknown)
            inferred = InferCampaignFromName(title);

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

    private static CampaignPackage BuildCcmPackage(
        string sourcePath,
        bool isDirectory,
        long sizeBytes,
        DateTime lastModified,
        string metadataText,
        List<string> entryPaths)
    {
        var pkg = new CampaignPackage
        {
            Id = sourcePath,
            Title = CleanTitleFromPath(sourcePath),
            Format = PackageFormat.Ccm,
            SourcePath = sourcePath,
            IsDirectory = isDirectory,
            SizeBytes = sizeBytes,
            LastModified = lastModified
        };

        foreach (var rawLine in metadataText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split('=', 2);
            if (parts.Length != 2) continue;

            var key = parts[0].Trim().ToLowerInvariant();
            var val = parts[1].Trim();
            switch (key)
            {
                case "title" when !string.IsNullOrEmpty(val):
                    pkg.Title = val;
                    break;
                case "desc":
                    pkg.Description = val;
                    break;
                case "campaign":
                    pkg.Campaign = CampaignTypeExtensions.ParseFromMetadata(val);
                    break;
                case "version" when !string.IsNullOrEmpty(val):
                    pkg.Version = val;
                    break;
                case "author" when !string.IsNullOrEmpty(val):
                    pkg.Author = val;
                    break;
                case "lotvprologue":
                    pkg.HasLotvPrologue = val.Equals("yes", StringComparison.OrdinalIgnoreCase)
                                         || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }

        PopulateEntryStats(pkg, entryPaths);
        if (pkg.Campaign == CampaignType.Unknown)
        {
            pkg.Campaign = InferCampaignFromPaths(entryPaths);
        }

        return pkg;
    }

    private static CampaignPackage? BuildStandardPackage(
        string sourcePath,
        bool isDirectory,
        long sizeBytes,
        DateTime lastModified,
        List<string> entryPaths)
    {
        var mapCount = PayloadPathHelper.CountDistinctMapPayloads(entryPaths);
        if (mapCount == 0)
        {
            var modPkg = new CampaignPackage
            {
                Id = sourcePath,
                Title = CleanTitleFromPath(sourcePath),
                Author = "Mod 补丁包",
                Version = "-",
                Format = PackageFormat.Standard,
                Kind = PackageKind.ModPatch,
                SourcePath = sourcePath,
                IsDirectory = isDirectory,
                SizeBytes = sizeBytes,
                LastModified = lastModified,
                Campaign = CampaignType.Unknown
            };
            PopulateEntryStats(modPkg, entryPaths);
            return modPkg.ModDependencies.Count > 0 ? modPkg : null;
        }

        var title = CleanTitleFromPath(sourcePath);
        var inferredCampaign = InferCampaignFromPaths(entryPaths);
        if (inferredCampaign == CampaignType.Unknown)
        {
            inferredCampaign = InferCampaignFromName(title);
        }

        if (PayloadPathHelper.TryDetectLauncherLayout(
                entryPaths,
                IsCanonicalCampaignMapName,
                out var mapsSubdir,
                out var launcherMapRel,
                out var mapCandidates))
        {
            var launcherPkg = new CampaignPackage
            {
                Id = sourcePath,
                Title = title,
                Author = "SC2Switcher 独立地图",
                Version = "-",
                Format = PackageFormat.Standard,
                Kind = PackageKind.LauncherCampaign,
                SourcePath = sourcePath,
                IsDirectory = isDirectory,
                SizeBytes = sizeBytes,
                LastModified = lastModified,
                Campaign = inferredCampaign,
                MapsSubdir = mapsSubdir,
                LauncherMapRelativePath = launcherMapRel,
                SwitcherMapCandidates = mapCandidates
            };
            PopulateEntryStats(launcherPkg, entryPaths);
            return launcherPkg;
        }

        // Loose non-canonical .SC2Map(s) with no Maps/campaign/ folder and no inferred official campaign
        // (e.g. standalone preview/test maps like 净化者建筑模型库.zip): keep them isolated under CustomCampaigns/.
        if (inferredCampaign == CampaignType.Unknown &&
            !entryPaths.Any(p => p.Contains("Maps/campaign/", StringComparison.OrdinalIgnoreCase)))
        {
            var customSubdir = PayloadPathHelper.BuildCustomCampaignsSubdir(title);
            var looseCandidates = PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths)
                .Select(p => $"{customSubdir}/{Path.GetFileName(p)}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (looseCandidates.Count > 0)
            {
                var loosePkg = new CampaignPackage
                {
                    Id = sourcePath,
                    Title = title,
                    Author = "SC2Switcher 独立地图",
                    Version = "-",
                    Format = PackageFormat.Standard,
                    Kind = PackageKind.LauncherCampaign,
                    SourcePath = sourcePath,
                    IsDirectory = isDirectory,
                    SizeBytes = sizeBytes,
                    LastModified = lastModified,
                    Campaign = CampaignType.Unknown,
                    MapsSubdir = customSubdir,
                    LauncherMapRelativePath = looseCandidates[0],
                    SwitcherMapCandidates = looseCandidates
                };
                PopulateEntryStats(loosePkg, entryPaths);
                return loosePkg;
            }
        }

        var pkg = new CampaignPackage
        {
            Id = sourcePath,
            Title = title,
            Author = "非 CCM 标准包",
            Version = "-",
            Format = PackageFormat.Standard,
            Kind = PackageKind.Campaign,
            SourcePath = sourcePath,
            IsDirectory = isDirectory,
            SizeBytes = sizeBytes,
            LastModified = lastModified,
            Campaign = inferredCampaign
        };

        PopulateEntryStats(pkg, entryPaths);
        return pkg;
    }

    private static void PopulateEntryStats(CampaignPackage pkg, List<string> entryPaths)
    {
        pkg.MapCount = PayloadPathHelper.CountDistinctMapPayloads(entryPaths);
        pkg.HasLotvPrologue = pkg.HasLotvPrologue || entryPaths.Any(p =>
            p.Contains("voidprologue", StringComparison.OrdinalIgnoreCase) ||
            p.Contains("lotvprologue", StringComparison.OrdinalIgnoreCase));

        var modNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in entryPaths)
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in segments)
            {
                if (seg.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
                {
                    modNames.Add(seg);
                    break;
                }
            }
        }

        pkg.ModDependencies.AddRange(modNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
    }

    public static CampaignType InferCampaignFromPaths(IEnumerable<string> entryPaths)
    {
        var mapPaths = PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths);

        if (mapPaths.Count == 0)
            return CampaignType.Unknown;

        // 1. Path-based detection (most accurate for non-CCM packages)
        if (mapPaths.Any(p => p.Contains("Maps/campaign/swarm/", StringComparison.OrdinalIgnoreCase) ||
                              p.Contains("/swarm/", StringComparison.OrdinalIgnoreCase)))
            return CampaignType.HotS;

        if (mapPaths.Any(p => p.Contains("Maps/campaign/void/", StringComparison.OrdinalIgnoreCase) ||
                              p.Contains("Maps/campaign/voidprologue/", StringComparison.OrdinalIgnoreCase) ||
                              p.Contains("/void/", StringComparison.OrdinalIgnoreCase)))
            return CampaignType.LotV;

        if (mapPaths.Any(p => p.Contains("Maps/campaign/nova/", StringComparison.OrdinalIgnoreCase) ||
                              p.Contains("/nova/", StringComparison.OrdinalIgnoreCase)))
            return CampaignType.NCO;

        if (mapPaths.Any(p => Regex.IsMatch(p, @"(^|/)Maps/campaign/[^/]+\.SC2Map$", RegexOptions.IgnoreCase)))
            return CampaignType.WoL;

        // 2. Fallback: StarCraft II canonical map filename prefixes
        foreach (var p in mapPaths)
        {
            var name = Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
            var canonical = InferCampaignFromCanonicalMapName(name);
            if (canonical != CampaignType.Unknown)
                return canonical;
        }

        // 3. Fallback: Launcher / race-swap campaign folder & map naming conventions
        foreach (var p in mapPaths)
        {
            var lowerPath = p.ToLowerInvariant();
            if (lowerPath.Contains("wingsofliberty") || lowerPath.Contains("wolpe") || lowerPath.Contains("wolze") || lowerPath.Contains("wolte"))
                return CampaignType.WoL;
            if (lowerPath.Contains("heartoftheswarm") || lowerPath.Contains("hotste") || lowerPath.Contains("hotspe"))
                return CampaignType.HotS;
            if (lowerPath.Contains("legacyofthevoid") || lowerPath.Contains("lotvte") || lowerPath.Contains("lotvze") || lowerPath.Contains("lotvpe"))
                return CampaignType.LotV;
            if (lowerPath.Contains("covertops") || Regex.IsMatch(Path.GetFileNameWithoutExtension(lowerPath), @"^(?:launcher)?[kp]co\d*$"))
                return CampaignType.NCO;
        }

        return CampaignType.Unknown;
    }

    private static bool IsCanonicalCampaignMapName(string mapNameWithoutExtension) =>
        InferCampaignFromCanonicalMapName(mapNameWithoutExtension.ToLowerInvariant()) != CampaignType.Unknown;

    private static CampaignType InferCampaignFromCanonicalMapName(string lowerName)
    {
        if (lowerName.StartsWith("nova")) return CampaignType.NCO;
        if (lowerName.StartsWith("zchar") || lowerName.StartsWith("zexpedition") || lowerName.StartsWith("zevolution") ||
            lowerName.StartsWith("zhybrid") || lowerName.StartsWith("zkorhal") || lowerName.StartsWith("zlab") ||
            lowerName.StartsWith("zspace") || lowerName.StartsWith("zzerus"))
            return CampaignType.HotS;
        if (lowerName.StartsWith("paiur") || lowerName.StartsWith("pkorhal") || lowerName.StartsWith("pmoebius") ||
            lowerName.StartsWith("ppurifier") || lowerName.StartsWith("pshakuras") || lowerName.StartsWith("ptaldarim") ||
            lowerName.StartsWith("pulnar") || lowerName.StartsWith("pprologue"))
            return CampaignType.LotV;
        if (lowerName.StartsWith("thanson") || lowerName.StartsWith("thorner") || lowerName.StartsWith("traynor") ||
            lowerName.StartsWith("ttosh") || lowerName.StartsWith("ttychus") || lowerName.StartsWith("tvalerian") ||
            lowerName.StartsWith("tzeratul"))
            return CampaignType.WoL;
        return CampaignType.Unknown;
    }

    public static CampaignType InferCampaignFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return CampaignType.Unknown;

        var lower = name.ToLowerInvariant();
        if (lower.Contains("自由之翼") || Regex.IsMatch(lower, @"\bwol\b") || lower.Contains("wings of liberty"))
            return CampaignType.WoL;
        if (lower.Contains("虫群之心") || Regex.IsMatch(lower, @"\bhots\b") || lower.Contains("heart of the swarm"))
            return CampaignType.HotS;
        if (lower.Contains("虚空之遗") || Regex.IsMatch(lower, @"\blotv\b") || lower.Contains("legacy of the void"))
            return CampaignType.LotV;
        if (lower.Contains("诺娃") || lower.Contains("隐秘行动") || Regex.IsMatch(lower, @"\bnco\b") || lower.Contains("nova covert") || lower.Contains("covert ops"))
            return CampaignType.NCO;

        return CampaignType.Unknown;
    }

    private static string CleanTitleFromPath(string path)
    {
        var raw = Directory.Exists(path)
            ? Path.GetFileName(path)
            : Path.GetFileNameWithoutExtension(path);

        var cleaned = SuffixTagRegex().Replace(raw, "").Trim();
        return string.IsNullOrEmpty(cleaned) ? raw : cleaned;
    }

    private static void ApplyOverride(CampaignPackage pkg, IReadOnlyDictionary<string, PackageOverride>? overrides)
    {
        if (overrides == null || !overrides.TryGetValue(pkg.Id, out var ov))
            return;

        if (!string.IsNullOrWhiteSpace(ov.Title)) pkg.Title = ov.Title;
        if (!string.IsNullOrWhiteSpace(ov.Author)) pkg.Author = ov.Author;
        if (!string.IsNullOrWhiteSpace(ov.Version)) pkg.Version = ov.Version;
        if (!string.IsNullOrWhiteSpace(ov.Description)) pkg.Description = ov.Description;
        if (ov.Campaign.HasValue && ov.Campaign.Value != CampaignType.Unknown)
            pkg.Campaign = ov.Campaign.Value;
    }
}
