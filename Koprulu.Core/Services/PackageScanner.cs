using System.Collections.Concurrent;
using System.Diagnostics;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed record ScanSummary(int TotalPackages, int CacheHits, int CacheMisses, long ElapsedMs);

public sealed class PackageScanner
{
    public static readonly string[] SupportedArchiveExtensions = [".zip", ".7z", ".rar"];

    private readonly ScanCacheStore _cacheStore;
    private readonly ISevenZipService _sevenZip;

    public ScanSummary? LastScanSummary { get; private set; }

    public PackageScanner(string? cacheFilePath = null, ISevenZipService? sevenZipService = null)
    {
        _cacheStore = new ScanCacheStore(cacheFilePath);
        _sevenZip = sevenZipService ?? new SevenZipClient();
    }

    public static bool IsSupportedArchive(string path) =>
        ArchiveVolumeHelper.IsSupportedArchivePath(path);

    public static bool IsSupportedPackageFile(string path) =>
        IsSupportedArchive(path)
        || path.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase);

    public async Task<List<CampaignPackage>> ScanAsync(
        IEnumerable<string> libraryPaths,
        IReadOnlyDictionary<string, PackageOverride>? overrides = null,
        CancellationToken ct = default)
    {
        var roots = libraryPaths.ToList();
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            _cacheStore.EnsureLoaded();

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
                var pkg = ArchiveInspector.InspectDirectory(dirPath);
                if (pkg != null) results.Add(pkg);
            }

            foreach (var modPath in standaloneModTargets)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(ArchiveInspector.InspectStandaloneModFile(modPath));
            }

            foreach (var mapPath in standaloneMapTargets)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(ArchiveInspector.InspectStandaloneMapFile(mapPath));
            }

            var cacheMisses = new List<(string Path, long SizeBytes, long LastWriteUtcTicks)>();
            int cacheHits = 0;

            foreach (var archivePath in archiveTargets)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(archivePath)) continue;

                var (size, mtimeTicks) = ArchiveVolumeHelper.GetArchiveVolumeStats(archivePath);

                if (_cacheStore.TryGetPackage(archivePath, size, mtimeTicks, out var cachedPkg) && cachedPkg != null)
                {
                    results.Add(cachedPkg);
                    cacheHits++;
                }
                else
                {
                    cacheMisses.Add((archivePath, size, mtimeTicks));
                }
            }

            var inspectedEntries = new ConcurrentBag<(string Path, long LastWriteUtcTicks, CampaignPackage? Package)>();
            if (cacheMisses.Count > 0)
            {
                int maxParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4);

                Parallel.ForEach(
                    cacheMisses,
                    new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = ct },
                    item =>
                    {
                        var pkg = ArchiveInspector.InspectArchive(item.Path, _sevenZip, ct);
                        inspectedEntries.Add((item.Path, item.LastWriteUtcTicks, pkg));
                    });

                foreach (var entry in inspectedEntries)
                {
                    if (entry.Package != null)
                        results.Add(entry.Package);
                }
            }

            _cacheStore.UpdateAndSave(inspectedEntries);

            foreach (var pkg in results)
            {
                CampaignClassifier.ApplyOverride(pkg, overrides);
            }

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

    internal static void CollectScanTargets(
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
                directoryTargets.Add(directoryPath);
            return;
        }

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directoryPath, "*", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException) { return; }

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

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(directoryPath, "*", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException) { return; }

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
            if (File.Exists(Path.Combine(dirPath, "metadata.txt")) ||
                File.Exists(Path.Combine(dirPath, "miyin-patch.json")) ||
                File.Exists(Path.Combine(dirPath, "miyin-patch-aggregate.json")))
            {
                return true;
            }

            var metaJsonPath = Path.Combine(dirPath, "metadata.json");
            if (File.Exists(metaJsonPath) &&
                MetadataParser.TryParseMiyinMetadataJson(MetadataParser.DecodeTextSmart(File.ReadAllBytes(metaJsonPath))) != null)
            {
                return true;
            }

            var pkgJsonPath = Path.Combine(dirPath, "package.json");
            if (File.Exists(pkgJsonPath) &&
                MetadataParser.TryParseCompanionManifestJson(MetadataParser.DecodeTextSmart(File.ReadAllBytes(pkgJsonPath))) != null)
            {
                return true;
            }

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

            bool hasDirectMaps = Directory.EnumerateFileSystemEntries(dirPath, "*.SC2Map", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Any();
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
        ArchiveInspector.InspectArchive(archivePath, new SevenZipClient(), ct);

    public static CampaignPackage? InspectArchive(
        string archivePath,
        ISevenZipService sevenZip,
        CancellationToken ct = default) =>
        ArchiveInspector.InspectArchive(archivePath, sevenZip, ct);

    public static CampaignPackage? InspectDirectory(string dirPath) =>
        ArchiveInspector.InspectDirectory(dirPath);

    public static CampaignPackage InspectStandaloneMapFile(string mapFilePath) =>
        ArchiveInspector.InspectStandaloneMapFile(mapFilePath);

    public static CampaignPackage InspectStandaloneModFile(string modFilePath) =>
        ArchiveInspector.InspectStandaloneModFile(modFilePath);

    public static CampaignType InferCampaignFromPaths(IEnumerable<string> entryPaths) =>
        CampaignClassifier.InferCampaignFromPaths(entryPaths);

    public static CampaignType InferCampaignFromName(string name) =>
        CampaignClassifier.InferCampaignFromName(name);
}
