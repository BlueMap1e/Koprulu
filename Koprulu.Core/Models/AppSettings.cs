namespace Koprulu.Core.Models;

public sealed class PackageOverride
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Version { get; set; }
    public string? Description { get; set; }
    public CampaignType? Campaign { get; set; }
}

public sealed class ActiveExtraModInfo
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public DateTime ActivatedAt { get; set; }
    public List<string> InstalledMods { get; set; } = [];
}

public sealed class ActiveLauncherCampaignInfo
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public CampaignType Campaign { get; set; } = CampaignType.Unknown;
    public string SourcePath { get; set; } = string.Empty;
    public string MapsSubdir { get; set; } = string.Empty;
    public string LauncherMapRelativePath { get; set; } = string.Empty;
    public DateTime ActivatedAt { get; set; }
    public List<string> AvailableMaps { get; set; } = [];
    public List<string> InstalledMaps { get; set; } = [];
    public List<string> InstalledMods { get; set; } = [];
}

public sealed class AppSettings
{
    public string StarCraft2Path { get; set; } = string.Empty;
    public List<string> LibraryPaths { get; set; } = new();
    public bool DarkTheme { get; set; } = true;
    public Dictionary<string, PackageOverride> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ActiveExtraModInfo> InstalledExtraMods { get; set; } = [];
    public List<ActiveLauncherCampaignInfo> InstalledLauncherCampaigns { get; set; } = [];
}

public sealed class ActiveCampaignInfo
{
    public CampaignType Campaign { get; set; }
    public string Title { get; set; } = "暴雪原版战役";
    public string Author { get; set; } = "Blizzard";
    public string Version { get; set; } = "-";
    public string FormatBadge { get; set; } = "原版";
    public string? SourcePath { get; set; }
    public DateTime? ActivatedAt { get; set; }
    public List<string> InstalledMods { get; set; } = [];
    public bool IsCustom => !string.IsNullOrEmpty(SourcePath) || FormatBadge != "原版";
}

public sealed class InstallProgress
{
    public double Percentage { get; init; }
    public string Message { get; init; } = string.Empty;
}
