using Koprulu.Core.Models;
using Microsoft.VisualBasic.FileIO;

namespace Koprulu.Core.Services;

public enum CleanupDeleteMode
{
    SendToRecycleBin = 0,
    PermanentDelete = 1
}

public sealed record UnmanagedGameEntry(
    string RelativePath,
    string FullPath,
    bool IsDirectory,
    long SizeBytes);

public sealed record GameDirectoryCleanupResult(
    int RemovedCount,
    long FreedBytes,
    List<string> RemovedRelativePaths);

public static class GameDirectoryCleaner
{
    private static readonly string[] BuiltInProtectedContainers =
    [
        "Maps/Campaign",
        "Mods/.disabled"
    ];

    public static List<UnmanagedGameEntry> FindUnmanagedItems(
        string sc2RootPath,
        InstalledManifestStore? manifestStore = null,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? activeState = null,
        IEnumerable<ActiveExtraModInfo>? extraMods = null,
        IEnumerable<ActiveLauncherCampaignInfo>? launcherCampaigns = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sc2RootPath) || !Directory.Exists(sc2RootPath))
            return [];

        var protectedExact = BuildProtectedRelativePaths(
            manifestStore, activeState, extraMods, launcherCampaigns);
        var protectedAncestors = BuildProtectedAncestors(protectedExact);

        var results = new List<UnmanagedGameEntry>();
        foreach (var rootFolder in new[] { "Maps", "Mods" })
        {
            var rootPath = Path.Combine(sc2RootPath, rootFolder);
            if (!Directory.Exists(rootPath) || PathSafety.IsReparsePoint(rootPath))
                continue;

            ScanDirectory(rootPath, rootFolder, protectedExact, protectedAncestors, results, ct);
        }

        return results
            .OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static GameDirectoryCleanupResult CleanUnmanagedItems(
        string sc2RootPath,
        IReadOnlyList<UnmanagedGameEntry> items,
        CleanupDeleteMode deleteMode = CleanupDeleteMode.SendToRecycleBin,
        Func<bool>? isGameRunningCheck = null,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(sc2RootPath))
            throw new DirectoryNotFoundException($"无效的星际争霸 II 目录: {sc2RootPath}");

        bool isRunning = isGameRunningCheck?.Invoke() ?? StarCraftLocator.IsStarCraftRunning();
        if (isRunning)
            throw new InvalidOperationException("检测到《星际争霸 II》或地图编辑器正在运行，请先关闭后再操作。");

        var mapsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Maps"));
        var modsRoot = Path.GetFullPath(Path.Combine(sc2RootPath, "Mods"));
        var candidateParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedPaths = new List<string>();
        long freedBytes = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(item.FullPath))
                continue;

            progress?.Report(new InstallProgress
            {
                Percentage = items.Count > 0 ? 100.0 * i / items.Count : 0,
                Message = $"正在清理 ({i + 1}/{items.Count}): {item.RelativePath.Replace('/', Path.DirectorySeparatorChar)}"
            });

            var validated = PathSafety.EnsureUnderRoot(sc2RootPath, item.FullPath);
            if (string.Equals(validated, mapsRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(validated, modsRoot, StringComparison.OrdinalIgnoreCase) ||
                PathSafety.IsReparsePoint(validated))
            {
                continue;
            }

            var isUnderMapsOrMods =
                validated.StartsWith(mapsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                validated.StartsWith(modsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (!isUnderMapsOrMods)
                continue;

            if (item.IsDirectory)
            {
                if (!Directory.Exists(validated))
                    continue;
                DeleteDirectory(validated, deleteMode);
            }
            else
            {
                if (!File.Exists(validated))
                    continue;
                DeleteFile(validated, deleteMode);
            }

            removedPaths.Add(item.RelativePath);
            freedBytes += item.SizeBytes;

            var parent = Path.GetDirectoryName(validated);
            if (!string.IsNullOrEmpty(parent))
                candidateParents.Add(parent);
        }

        var customCampaignsDir = Path.GetFullPath(Path.Combine(mapsRoot, "CustomCampaigns"));
        var campaignDir = Path.GetFullPath(Path.Combine(mapsRoot, "Campaign"));
        foreach (var parent in candidateParents.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsKeepingContainers(parent, modsRoot, mapsRoot, customCampaignsDir, campaignDir);
        }

        progress?.Report(new InstallProgress
        {
            Percentage = 100,
            Message = $"清理完成，共移除 {removedPaths.Count} 项"
        });

        return new GameDirectoryCleanupResult(removedPaths.Count, freedBytes, removedPaths);
    }

    private static HashSet<string> BuildProtectedRelativePaths(
        InstalledManifestStore? manifestStore,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? activeState,
        IEnumerable<ActiveExtraModInfo>? extraMods,
        IEnumerable<ActiveLauncherCampaignInfo>? launcherCampaigns)
    {
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var builtIn in BuiltInProtectedContainers)
            protectedPaths.Add(builtIn);

        if (manifestStore != null)
        {
            foreach (var rel in manifestStore.GetReferencedPathsExcludingOwner(null))
            {
                var normalized = NormalizeRel(rel);
                if (!string.IsNullOrEmpty(normalized))
                    protectedPaths.Add(normalized);
            }
        }

        if (activeState != null)
        {
            foreach (var info in activeState.Values)
            {
                foreach (var mod in info.InstalledMods)
                    AddProtectedUnder(protectedPaths, "Mods", mod);
            }
        }

        if (extraMods != null)
        {
            foreach (var extra in extraMods)
            {
                foreach (var mod in extra.InstalledMods)
                    AddProtectedUnder(protectedPaths, "Mods", mod);
            }
        }

        if (launcherCampaigns != null)
        {
            foreach (var launcher in launcherCampaigns)
            {
                foreach (var map in launcher.InstalledMaps)
                    AddProtectedUnder(protectedPaths, "Maps", map);
                foreach (var mod in launcher.InstalledMods)
                    AddProtectedUnder(protectedPaths, "Mods", mod);
            }
        }

        return protectedPaths;
    }

    private static void AddProtectedUnder(HashSet<string> protectedPaths, string rootFolder, string rel)
    {
        var normalized = NormalizeRel(rel);
        if (!string.IsNullOrEmpty(normalized))
            protectedPaths.Add($"{rootFolder}/{normalized}");
    }

    private static HashSet<string> BuildProtectedAncestors(HashSet<string> protectedExact)
    {
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Maps/CustomCampaigns"
        };

        foreach (var path in protectedExact)
        {
            int idx = path.IndexOf('/');
            while (idx > 0)
            {
                ancestors.Add(path[..idx]);
                idx = path.IndexOf('/', idx + 1);
            }
        }

        return ancestors;
    }

    private static void ScanDirectory(
        string currentDir,
        string currentRel,
        HashSet<string> protectedExact,
        HashSet<string> protectedAncestors,
        List<UnmanagedGameEntry> results,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(currentDir, "*", System.IO.SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException) { files = []; }

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (PathSafety.IsReparsePoint(file))
                continue;

            var rel = $"{currentRel}/{Path.GetFileName(file)}";
            if (IsProtectedPath(rel, protectedExact))
                continue;

            long size = 0;
            try { size = new FileInfo(file).Length; } catch { /* best-effort */ }
            results.Add(new UnmanagedGameEntry(rel, file, IsDirectory: false, size));
        }

        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(currentDir, "*", System.IO.SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException) { dirs = []; }

        foreach (var dir in dirs)
        {
            ct.ThrowIfCancellationRequested();
            if (PathSafety.IsReparsePoint(dir))
                continue;

            var rel = $"{currentRel}/{Path.GetFileName(dir)}";
            if (IsProtectedPath(rel, protectedExact))
                continue;

            if (protectedAncestors.Contains(rel))
            {
                ScanDirectory(dir, rel, protectedExact, protectedAncestors, results, ct);
                continue;
            }

            long totalSize = ComputeDirectorySizeSafe(dir, ct);
            results.Add(new UnmanagedGameEntry(rel, dir, IsDirectory: true, totalSize));
        }
    }

    private static bool IsProtectedPath(string rel, HashSet<string> protectedExact)
    {
        if (protectedExact.Contains(rel))
            return true;

        int idx = rel.IndexOf('/');
        while (idx > 0)
        {
            if (protectedExact.Contains(rel[..idx]))
                return true;
            idx = rel.IndexOf('/', idx + 1);
        }

        return false;
    }

    private static void PruneEmptyParentsKeepingContainers(
        string dir,
        string modsRoot,
        string mapsRoot,
        string customCampaignsDir,
        string campaignDir)
    {
        var cursor = Path.GetFullPath(dir);
        while (!string.IsNullOrEmpty(cursor) && Directory.Exists(cursor))
        {
            if (string.Equals(cursor, modsRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cursor, mapsRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cursor, customCampaignsDir, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cursor, campaignDir, StringComparison.OrdinalIgnoreCase) ||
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

    private static long ComputeDirectorySizeSafe(string dirPath, CancellationToken ct)
    {
        long sum = 0;
        foreach (var file in PathSafety.EnumerateFilesSkippingReparsePoints(dirPath, ct))
        {
            try { sum += new FileInfo(file).Length; } catch { /* best-effort */ }
        }
        return sum;
    }

    private static void DeleteDirectory(string path, CleanupDeleteMode mode)
    {
        if (mode == CleanupDeleteMode.PermanentDelete)
        {
            CampaignFileOps.DeleteDirectorySafe(path);
            return;
        }

        CampaignFileOps.ExecuteIoWithLockHint(() =>
        {
            FileSystem.DeleteDirectory(
                path,
                UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin,
                UICancelOption.ThrowException);
        }, "移入回收站", path);
    }

    private static void DeleteFile(string path, CleanupDeleteMode mode)
    {
        if (mode == CleanupDeleteMode.PermanentDelete)
        {
            CampaignFileOps.DeleteFileSafe(path);
            return;
        }

        CampaignFileOps.ExecuteIoWithLockHint(() =>
        {
            FileSystem.DeleteFile(
                path,
                UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin,
                UICancelOption.ThrowException);
        }, "移入回收站", path);
    }

    private static string NormalizeRel(string path) =>
        path.Replace('\\', '/').Trim('/');
}
