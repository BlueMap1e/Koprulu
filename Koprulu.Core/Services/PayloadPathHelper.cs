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
        return normalizedPaths
            .Where(p => Path.GetFileName(p).Equals("metadata.txt", StringComparison.OrdinalIgnoreCase)
                        && !IsInsidePayloadTree(p))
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
}
