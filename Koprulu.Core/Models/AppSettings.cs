using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Koprulu.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    Auto = 0,
    Light = 1,
    Dark = 2
}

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
    [JsonIgnore]
    public List<string> ConflictWarnings { get; set; } = [];
}

public sealed class ActiveLauncherCampaignInfo : INotifyPropertyChanged
{
    private string _launcherMapRelativePath = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public CampaignType Campaign { get; set; } = CampaignType.Unknown;
    public string SourcePath { get; set; } = string.Empty;
    public string MapsSubdir { get; set; } = string.Empty;

    public string LauncherMapRelativePath
    {
        get => _launcherMapRelativePath;
        set
        {
            if (string.Equals(_launcherMapRelativePath, value, StringComparison.Ordinal))
                return;
            _launcherMapRelativePath = value;
            OnPropertyChanged();
        }
    }

    public DateTime ActivatedAt { get; set; }
    public List<string> AvailableMaps { get; set; } = [];
    public List<string> InstalledMaps { get; set; } = [];
    public List<string> InstalledMods { get; set; } = [];
    [JsonIgnore]
    public List<string> ConflictWarnings { get; set; } = [];

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class AppSettings
{
    public string StarCraft2Path { get; set; } = string.Empty;
    public List<string> LibraryPaths { get; set; } = new();
    public bool DarkTheme { get; set; } = true;
    public AppThemeMode? ThemeMode { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool IsWindowMaximized { get; set; }
    public double? SidebarWidth { get; set; }
    public int LastWorkspaceNavIndex { get; set; }
    public Dictionary<string, PackageOverride> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ActiveExtraModInfo> InstalledExtraMods { get; set; } = [];
    public List<ActiveLauncherCampaignInfo> InstalledLauncherCampaigns { get; set; } = [];

    public AppThemeMode ResolveThemeMode() =>
        ThemeMode ?? (DarkTheme ? AppThemeMode.Auto : AppThemeMode.Light);

    public void ResetUiSettings()
    {
        ThemeMode = AppThemeMode.Auto;
        DarkTheme = false;
        WindowWidth = null;
        WindowHeight = null;
        IsWindowMaximized = false;
        SidebarWidth = null;
        LastWorkspaceNavIndex = 0;
    }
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
    public List<string> AppliedPatches { get; set; } = [];
    [JsonIgnore]
    public List<string> ConflictWarnings { get; set; } = [];
    public bool IsCustom => !string.IsNullOrEmpty(SourcePath) || FormatBadge != "原版";
}

public sealed class InstallProgress
{
    public double Percentage { get; init; }
    public string Message { get; init; } = string.Empty;
}
