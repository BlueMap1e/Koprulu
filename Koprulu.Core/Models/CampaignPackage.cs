namespace Koprulu.Core.Models;

public enum PackageFormat
{
    /// <summary>
    /// Standard SC2CCM package with metadata.txt.
    /// </summary>
    Ccm,

    /// <summary>
    /// Non-CCM package structured like StarCraft II root (Maps/campaign/..., Mods/...).
    /// </summary>
    Standard
}

public enum PackageKind
{
    Campaign,
    ModPatch,
    LauncherCampaign,
    EncryptedPending,
    ExternalManaged
}

public sealed class CampaignPackage
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Author { get; set; } = "未知";
    public string Version { get; set; } = "-";
    public string Description { get; set; } = string.Empty;
    public CampaignType Campaign { get; set; } = CampaignType.Unknown;
    public PackageFormat Format { get; init; }
    public PackageKind Kind { get; init; } = PackageKind.Campaign;
    public bool IsModPatch => Kind == PackageKind.ModPatch;
    public bool IsLauncherCampaign => Kind == PackageKind.LauncherCampaign;
    public bool IsEncryptedPending => Kind == PackageKind.EncryptedPending;
    public bool IsExternalManaged => Kind == PackageKind.ExternalManaged;
    public string SourcePath { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    public bool HasLotvPrologue { get; set; }
    public int MapCount { get; set; }
    public string? MapsSubdir { get; set; }
    public string? LauncherMapRelativePath { get; set; }
    public List<string> SwitcherMapCandidates { get; init; } = [];
    public List<string> ModDependencies { get; init; } = new();
    public string? ExternalBadgeLabel { get; set; }
    public string? ExternalManagementNotice { get; set; }
    public bool IsEncrypted { get; set; }
    public bool IsMetadataEncrypted { get; set; }
    public string? SuggestedPassword { get; set; }
    public long SizeBytes { get; init; }
    public DateTime LastModified { get; init; }

    public bool IsPartialCampaignWarning =>
        Kind == PackageKind.Campaign &&
        Campaign != CampaignType.Unknown &&
        MapCount > 0 &&
        (Campaign == CampaignType.NCO ? MapCount < 5 : MapCount < 10);

    public string FormatBadge => Kind switch
    {
        PackageKind.ModPatch => "Mod补丁",
        PackageKind.LauncherCampaign => "Switcher",
        PackageKind.EncryptedPending => "待解密",
        PackageKind.ExternalManaged => string.IsNullOrWhiteSpace(ExternalBadgeLabel) ? "外置启动器" : ExternalBadgeLabel,
        _ => Format == PackageFormat.Ccm ? "CCM" : "非CCM"
    };
    public string SourceKindLabel => IsDirectory
        ? "文件夹"
        : Services.ArchiveVolumeHelper.GetArchiveSourceKindLabel(SourcePath);
    public string DisplaySourcePath
    {
        get
        {
            var name = Path.GetFileName(SourcePath);
            var parent = Path.GetFileName(Path.GetDirectoryName(SourcePath));
            return string.IsNullOrEmpty(parent) ? name : Path.Combine(parent, name);
        }
    }
}
