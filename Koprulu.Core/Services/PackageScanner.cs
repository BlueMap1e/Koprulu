using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed record ScanSummary(int TotalPackages, int CacheHits, int CacheMisses, long ElapsedMs);

public sealed partial class PackageScanner
{
    private const int CacheSchemaVersion = 2;
    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _cacheFilePath;
    private readonly ISevenZipService _sevenZip;
    private readonly Lock _cacheLock = new();
    private Dictionary<string, CachedArchiveRecord> _archiveCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _cacheLoaded;

    public ScanSummary? LastScanSummary { get; private set; }

    public PackageScanner(string? cacheFilePath = null, ISevenZipService? sevenZipService = null)
    {
        _cacheFilePath = cacheFilePath;
        _sevenZip = sevenZipService ?? new SevenZipClient();
    }
    public static readonly string[] SupportedArchiveExtensions = [".zip", ".7z", ".rar"];

    public static bool IsSupportedArchive(string path) =>
        SupportedArchiveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedPackageFile(string path) =>
        IsSupportedArchive(path)
        || path.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\s*[\(（](?:非CCM|CCM)[\)）]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SuffixTagRegex();

    [GeneratedRegex(@"(^|/)Maps/campaign/[^/]+\.SC2Map$", RegexOptions.IgnoreCase)]
    private static partial Regex RootCampaignMapRegex();

    [GeneratedRegex(@"^(?:launcher)?[kp]co\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex LauncherCovertOpsMapRegex();

    [GeneratedRegex(@"\bwol\b", RegexOptions.IgnoreCase)]
    private static partial Regex WolWordRegex();

    [GeneratedRegex(@"\bhots\b", RegexOptions.IgnoreCase)]
    private static partial Regex HotsWordRegex();

    [GeneratedRegex(@"\blotv\b", RegexOptions.IgnoreCase)]
    private static partial Regex LotvWordRegex();

    [GeneratedRegex(@"\bnco\b", RegexOptions.IgnoreCase)]
    private static partial Regex NcoWordRegex();

    public async Task<List<CampaignPackage>> ScanAsync(
        IEnumerable<string> libraryPaths,
        IReadOnlyDictionary<string, PackageOverride>? overrides = null,
        CancellationToken ct = default)
    {
        var roots = libraryPaths.ToList();
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            EnsureCacheLoaded();

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directoryTargets = new List<string>();
            var standaloneModTargets = new List<string>();
            var standaloneMapTargets = new List<string>();
            var archiveTargets = new List<string>();

            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;

                CollectScanTargets(
                    root,
                    isRoot: true,
                    seenPaths,
                    directoryTargets,
                    standaloneModTargets,
                    standaloneMapTargets,
                    archiveTargets,
                    ct);
            }

            var results = new List<CampaignPackage>();
            foreach (var dirPath in directoryTargets)
            {
                ct.ThrowIfCancellationRequested();
                var pkg = InspectDirectory(dirPath);
                if (pkg != null) results.Add(pkg);
            }

            foreach (var modPath in standaloneModTargets)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(InspectStandaloneModFile(modPath));
            }

            foreach (var mapPath in standaloneMapTargets)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(InspectStandaloneMapFile(mapPath));
            }

            var cacheMisses = new List<(string Path, long SizeBytes, long LastWriteUtcTicks)>();
            int cacheHits = 0;

            lock (_cacheLock)
            {
                foreach (var archivePath in archiveTargets)
                {
                    ct.ThrowIfCancellationRequested();
                    var fi = new FileInfo(archivePath);
                    if (!fi.Exists) continue;

                    long size = fi.Length;
                    long mtimeTicks = fi.LastWriteTimeUtc.Ticks;

                    if (_archiveCache.TryGetValue(archivePath, out var cached) &&
                        cached.SizeBytes == size &&
                        cached.LastWriteTimeUtcTicks == mtimeTicks)
                    {
                        results.Add(cached.ToPackage());
                        cacheHits++;
                    }
                    else
                    {
                        cacheMisses.Add((archivePath, size, mtimeTicks));
                    }
                }
            }

