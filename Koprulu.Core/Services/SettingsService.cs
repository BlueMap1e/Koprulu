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
    private readonly string _manifestPath;

    public AppStoragePaths StoragePaths { get; }
    public string DataDirectory => _appDataDir;
    public string LogsDirectory => StoragePaths.LogsDirectory;
    public string ManifestFilePath => _manifestPath;
    public InstalledManifestStore ManifestStore { get; }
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
        _manifestPath = Path.Combine(_appDataDir, "installed_manifest.json");
        ManifestStore = new InstalledManifestStore(_manifestPath, LogsDirectory);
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
        catch (Exception ex)
        {
            BackupCorruptedFile(_settingsPath, ex);
        }

        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        Directory.CreateDirectory(_appDataDir);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        AtomicFileWriter.WriteAllTextAtomic(_settingsPath, json);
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
        catch (Exception ex)
        {
            BackupCorruptedFile(_statePath, ex);
        }

        return new Dictionary<CampaignType, ActiveCampaignInfo>();
    }

    public void SaveActiveState(Dictionary<CampaignType, ActiveCampaignInfo> state)
    {
        Directory.CreateDirectory(_appDataDir);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        AtomicFileWriter.WriteAllTextAtomic(_statePath, json);
    }

    private void BackupCorruptedFile(string path, Exception ex)
    {
        AppLogger.WriteLine(LogsDirectory, $"读取配置失败 ({Path.GetFileName(path)}): {ex.Message}");
        try
        {
            if (File.Exists(path))
            {
                var backupPath = $"{path}.corrupted_{DateTime.Now:yyyyMMddHHmmss}.bak";
                File.Copy(path, backupPath, overwrite: true);
            }
        }
        catch
        {
            // Best-effort backup
        }
    }
}
