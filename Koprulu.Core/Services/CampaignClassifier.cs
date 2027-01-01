using System.Text.RegularExpressions;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static partial class CampaignClassifier
{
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

    public static CampaignPackage BuildCcmPackage(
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

    public static CampaignPackage? BuildStandardPackage(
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

    public static CampaignPackage BuildExternalManagedPackage(
        string sourcePath,
        bool isDirectory,
        long sizeBytes,
        DateTime lastModified,
        ExternalProtocolMetadata externalMeta,
        List<string> entryPaths)
    {
        var mapPaths = PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths);
        var pkg = new CampaignPackage
        {
            Id = sourcePath,
            Title = !string.IsNullOrWhiteSpace(externalMeta.Title) ? externalMeta.Title : CleanTitleFromPath(sourcePath),
            Author = !string.IsNullOrWhiteSpace(externalMeta.Author) ? externalMeta.Author : externalMeta.BadgeLabel,
            Version = !string.IsNullOrWhiteSpace(externalMeta.Version) ? externalMeta.Version : "-",
            Description = externalMeta.Description ?? string.Empty,
            Campaign = externalMeta.Campaign,
            Format = PackageFormat.Standard,
            Kind = PackageKind.ExternalManaged,
            ExternalBadgeLabel = externalMeta.BadgeLabel,
            ExternalManagementNotice = externalMeta.Notice,
            SourcePath = sourcePath,
            IsDirectory = isDirectory,
            SizeBytes = sizeBytes,
            LastModified = lastModified
        };

        PopulateEntryStats(pkg, entryPaths, mapPaths.Count);
        return pkg;
    }

    public static void PopulateEntryStats(CampaignPackage pkg, List<string> entryPaths, int mapCount)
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

    public static CampaignType InferCampaignFromPaths(IEnumerable<string> entryPaths) =>
        InferCampaignFromMapPaths(PayloadPathHelper.ExtractDistinctMapPayloadPaths(entryPaths));

    public static CampaignType InferCampaignFromMapPaths(IReadOnlyList<string> mapPaths)
    {
        if (mapPaths.Count == 0)
            return CampaignType.Unknown;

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

        foreach (var p in mapPaths)
        {
            var name = Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
            var canonical = InferCampaignFromCanonicalMapName(name);
            if (canonical != CampaignType.Unknown)
                return canonical;
        }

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

    public static string CleanTitleFromPath(string path)
    {
        var raw = Directory.Exists(path)
            ? Path.GetFileName(path)
            : ArchiveVolumeHelper.GetArchiveBaseNameWithoutExtension(path);

        return CleanTitleFromFileName(raw);
    }

    public static string CleanTitleFromFileName(string raw)
    {
        var cleaned = SuffixTagRegex().Replace(raw, "").Trim();
        return string.IsNullOrEmpty(cleaned) ? raw : cleaned;
    }

    public static void ApplyOverride(CampaignPackage pkg, IReadOnlyDictionary<string, PackageOverride>? overrides)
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
}