            bool cacheDirty = false;
            if (cacheMisses.Count > 0)
            {
                var inspectedBag = new ConcurrentBag<(string Path, long SizeBytes, long LastWriteUtcTicks, CampaignPackage? Package)>();
                int maxParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4);

                Parallel.ForEach(
                    cacheMisses,
                    new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = ct },
                    item =>
                    {
                        var pkg = InspectArchive(item.Path, _sevenZip, ct);
                        inspectedBag.Add((item.Path, item.SizeBytes, item.LastWriteUtcTicks, pkg));
                    });

                lock (_cacheLock)
                {
                    foreach (var item in inspectedBag)
                    {
                        if (item.Package != null)
                        {
                            results.Add(item.Package);
                            _archiveCache[item.Path] = CachedArchiveRecord.FromPackage(item.Package, item.LastWriteUtcTicks);
                            cacheDirty = true;
                        }
                    }
                }
            }

            // Prune deleted archive files from cache and persist only if modified
            lock (_cacheLock)
            {
                var deletedKeys = _archiveCache.Keys.Where(p => !File.Exists(p)).ToList();
                if (deletedKeys.Count > 0)
                {
                    foreach (var key in deletedKeys)
                        _archiveCache.Remove(key);
                    cacheDirty = true;
                }

                if (cacheDirty)
                {
                    SaveCacheLocked();
                }
            }

            foreach (var pkg in results)
            {
                ApplyOverride(pkg, overrides);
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

            sw.Stop();
            LastScanSummary = new ScanSummary(deduped.Count, cacheHits, cacheMisses.Count, sw.ElapsedMilliseconds);
            return deduped;
        }, ct);
    }

    private static void CollectScanTargets(
        string directoryPath,
        bool isRoot,
        HashSet<string> seenPaths,
        List<string> directoryTargets,
        List<string> standaloneModTargets,
        List<string> standaloneMapTargets,
        List<string> archiveTargets,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!isRoot && IsUnpackedPackageDirectory(directoryPath))
        {
            if (seenPaths.Add(directoryPath))
            {
                directoryTargets.Add(directoryPath);
            }
            return;
        }

        // 1. Direct files in this folder: archives, standalone .SC2Mod, standalone .SC2Map
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directoryPath, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
        {
            return;
        }

        foreach (var filePath in files)
        {
            ct.ThrowIfCancellationRequested();
            if (PathSafety.IsReparsePoint(filePath))
                continue;

            if (IsSupportedArchive(filePath))
            {
                if (seenPaths.Add(filePath))
                    archiveTargets.Add(filePath);
            }
            else if (filePath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                if (seenPaths.Add(filePath))
                    standaloneModTargets.Add(filePath);
            }
            else if (filePath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            {
                if (seenPaths.Add(filePath))
                    standaloneMapTargets.Add(filePath);
            }
        }

        // 2. Child directories: either unpacked/component packages or nested grouping folders
        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(directoryPath, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
        {
            return;
        }

        foreach (var subDir in subDirs)
        {
            if (PathSafety.IsReparsePoint(subDir))
                continue;

            CollectScanTargets(
                subDir,
                isRoot: false,
                seenPaths,
                directoryTargets,
                standaloneModTargets,
                standaloneMapTargets,
                archiveTargets,
                ct);
        }
    }

    public static bool IsUnpackedPackageDirectory(string dirPath)
    {
        if (dirPath.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase) ||
            dirPath.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            if (File.Exists(Path.Combine(dirPath, "metadata.txt")))
                return true;

            var mapsDir = Path.Combine(dirPath, "Maps");
            if (Directory.Exists(mapsDir) &&
                !PathSafety.IsReparsePoint(mapsDir) &&
                ContainsPayloadAndNoArchives(mapsDir, ".SC2Map"))
            {
                return true;
            }

            var modsDir = Path.Combine(dirPath, "Mods");
            if (Directory.Exists(modsDir) &&
                !PathSafety.IsReparsePoint(modsDir) &&
                ContainsPayloadAndNoArchives(modsDir, ".SC2Mod"))
            {
                return true;
            }

            bool hasDirectMaps = Directory.EnumerateFiles(dirPath, "*.SC2Map", SearchOption.TopDirectoryOnly).Any();
            if (hasDirectMaps)
            {
                bool containsArchives = PathSafety.EnumerateFilesSkippingReparsePoints(dirPath)
                    .Any(IsSupportedArchive);
                if (!containsArchives)
                    return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
        {
            return false;
        }

        return false;
    }

    private static bool ContainsPayloadAndNoArchives(string rootDir, string payloadExtension)
    {
        bool hasPayload = false;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(rootDir, "*", options))
            {
                if (IsSupportedArchive(entry))
                    return false;

                if (entry.EndsWith(payloadExtension, StringComparison.OrdinalIgnoreCase))
                    hasPayload = true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
        {
            return false;
        }

        return hasPayload;
    }

    public static CampaignPackage? InspectArchive(string archivePath, CancellationToken ct = default) =>
        InspectArchive(archivePath, new SevenZipClient(), ct);

    public static CampaignPackage? InspectArchive(
        string archivePath,
        ISevenZipService sevenZip,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var fileInfo = new FileInfo(archivePath);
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
                pkg = BuildCcmPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: fileInfo.Length,
                    lastModified: fileInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: entryNames);
            }
            else if (isMetadataEncrypted)
            {
                pkg = BuildCcmPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: fileInfo.Length,
                    lastModified: fileInfo.LastWriteTime,
                    metadataText: string.Empty,
                    entryPaths: entryNames);
                pkg.IsMetadataEncrypted = true;
                pkg.Author = "加密 CCM 包";
                pkg.Description = "该 CCM 压缩包内容已加密，安装解密后将自动补全完整元数据。";
                if (pkg.Campaign == CampaignType.Unknown)
                    pkg.Campaign = InferCampaignFromName(pkg.Title);
            }
            else
            {
                pkg = BuildStandardPackage(
                    sourcePath: archivePath,
                    isDirectory: false,
                    sizeBytes: fileInfo.Length,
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
            // Header-encrypted archive without a matching filename password: mark as EncryptedPending so deployment decrypts & re-classifies first.
            var fileInfo = new FileInfo(archivePath);
            var title = CleanTitleFromPath(archivePath);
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

    public static CampaignPackage? InspectDirectory(string dirPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            var relativeEntries = PathSafety.EnumerateFilesSkippingReparsePoints(dirPath)
                .Select(f => Path.GetRelativePath(dirPath, f).Replace('\\', '/'))
                .ToList();

            var metadataRel = PayloadPathHelper.FindPackageMetadataPath(relativeEntries);
            if (metadataRel != null)
            {
                var metadataText = MetadataParser.DecodeTextSmart(File.ReadAllBytes(Path.Combine(dirPath, metadataRel.Replace('/', Path.DirectorySeparatorChar))));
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
        var meta = MetadataParser.ParseCcmMetadata(metadataText);
        var pkg = new CampaignPackage
        {
            Id = sourcePath,
            Title = !string.IsNullOrEmpty(meta.Title) ? meta.Title : CleanTitleFromPath(sourcePath),
            Author = !string.IsNullOrEmpty(meta.Author) ? meta.Author : "未知",
            Version = !string.IsNullOrEmpty(meta.Version) ? meta.Version : "-",
            Description = meta.Description ?? string.Empty,
            Campaign = meta.Campaign,
            HasLotvPrologue = meta.HasLotvPrologue,
            Format = PackageFormat.Ccm,
            SourcePath = sourcePath,
            IsDirectory = isDirectory,
            SizeBytes = sizeBytes,
            LastModified = lastModified
        };

        var mapPaths = PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths);
        PopulateEntryStats(pkg, entryPaths, mapPaths.Count);
        if (pkg.Campaign == CampaignType.Unknown)
        {
            pkg.Campaign = InferCampaignFromMapPaths(mapPaths);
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
        var mapPaths = PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths);
        if (mapPaths.Count == 0)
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
            PopulateEntryStats(modPkg, entryPaths, 0);
            return modPkg.ModDependencies.Count > 0 ? modPkg : null;
        }

        var title = CleanTitleFromPath(sourcePath);
        var inferredCampaign = InferCampaignFromMapPaths(mapPaths);
        if (inferredCampaign == CampaignType.Unknown)
        {
            inferredCampaign = InferCampaignFromName(title);
        }

        if (PayloadPathHelper.TryDetectLauncherLayout(
                entryPaths,
                mapPaths,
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
            PopulateEntryStats(launcherPkg, entryPaths, mapPaths.Count);
            return launcherPkg;
        }

        // Loose non-canonical .SC2Map(s) with no Maps/campaign/ folder and no inferred official campaign
        // (e.g. standalone preview/test maps like 净化者建筑模型库.zip): keep them isolated under CustomCampaigns/.
        if (inferredCampaign == CampaignType.Unknown &&
            !entryPaths.Any(p => p.Contains("Maps/campaign/", StringComparison.OrdinalIgnoreCase)))
        {
            var customSubdir = PayloadPathHelper.BuildCustomCampaignsSubdir(title);
            var looseCandidates = mapPaths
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
                PopulateEntryStats(loosePkg, entryPaths, mapPaths.Count);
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

        PopulateEntryStats(pkg, entryPaths, mapPaths.Count);
        return pkg;
    }

    private static void PopulateEntryStats(CampaignPackage pkg, List<string> entryPaths, int mapCount)
    {
        pkg.MapCount = mapCount;
        pkg.HasLotvPrologue = pkg.HasLotvPrologue || entryPaths.Any(p =>
            p.Contains("voidprologue", StringComparison.OrdinalIgnoreCase) ||
            p.Contains("lotvprologue", StringComparison.OrdinalIgnoreCase));

        var modNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in entryPaths)
        {
            var normalized = PayloadPathHelper.Normalize(path);
            if (TryExtractModsSubpath(normalized, out var modRel))
            {
                if (PayloadPathHelper.TryExtractPayloadSegment(modRel, ".SC2Mod", out var modRoot, out _, out _))
                {
                    modNames.Add(modRoot.Replace('/', Path.DirectorySeparatorChar));
                }
            }
            else if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var modPayloadRel, out _) &&
                     PayloadPathHelper.TryExtractPayloadSegment(modPayloadRel, ".SC2Mod", out var rootOnly, out _, out _))
            {
                modNames.Add(rootOnly.Replace('/', Path.DirectorySeparatorChar));
            }
        }

        pkg.ModDependencies.AddRange(modNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
    }

    private static bool TryExtractModsSubpath(string normalized, out string remainder)
    {
        if (normalized.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase))
        {
            remainder = normalized["Mods/".Length..];
            return !string.IsNullOrEmpty(remainder);
        }

        var idx = normalized.IndexOf("/Mods/", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            remainder = normalized[(idx + "/Mods/".Length)..];
            return !string.IsNullOrEmpty(remainder);
        }

        remainder = string.Empty;
        return false;
    }

    public static CampaignType InferCampaignFromPaths(IEnumerable<string> entryPaths) =>
        InferCampaignFromMapPaths(PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths));

    private static CampaignType InferCampaignFromMapPaths(IReadOnlyList<string> mapPaths)
    {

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

        if (mapPaths.Any(p => RootCampaignMapRegex().IsMatch(p)))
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
            if (lowerPath.Contains("covertops") || LauncherCovertOpsMapRegex().IsMatch(Path.GetFileNameWithoutExtension(lowerPath)))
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
        if (lower.Contains("自由之翼") || WolWordRegex().IsMatch(lower) || lower.Contains("wings of liberty"))
            return CampaignType.WoL;
        if (lower.Contains("虫群之心") || HotsWordRegex().IsMatch(lower) || lower.Contains("heart of the swarm"))
            return CampaignType.HotS;
        if (lower.Contains("虚空之遗") || LotvWordRegex().IsMatch(lower) || lower.Contains("legacy of the void"))
            return CampaignType.LotV;
        if (lower.Contains("诺娃") || lower.Contains("隐秘行动") || NcoWordRegex().IsMatch(lower) || lower.Contains("nova covert") || lower.Contains("covert ops"))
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

    private void EnsureCacheLoaded()
    {
        lock (_cacheLock)
        {
            if (_cacheLoaded)
                return;

            _cacheLoaded = true;
            if (string.IsNullOrWhiteSpace(_cacheFilePath) || !File.Exists(_cacheFilePath))
                return;

            try
            {
                var json = File.ReadAllText(_cacheFilePath);
                var store = JsonSerializer.Deserialize<CachedArchiveStore>(json, CacheJsonOptions);
                if (store != null && store.SchemaVersion == CacheSchemaVersion && store.Entries != null)
                {
                    _archiveCache = new Dictionary<string, CachedArchiveRecord>(
                        store.Entries, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch
            {
                _archiveCache = new Dictionary<string, CachedArchiveRecord>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private void SaveCacheLocked()
    {
        if (string.IsNullOrWhiteSpace(_cacheFilePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var store = new CachedArchiveStore
            {
                SchemaVersion = CacheSchemaVersion,
                Entries = _archiveCache
            };
            var json = JsonSerializer.Serialize(store, CacheJsonOptions);
            AtomicFileWriter.WriteAllTextAtomic(_cacheFilePath, json, Encoding.UTF8);
        }
        catch
        {
            // Cache persistence failure must never break library scanning.
        }
    }

    private sealed class CachedArchiveStore
    {
        public int SchemaVersion { get; set; }
        public Dictionary<string, CachedArchiveRecord>? Entries { get; set; }
    }

    private sealed class CachedArchiveRecord
    {
        public string SourcePath { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public long LastWriteTimeUtcTicks { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Author { get; set; } = "未知";
        public string Version { get; set; } = "-";
        public string Description { get; set; } = string.Empty;
        public CampaignType Campaign { get; set; }
        public PackageFormat Format { get; set; }
        public PackageKind Kind { get; set; }
        public bool HasLotvPrologue { get; set; }
        public int MapCount { get; set; }
        public string? MapsSubdir { get; set; }
        public string? LauncherMapRelativePath { get; set; }
        public List<string> SwitcherMapCandidates { get; set; } = [];
        public List<string> ModDependencies { get; set; } = [];
        public bool IsEncrypted { get; set; }
        public bool IsMetadataEncrypted { get; set; }
        public long LastModifiedUtcTicks { get; set; }

        public static CachedArchiveRecord FromPackage(CampaignPackage pkg, long lastWriteUtcTicks) => new()
        {
            SourcePath = pkg.SourcePath,
            SizeBytes = pkg.SizeBytes,
            LastWriteTimeUtcTicks = lastWriteUtcTicks,
            Title = pkg.Title,
            Author = pkg.Author,
            Version = pkg.Version,
            Description = pkg.Description,
            Campaign = pkg.Campaign,
            Format = pkg.Format,
            Kind = pkg.Kind,
            HasLotvPrologue = pkg.HasLotvPrologue,
            MapCount = pkg.MapCount,
            MapsSubdir = pkg.MapsSubdir,
            LauncherMapRelativePath = pkg.LauncherMapRelativePath,
            SwitcherMapCandidates = [.. pkg.SwitcherMapCandidates],
            ModDependencies = [.. pkg.ModDependencies],
            IsEncrypted = pkg.IsEncrypted,
            IsMetadataEncrypted = pkg.IsMetadataEncrypted,
            LastModifiedUtcTicks = pkg.LastModified.ToUniversalTime().Ticks
        };

        public CampaignPackage ToPackage() => new()
        {
            Id = SourcePath,
            Title = Title,
            Author = Author,
            Version = Version,
            Description = Description,
            Campaign = Campaign,
            Format = Format,
            Kind = Kind,
            SourcePath = SourcePath,
            IsDirectory = false,
            HasLotvPrologue = HasLotvPrologue,
            MapCount = MapCount,
            MapsSubdir = MapsSubdir,
            LauncherMapRelativePath = LauncherMapRelativePath,
            SwitcherMapCandidates = [.. SwitcherMapCandidates],
            ModDependencies = [.. ModDependencies],
            IsEncrypted = IsEncrypted,
            IsMetadataEncrypted = IsMetadataEncrypted,
            SuggestedPassword = IsEncrypted ? SevenZipClient.GuessPasswordFromFileName(SourcePath) : null,
            SizeBytes = SizeBytes,
            LastModified = new DateTime(LastModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime()
        };
    }
}
