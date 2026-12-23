using System.Text.Json;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _appDataDir;
    private readonly string _settingsPath;
    private readonly string _statePath;

    public AppStoragePaths StoragePaths { get; }
    public string DataDirectory => _appDataDir;
    public string LogsDirectory => StoragePaths.LogsDirectory;
    public bool IsPortableMode => StoragePaths.IsPortable;
    public string ModeDisplayName => StoragePaths.ModeDisplayName;

    public SettingsService(string? customAppDataDir = null)
    {
        if (!string.IsNullOrWhiteSpace(customAppDataDir))
        {
            _appDataDir = customAppDataDir;
            StoragePaths = new AppStoragePaths(
                IsPortable: false,
                ConfigDirectory: customAppDataDir,
                ToolsDirectory: Path.Combine(customAppDataDir, "tools", "7zip-2409"),
                LogsDirectory: Path.Combine(customAppDataDir, "logs"));
        }
        else
        {
            StoragePaths = AppStoragePaths.Resolve();
            _appDataDir = StoragePaths.ConfigDirectory;
        }

        _settingsPath = Path.Combine(_appDataDir, "settings.json");
        _statePath = Path.Combine(_appDataDir, "active_state.json");
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
        }
        catch
        {
            // Fallback to default settings if corrupted
        }

        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        Directory.CreateDirectory(_appDataDir);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_settingsPath, json);
    }

    public Dictionary<CampaignType, ActiveCampaignInfo> LoadActiveState()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var json = File.ReadAllText(_statePath);
                return JsonSerializer.Deserialize<Dictionary<CampaignType, ActiveCampaignInfo>>(json, JsonOptions)
                       ?? new Dictionary<CampaignType, ActiveCampaignInfo>();
            }
        }
        catch
        {
            // Ignore corrupted state
        }

        return new Dictionary<CampaignType, ActiveCampaignInfo>();
    }

    public void SaveActiveState(Dictionary<CampaignType, ActiveCampaignInfo> state)
    {
        Directory.CreateDirectory(_appDataDir);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(_statePath, json);
    }
}
