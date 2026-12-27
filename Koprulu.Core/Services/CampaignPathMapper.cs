using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static class CampaignPathMapper
{
    public static readonly HashSet<string> ProtectedCampaignSubdirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "swarm", "void", "voidprologue", "nova"
    };

    public static string? GetCcmPrefix(IEnumerable<string> normalizedPaths)
    {
        var metaPath = PayloadPathHelper.FindPackageMetadataPath(normalizedPaths);
        if (metaPath == null)
            return null;

        var idx = metaPath.LastIndexOf('/');
        return idx >= 0 ? metaPath[..(idx + 1)] : string.Empty;
    }

    public static string? ResolveDestPath(
        CampaignPackage package,
        bool useCcmLayout,
        string normalized,
        string? ccmPrefix,
        string modsRoot,
        string mapsRoot,
        string campaignRoot,
        string prologueRoot,
        HashSet<string> replacedMods,
        HashSet<string> installedMaps,
        HashSet<string> cleanedMapConflicts,
        bool modsOnly,
        FileTransactionEngine? tx = null,
        bool preserveExistingMaps = false)
    {
        if (modsOnly)
        {
            if (TryStripPrefix(normalized, "Mods/", out var modOnlyRel))
                return ResolveModDestPath(modsRoot, modOnlyRel, replacedMods, tx);

            if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var modOnlyPayloadRel, out _))
                return ResolveModDestPath(modsRoot, modOnlyPayloadRel, replacedMods, tx);

            return null;
        }

        if (package.IsLauncherCampaign)
        {
            if (TryStripPrefix(normalized, "Mods/", out var launcherModRel))
                return ResolveModDestPath(modsRoot, launcherModRel, replacedMods, tx);

            if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var launcherModPayloadRel, out _))
                return ResolveModDestPath(modsRoot, launcherModPayloadRel, replacedMods, tx);

            if (TryStripPrefix(normalized, "Maps/", out var mapsRel) &&
                !mapsRel.StartsWith("campaign/", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveLauncherMapDestPath(mapsRoot, mapsRel, installedMaps, tx);
            }

            if (!string.IsNullOrWhiteSpace(package.MapsSubdir) &&
                PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var looseMapRel, out _))
            {
                var rel = $"{package.MapsSubdir.Replace('\\', '/').TrimEnd('/')}/{looseMapRel}";
                return ResolveLauncherMapDestPath(mapsRoot, rel, installedMaps, tx);
            }

            return null;
        }

        if (useCcmLayout)
        {
            var rel = (!string.IsNullOrEmpty(ccmPrefix) && normalized.StartsWith(ccmPrefix, StringComparison.OrdinalIgnoreCase))
                ? normalized[ccmPrefix.Length..]
                : normalized;

            if (preserveExistingMaps && rel.Equals("metadata.txt", StringComparison.OrdinalIgnoreCase))
                return null;

            if (TryStripPrefix(rel, "Mods/", out var ccmModRel))
                return ResolveModDestPath(modsRoot, ccmModRel, replacedMods, tx);

            if (PayloadPathHelper.TryExtractPayloadSegment(rel, ".SC2Mod", out _, out var modPayloadRel, out _))
                return ResolveModDestPath(modsRoot, modPayloadRel, replacedMods, tx);

            if (TryStripPrefix(rel, "lotvprologue/", out var prologueRel))
            {
                return package.Campaign == CampaignType.LotV
                    ? ResolveCampaignMapDestPath(prologueRoot, prologueRel, cleanedMapConflicts, tx)
                    : null;
            }

            if (package.Campaign == CampaignType.WoL && IsInsideProtectedCampaignSubdir(rel))
                return null;

            return ResolveCampaignMapDestPath(campaignRoot, rel, cleanedMapConflicts, tx);
        }

        // Standard non-CCM package (strictly isolated to package.Campaign slot)
        if (TryStripPrefix(normalized, "Mods/", out var modRel))
            return ResolveModDestPath(modsRoot, modRel, replacedMods, tx);

        if (TryStripPrefix(normalized, "Maps/campaign/", out var campRel))
        {
            if (!TryMapToIsolatedCampaignSlot(package.Campaign, campRel, out var isolatedRel, out var isPrologue))
                return null;

            var targetBase = isPrologue ? prologueRoot : campaignRoot;
            return ResolveCampaignMapDestPath(targetBase, isolatedRel, cleanedMapConflicts, tx);
        }

        if (package.Campaign == CampaignType.HotS && TryStripPrefix(normalized, "evolution/", out var evoRel))
            return ResolveCampaignMapDestPath(Path.Combine(campaignRoot, "evolution"), evoRel, cleanedMapConflicts, tx);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Mod", out _, out var stdModPayloadRel, out _))
            return ResolveModDestPath(modsRoot, stdModPayloadRel, replacedMods, tx);

        if (PayloadPathHelper.TryExtractPayloadSegment(normalized, ".SC2Map", out _, out var mapRelFromPayload, out _))
            return ResolveCampaignMapDestPath(campaignRoot, mapRelFromPayload, cleanedMapConflicts, tx);

        return null;
    }

    public static bool IsInsideProtectedCampaignSubdir(string relativePath)
    {
        var slashIdx = relativePath.IndexOf('/');
        if (slashIdx <= 0)
            return false;

        return ProtectedCampaignSubdirs.Contains(relativePath[..slashIdx]);
    }

    public static bool TryMapToIsolatedCampaignSlot(
        CampaignType targetCampaign,
        string campRel,
        out string isolatedRel,
        out bool isPrologue)
    {
        isPrologue = false;
        isolatedRel = string.Empty;

        var slashIdx = campRel.IndexOf('/');
        if (slashIdx > 0)
        {
            var firstSeg = campRel[..slashIdx];
            if (ProtectedCampaignSubdirs.Contains(firstSeg))
            {
                var rem = campRel[(slashIdx + 1)..];
                if (string.IsNullOrEmpty(rem))
                    return false;

                if (firstSeg.Equals("swarm", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.HotS) return false;
                    isolatedRel = rem;
                    return true;
                }

                if (firstSeg.Equals("void", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.LotV) return false;
                    isolatedRel = rem;
                    return true;
                }

                if (firstSeg.Equals("voidprologue", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.LotV) return false;
                    isPrologue = true;
                    isolatedRel = rem;
                    return true;
                }

                if (firstSeg.Equals("nova", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetCampaign != CampaignType.NCO) return false;
                    isolatedRel = rem;
                    return true;
                }
            }
        }

        isolatedRel = campRel;
        return true;
    }

    public static string ResolveCampaignMapDestPath(
        string targetBaseDir,
        string relInsideTargetDir,
        HashSet<string> cleanedMapConflicts,
        FileTransactionEngine? tx)
    {
        var fullDest = PathSafety.CombineUnderRoot(targetBaseDir, relInsideTargetDir);
        if (PayloadPathHelper.TryExtractPayloadSegment(relInsideTargetDir, ".SC2Map", out var mapRoot, out _, out _))
        {
            var conflictKey = $"{targetBaseDir}|{mapRoot}";
            if (cleanedMapConflicts.Add(conflictKey))
            {
                bool isFolderMap = relInsideTargetDir.Length > mapRoot.Length;
                CleanConflictingPayloadTarget(targetBaseDir, mapRoot.Replace('/', Path.DirectorySeparatorChar), isFolderMap, tx);
            }
        }

        return fullDest;
    }

    public static string? ResolveModDestPath(
        string modsRoot,
        string modRelativeToModsRoot,
        HashSet<string> replacedMods,
        FileTransactionEngine? tx = null)
    {
        var fullModDest = PathSafety.CombineUnderRoot(modsRoot, modRelativeToModsRoot);
        if (!PayloadPathHelper.TryExtractPayloadSegment(modRelativeToModsRoot, ".SC2Mod", out var modTargetRel, out _, out _))
            return null;

        var trackedKey = modTargetRel.Replace('/', Path.DirectorySeparatorChar);
        if (replacedMods.Add(trackedKey))
        {
            bool isFolderMod = modRelativeToModsRoot.Length > modTargetRel.Length;
            CleanConflictingPayloadTarget(modsRoot, trackedKey, isFolderMod, tx);
        }

        return fullModDest;
    }

    public static string ResolveLauncherMapDestPath(
        string mapsRoot,
        string mapRelativeToMapsRoot,
        HashSet<string> installedMaps,
        FileTransactionEngine? tx = null)
    {
        var fullMapDest = PathSafety.CombineUnderRoot(mapsRoot, mapRelativeToMapsRoot);
        if (PayloadPathHelper.TryExtractPayloadSegment(mapRelativeToMapsRoot, ".SC2Map", out var mapRoot, out _, out _))
        {
            var trackedKey = mapRoot.Replace('/', Path.DirectorySeparatorChar);
            if (installedMaps.Add(trackedKey))
            {
                bool isFolderMap = mapRelativeToMapsRoot.Length > mapRoot.Length;
                CleanConflictingPayloadTarget(mapsRoot, trackedKey, isFolderMap, tx);
            }
        }
        else
        {
            installedMaps.Add(mapRelativeToMapsRoot.Replace('/', Path.DirectorySeparatorChar));
        }

        return fullMapDest;
    }

    public static void CleanConflictingPayloadTarget(
        string baseRoot,
        string targetRelPath,
        bool isFolderPayload,
        FileTransactionEngine? tx = null)
    {
        var targetPath = PathSafety.CombineUnderRoot(baseRoot, targetRelPath);
        if (isFolderPayload && File.Exists(targetPath))
        {
            if (tx != null) tx.BackupAndRemoveTarget(targetPath);
            else CampaignFileOps.DeleteFileSafe(targetPath);
        }
        else if (!isFolderPayload && Directory.Exists(targetPath))
        {
            if (tx != null) tx.BackupAndRemoveTarget(targetPath);
            else CampaignFileOps.DeleteDirectorySafe(targetPath);
        }
    }

    private static bool TryStripPrefix(string input, string prefix, out string remainder)
    {
        if (input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = input[prefix.Length..];
            return !string.IsNullOrEmpty(remainder);
        }

        var idx = input.IndexOf("/" + prefix, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && !HasPayloadSegmentBefore(input, idx))
        {
            remainder = input[(idx + 1 + prefix.Length)..];
            return !string.IsNullOrEmpty(remainder);
        }

        remainder = string.Empty;
        return false;
    }

    private static bool HasPayloadSegmentBefore(string path, int prefixStartIndex)
    {
        var before = path[..prefixStartIndex];
        foreach (var seg in before.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
