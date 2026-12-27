using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static class ModReferenceManager
{
    public static HashSet<string> CollectModsToKeep(
        InstalledManifestStore manifestStore,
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

        foreach (var relPath in manifestStore.GetReferencedPathsExcludingOwner(excludedOwnerId))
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

    public static void DeleteExclusiveManifestEntries(InstalledManifestStore manifestStore, string sc2RootPath, string ownerId)
    {
        var exclusiveRelPaths = manifestStore.GetExclusivePathsForOwner(ownerId);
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
                CampaignFileOps.DeleteFileSafe(fullPath);
                var parent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parent))
                    candidateEmptyDirs.Add(parent);
            }
            else if (Directory.Exists(fullPath))
            {
                CampaignFileOps.DeleteDirectorySafe(fullPath);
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

    public static void DeleteUnusedMods(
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
                CampaignFileOps.DeleteFileSafe(modPath);
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
            else if (Directory.Exists(modPath))
            {
                CampaignFileOps.DeleteDirectorySafe(modPath);
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
        }

        foreach (var parent in parentDirs.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsUpToRoots(parent, modsRoot, mapsRoot);
        }
    }

    public static void CleanupUnusedCampaignMods(
        InstalledManifestStore manifestStore,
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

        foreach (var relPath in manifestStore.GetReferencedPathsExcludingOwner(currentOwnerId))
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
                CampaignFileOps.DeleteFileSafe(modPath);
                progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
            else if (Directory.Exists(modPath))
            {
                CampaignFileOps.DeleteDirectorySafe(modPath);
                progress?.Report(new InstallProgress { Percentage = 96, Message = $"已退回未使用 Mod: {oldMod}" });
                if (!string.IsNullOrEmpty(parent)) parentDirs.Add(parent);
            }
        }

        foreach (var parent in parentDirs.OrderByDescending(d => d.Length))
        {
            PruneEmptyParentsUpToRoots(parent, modsRoot, mapsRoot);
        }
    }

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

            if (File.Exists(dest)) CampaignFileOps.DeleteFileSafe(dest);
            else if (Directory.Exists(dest)) CampaignFileOps.DeleteDirectorySafe(dest);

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

    public static void DetectModFileConflict(string sourceFile, string destFile, string modDisplayKey, List<string> warnings)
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

    public static void PruneEmptyDirectories(string rootDir)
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

    public static void PruneEmptyParentsUpToRoots(string dir, string modsRoot, string mapsRoot)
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
                    units.Add((dir, Path.GetRelativePath(modsRoot, dir), true));
                else
                    stack.Push(dir);
            }
        }

        return units;
    }
}
