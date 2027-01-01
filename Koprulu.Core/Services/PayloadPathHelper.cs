namespace Koprulu.Core.Services;

internal static class PayloadPathHelper
{
    public static string Normalize(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    /// <summary>
    /// Returns true if any parent directory segment ends with .SC2Map or .SC2Mod
    /// (meaning the file lives inside an expanded SC2 map/mod directory tree).
    /// </summary>
    public static bool IsInsidePayloadTree(string normalizedPath)
    {
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase) ||
                segments[i].EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static string? FindPackageMetadataPath(IEnumerable<string> normalizedPaths)
    {
        return FindMarkerFilePath(normalizedPaths, ["metadata.txt"], maxDepth: int.MaxValue);
    }

    public static string? FindMarkerFilePath(
        IEnumerable<string> normalizedPaths,
        IReadOnlyCollection<string> candidateFileNames,
        int maxDepth = 1)
    {
        return normalizedPaths
            .Where(p =>
            {
                var fileName = Path.GetFileName(p);
                if (!candidateFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                    return false;
                if (IsInsidePayloadTree(p))
                    return false;
                return p.Count(c => c == '/') <= maxDepth;
            })
            .OrderBy(p => p.Count(c => c == '/'))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static bool TryExtractPayloadSegment(
        string normalizedPath,
        string extension,
        out string payloadRoot,
        out string relativeFromPayload,
        out string payloadName)
    {
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                payloadName = segments[i];
                payloadRoot = string.Join('/', segments.Take(i + 1));
                relativeFromPayload = string.Join('/', segments.Skip(i));
                return true;
            }
        }

        payloadRoot = string.Empty;
        relativeFromPayload = string.Empty;
        payloadName = string.Empty;
        return false;
    }

    public static int CountDistinctMapPayloads(IEnumerable<string> normalizedPaths)
    {
        var mapRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in normalizedPaths)
        {
            if (TryExtractPayloadSegment(path, ".SC2Map", out var root, out _, out _))
            {
                mapRoots.Add(root);
            }
        }
        return mapRoots.Count;
    }

    public static List<string> ExtractDistinctMapPayloadPaths(IEnumerable<string> normalizedPaths)
    {
        var mapRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in normalizedPaths)
        {
            if (TryExtractPayloadSegment(path, ".SC2Map", out var root, out _, out _))
            {
                mapRoots.Add(root);
            }
        }
        return [.. mapRoots];
    }

    /// <summary>
    /// Detects non-campaign <c>Maps/&lt;subdir&gt;/</c> launcher campaign layouts (e.g., Synergy race-swap packs)
    /// and selects the primary subdir and entry <c>.SC2Map</c> relative to <c>Maps/</c>.
    /// </summary>
    public static bool TryDetectLauncherLayout(
        IEnumerable<string> normalizedPaths,
        Func<string, bool> isCanonicalCampaignMapName,
        out string mapsSubdir,
        out string launcherMapRelativePath,
        out List<string> mapCandidates)
    {
        var pathList = normalizedPaths as IReadOnlyCollection<string> ?? [.. normalizedPaths];
        var mapRoots = ExtractDistinctMapPayloadPaths(pathList);
        return TryDetectLauncherLayout(
            pathList,
            mapRoots,
            isCanonicalCampaignMapName,
            out mapsSubdir,
            out launcherMapRelativePath,
            out mapCandidates);
    }

    public static bool TryDetectLauncherLayout(
        IReadOnlyCollection<string> pathList,
        IReadOnlyList<string> mapRoots,
        Func<string, bool> isCanonicalCampaignMapName,
        out string mapsSubdir,
        out string launcherMapRelativePath,
        out List<string> mapCandidates)
    {
        mapsSubdir = string.Empty;
        launcherMapRelativePath = string.Empty;
        mapCandidates = [];

        if (mapRoots.Count == 0)
            return false;

        // If any map lives under Maps/campaign/, treat as a standard campaign replacement package.
        if (mapRoots.Any(p => ContainsMapsSubdir(p, "campaign")))
            return false;

        var mapsBySubdir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapRoot in mapRoots)
        {
            if (!TryGetRelativePathUnderMaps(mapRoot, out var subdir, out var relUnderMaps))
                continue;

            if (subdir.Equals("campaign", StringComparison.OrdinalIgnoreCase) ||
                subdir.Equals("CustomCampaigns", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!mapsBySubdir.TryGetValue(subdir, out var list))
            {
                list = [];
                mapsBySubdir[subdir] = list;
            }
            list.Add(relUnderMaps);
        }

        if (mapsBySubdir.Count == 0)
            return false;

        bool hasMapCache = pathList.Any(p =>
            Path.GetFileName(p).Equals("map_cache.json", StringComparison.OrdinalIgnoreCase) &&
            TryGetRelativePathUnderMaps(p, out var sd, out _) &&
            mapsBySubdir.ContainsKey(sd));

        var allRelMaps = mapsBySubdir.Values.SelectMany(v => v).ToList();
        bool hasLauncherNamedMap = allRelMaps.Any(r =>
            Path.GetFileNameWithoutExtension(r).Contains("launcher", StringComparison.OrdinalIgnoreCase));
        bool hasCanonicalMap = allRelMaps.Any(r =>
            isCanonicalCampaignMapName(Path.GetFileNameWithoutExtension(r)));

        if (!hasLauncherNamedMap && !hasMapCache && hasCanonicalMap)
            return false;

        var bestGroup = mapsBySubdir
            .OrderByDescending(kvp => kvp.Value.Any(r => Path.GetFileNameWithoutExtension(r).StartsWith("launcher", StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(kvp => kvp.Value.Any(r => Path.GetFileNameWithoutExtension(r).Contains("launcher", StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(kvp => kvp.Value.Count)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .First();

        mapsSubdir = bestGroup.Key;
        mapCandidates = bestGroup.Value
            .OrderByDescending(r => Path.GetFileNameWithoutExtension(r).StartsWith("launcher", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => Path.GetFileNameWithoutExtension(r).Contains("launcher", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r =>
            {
                var n = Path.GetFileNameWithoutExtension(r);
                return n.Contains("hub", StringComparison.OrdinalIgnoreCase)
                       || n.Contains("menu", StringComparison.OrdinalIgnoreCase)
                       || n.Contains("start", StringComparison.OrdinalIgnoreCase);
            })
            .ThenBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        launcherMapRelativePath = mapCandidates.First();
        return true;
    }

    public static string BuildCustomCampaignsSubdir(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(title.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = "CustomMap";
        return $"CustomCampaigns/{cleaned}";
    }

    private static bool ContainsMapsSubdir(string path, string subdirName)
    {
        return TryGetRelativePathUnderMaps(path, out var subdir, out _)
               && subdir.Equals(subdirName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetRelativePathUnderMaps(string normalizedPath, out string subdir, out string relUnderMaps)
    {
        subdir = string.Empty;
        relUnderMaps = string.Empty;

        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 2; i++)
        {
            if (segments[i].EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase) ||
                segments[i].EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (segments[i].Equals("Maps", StringComparison.OrdinalIgnoreCase))
            {
                subdir = segments[i + 1];
                if (subdir.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
                    return false;

                relUnderMaps = string.Join('/', segments.Skip(i + 1));
                return true;
            }
        }

        return false;
    }
}
