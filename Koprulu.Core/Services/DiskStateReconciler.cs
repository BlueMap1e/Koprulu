using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal static class DiskStateReconciler
{
    public static Dictionary<CampaignType, ActiveCampaignInfo> DetectActiveCampaigns(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? savedState = null)
    {
        var result = new Dictionary<CampaignType, ActiveCampaignInfo>();
        CampaignType[] campaigns = [CampaignType.WoL, CampaignType.HotS, CampaignType.LotV, CampaignType.NCO];

        foreach (var campaign in campaigns)
        {
            var folder = Path.Combine(sc2RootPath, campaign.GetCampaignRelativeFolder());
            var metadataPath = Path.Combine(folder, "metadata.txt");

            if (File.Exists(metadataPath))
            {
                var info = ReadMetadataAsActive(campaign, metadataPath);
                if (savedState != null &&
                    savedState.TryGetValue(campaign, out var saved) &&
                    !string.IsNullOrEmpty(saved.SourcePath) &&
                    string.Equals(saved.FormatBadge, "CCM", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(saved.Title.Trim(), info.Title.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    info.SourcePath = saved.SourcePath;
                    info.ActivatedAt = saved.ActivatedAt;
                    info.InstalledMods = saved.InstalledMods;
                    info.AppliedPatches = saved.AppliedPatches;
                }
                result[campaign] = info;
                continue;
            }

            bool hasMaps = HasCampaignMaps(campaign, folder, sc2RootPath);
            if (hasMaps)
            {
                if (savedState != null &&
                    savedState.TryGetValue(campaign, out var saved) &&
                    saved.IsCustom &&
                    !string.Equals(saved.FormatBadge, "CCM", StringComparison.OrdinalIgnoreCase))
                {
                    result[campaign] = saved;
                }
                else
                {
                    result[campaign] = new ActiveCampaignInfo
                    {
                        Campaign = campaign,
                        Title = "已安装自定义战役（非CCM）",
                        Author = "未知",
                        Version = "-",
                        FormatBadge = "非CCM"
                    };
                }
            }
            else
            {
                result[campaign] = new ActiveCampaignInfo
                {
                    Campaign = campaign,
                    Title = "暴雪原版战役",
                    Author = "Blizzard",
                    Version = "-",
                    FormatBadge = "原版"
                };
            }
        }

        return result;
    }

    public static bool ReconcileStateWithDisk(
        string sc2RootPath,
        List<ActiveExtraModInfo> extraMods,
        List<ActiveLauncherCampaignInfo> launcherCampaigns,
        InstalledManifestStore? manifestStore = null)
    {
        if (string.IsNullOrWhiteSpace(sc2RootPath) || !Directory.Exists(sc2RootPath))
            return false;

        bool changed = false;
        var modsRoot = Path.Combine(sc2RootPath, "Mods");
        var mapsRoot = Path.Combine(sc2RootPath, "Maps");

        for (int i = extraMods.Count - 1; i >= 0; i--)
        {
            var item = extraMods[i];
            var existingMods = FilterExistingEntries(modsRoot, item.InstalledMods);
            if (existingMods.Count == 0)
            {
                extraMods.RemoveAt(i);
                manifestStore?.RemoveOwner(InstalledManifestOwnerIds.ForExtraMod(item.Id));
                changed = true;
            }
            else if (existingMods.Count != item.InstalledMods.Count)
            {
                item.InstalledMods = existingMods;
                changed = true;
            }
        }

        for (int i = launcherCampaigns.Count - 1; i >= 0; i--)
        {
            var item = launcherCampaigns[i];
            var existingMaps = FilterExistingEntries(mapsRoot, item.InstalledMaps);
            if (existingMaps.Count == 0)
            {
                launcherCampaigns.RemoveAt(i);
                manifestStore?.RemoveOwner(InstalledManifestOwnerIds.ForLauncherCampaign(item.Id));
                changed = true;
                continue;
            }

            if (existingMaps.Count != item.InstalledMaps.Count)
            {
                item.InstalledMaps = existingMaps;
                changed = true;
            }

            var existingMods = FilterExistingEntries(modsRoot, item.InstalledMods);
            if (existingMods.Count != item.InstalledMods.Count)
            {
                item.InstalledMods = existingMods;
                changed = true;
            }

            if (item.AvailableMaps.Count > 0)
            {
                var existingAvailable = FilterExistingEntries(mapsRoot, item.AvailableMaps);
                if (existingAvailable.Count > 0 && existingAvailable.Count != item.AvailableMaps.Count)
                {
                    item.AvailableMaps = existingAvailable;
                    changed = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(item.LauncherMapRelativePath))
            {
                bool launcherExists = PathSafety.TryCombineUnderRoot(mapsRoot, item.LauncherMapRelativePath, out var launcherFull)
                                      && (File.Exists(launcherFull) || Directory.Exists(launcherFull));
                if (!launcherExists)
                {
                    item.LauncherMapRelativePath = item.AvailableMaps.FirstOrDefault() ?? existingMaps[0];
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static List<string> FilterExistingEntries(string rootDir, IEnumerable<string> relativePaths)
    {
        var kept = new List<string>();
        foreach (var rel in relativePaths)
        {
            if (PathSafety.TryCombineUnderRoot(rootDir, rel, out var full) &&
                (File.Exists(full) || Directory.Exists(full)))
            {
                kept.Add(rel);
            }
        }
        return kept;
    }

    private static bool HasCampaignMaps(CampaignType campaign, string folder, string sc2RootPath)
    {
        if (campaign == CampaignType.WoL)
        {
            return Directory.Exists(folder) &&
                   Directory.EnumerateFileSystemEntries(folder, "*.SC2Map", new EnumerationOptions
                   {
                       RecurseSubdirectories = false,
                       IgnoreInaccessible = true,
                       AttributesToSkip = FileAttributes.ReparsePoint
                   }).Any();
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        if (Directory.Exists(folder) &&
            Directory.EnumerateFileSystemEntries(folder, "*.SC2Map", options).Any())
        {
            return true;
        }

        if (campaign == CampaignType.LotV)
        {
            var prologueDir = Path.Combine(sc2RootPath, @"Maps\Campaign\voidprologue");
            if (Directory.Exists(prologueDir) &&
                Directory.EnumerateFileSystemEntries(prologueDir, "*.SC2Map", options).Any())
            {
                return true;
            }
        }

        return false;
    }

    private static ActiveCampaignInfo ReadMetadataAsActive(CampaignType campaign, string metadataPath)
    {
        var text = MetadataParser.DecodeTextSmart(File.ReadAllBytes(metadataPath));
        var meta = MetadataParser.ParseCcmMetadata(text);

        return new ActiveCampaignInfo
        {
            Campaign = campaign,
            Title = !string.IsNullOrEmpty(meta.Title) ? meta.Title : "自定义战役",
            Author = !string.IsNullOrEmpty(meta.Author) ? meta.Author : "未知",
            Version = !string.IsNullOrEmpty(meta.Version) ? meta.Version : "-",
            FormatBadge = "CCM"
        };
    }
}
