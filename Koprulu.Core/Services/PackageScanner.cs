using System.IO.Compression;
using System.Text.RegularExpressions;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed partial class PackageScanner
{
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

                // 1. Scan all .zip archives recursively
                foreach (var zipPath in Directory.EnumerateFiles(root, "*.zip", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seenPaths.Add(zipPath))
                        continue;

                    var pkg = InspectZip(zipPath);
                    if (pkg != null)
                    {
                        ApplyOverride(pkg, overrides);
                        results.Add(pkg);
                    }
                }

                // 2. Scan top-level unpacked folders (e.g., inside CustomCampaigns)
                foreach (var dirPath in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seenPaths.Add(dirPath))
                        continue;

                    var pkg = InspectDirectory(dirPath);
                    if (pkg != null)
                    {
                        ApplyOverride(pkg, overrides);
                        results.Add(pkg);
                    }
                }
            }

            // Deduplicate: if both a .zip archive and an unpacked folder have identical
            // (Title, Campaign, Format, MapCount), prefer the .zip archive.
            var deduped = results
                .GroupBy(p => (
                    Title: p.Title.Trim().ToLowerInvariant(),
                    p.Campaign,
                    p.Format,
                    p.MapCount))
                .Select(g => g.OrderBy(p => p.IsDirectory ? 1 : 0).First())
                .OrderBy(p => p.Campaign)
                .ThenBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return deduped;
        }, ct);
    }

    public static CampaignPackage? InspectZip(string zipPath)
    {
        try
        {
            var fileInfo = new FileInfo(zipPath);
            using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

            var entryNames = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => e.FullName.Replace('\\', '/'))
                .ToList();

            var metadataEntry = archive.Entries.FirstOrDefault(e =>
                e.Name.Equals("metadata.txt", StringComparison.OrdinalIgnoreCase));

            if (metadataEntry != null)
            {
                using var reader = new StreamReader(metadataEntry.Open());
                var metadataText = reader.ReadToEnd();
                return BuildCcmPackage(
                    sourcePath: zipPath,
                    isDirectory: false,
                    sizeBytes: fileInfo.Length,
                    lastModified: fileInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: entryNames);
            }

            return BuildStandardPackage(
                sourcePath: zipPath,
                isDirectory: false,
                sizeBytes: fileInfo.Length,
                lastModified: fileInfo.LastWriteTime,
                entryPaths: entryNames);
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
            var metadataFile = Directory.EnumerateFiles(dirPath, "metadata.txt", SearchOption.AllDirectories)
                .FirstOrDefault();

            var relativeEntries = Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dirPath, f).Replace('\\', '/'))
                .ToList();

            if (metadataFile != null)
            {
                var metadataText = File.ReadAllText(metadataFile);
                return BuildCcmPackage(
                    sourcePath: dirPath,
                    isDirectory: true,
                    sizeBytes: 0,
                    lastModified: dirInfo.LastWriteTime,
                    metadataText: metadataText,
                    entryPaths: relativeEntries);
            }

            // Only treat as a standard unpacked package if it actually contains .SC2Map files
            if (!relativeEntries.Any(p => p.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase)))
                return null;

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
        var mapCount = entryPaths.Count(p => p.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase));
        if (mapCount == 0)
            return null;

        var pkg = new CampaignPackage
        {
            Id = sourcePath,
            Title = CleanTitleFromPath(sourcePath),
            Author = "非 CCM 标准包",
            Version = "-",
            Description = "通过目录结构自动识别的非 CCM 战役包（保留原压缩包，不修改源文件）。",
            Format = PackageFormat.Standard,
            SourcePath = sourcePath,
            IsDirectory = isDirectory,
            SizeBytes = sizeBytes,
            LastModified = lastModified,
            Campaign = InferCampaignFromPaths(entryPaths)
        };

        PopulateEntryStats(pkg, entryPaths);
        return pkg;
    }

    private static void PopulateEntryStats(CampaignPackage pkg, List<string> entryPaths)
    {
        pkg.MapCount = entryPaths.Count(p => p.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase));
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
        var mapPaths = entryPaths
            .Where(p => p.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Replace('\\', '/'))
            .ToList();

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
            if (name.StartsWith("nova")) return CampaignType.NCO;
            if (name.StartsWith("zchar") || name.StartsWith("zexpedition") || name.StartsWith("zevolution") ||
                name.StartsWith("zhybrid") || name.StartsWith("zkorhal") || name.StartsWith("zlab") ||
                name.StartsWith("zspace") || name.StartsWith("zzerus"))
                return CampaignType.HotS;
            if (name.StartsWith("paiur") || name.StartsWith("pkorhal") || name.StartsWith("pmoebius") ||
                name.StartsWith("ppurifier") || name.StartsWith("pshakuras") || name.StartsWith("ptaldarim") ||
                name.StartsWith("pulnar") || name.StartsWith("pprologue"))
                return CampaignType.LotV;
            if (name.StartsWith("thanson") || name.StartsWith("thorner") || name.StartsWith("traynor") ||
                name.StartsWith("ttosh") || name.StartsWith("ttychus") || name.StartsWith("tvalerian") ||
                name.StartsWith("tzeratul"))
                return CampaignType.WoL;
        }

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
