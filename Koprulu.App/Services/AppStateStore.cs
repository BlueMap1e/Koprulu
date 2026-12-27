using System.IO;
using System.Windows;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.App.Services;

internal sealed class AppStateStore
{
    public SettingsService SettingsService { get; }
    public ISevenZipService SevenZip { get; }
    public PackageScanner Scanner { get; }
    public PackageImporter Importer { get; }
    public CampaignInstaller Installer { get; }
    public Func<bool> IsGameRunning { get; }

    public AppSettings Settings { get; set; } = new();
    public Dictionary<CampaignType, ActiveCampaignInfo> ActiveState { get; set; } = new();
    public List<CampaignPackage> AllPackages { get; set; } = [];
    public CancellationToken ShutdownToken { get; }

    public bool IsBusy { get; private set; }
    public string Sc2Path => Settings.StarCraft2Path;
    public bool IsSc2PathValid => StarCraftLocator.IsValidStarCraftDirectory(Sc2Path);

    public event Action<bool>? BusyChanged;
    public event Action<double>? ProgressChanged;
    public event Action<string>? StatusChanged;
    public event Action<string>? LogAdded;
    public event Action<int>? NavigateRequested;
    public event Action? ActiveStateChanged;
    public event Action? ExtraModsChanged;
    public event Action? LauncherCampaignsChanged;
    public event Action? PackagesChanged;
    public event Action? Sc2PathChanged;
    public event Action? UiLayoutResetRequested;

    public AppStateStore(
        SettingsService? settingsService = null,
        ISevenZipService? sevenZip = null,
        PackageScanner? scanner = null,
        PackageImporter? importer = null,
        CampaignInstaller? installer = null,
        Func<bool>? isGameRunning = null,
        CancellationToken shutdownToken = default)
    {
        SettingsService = settingsService ?? new SettingsService();
        SevenZip = sevenZip ?? new SevenZipClient(SettingsService.StoragePaths.ToolsDirectory);
        Scanner = scanner ?? new PackageScanner(Path.Combine(SettingsService.DataDirectory, "scan_cache.json"), SevenZip);
        Importer = importer ?? new PackageImporter();
        IsGameRunning = isGameRunning ?? StarCraftLocator.IsStarCraftRunning;
        Installer = installer ?? new CampaignInstaller(SevenZip, SettingsService.ManifestStore, IsGameRunning);
        ShutdownToken = shutdownToken;
    }

    public void SaveSettings() => SettingsService.SaveSettings(Settings);
    public void SaveActiveState() => SettingsService.SaveActiveState(ActiveState);

    public IEnumerable<string> GetProtectedModNames() =>
        Settings.InstalledExtraMods.SelectMany(m => m.InstalledMods)
            .Concat(Settings.InstalledLauncherCampaigns.SelectMany(c => c.InstalledMods));

    public void SetBusy(bool busy)
    {
        if (IsBusy == busy)
            return;
        IsBusy = busy;
        BusyChanged?.Invoke(busy);
    }

    public void SetStatus(string message) => StatusChanged?.Invoke(message);

    public void ReportProgress(double percentage, string message)
    {
        ProgressChanged?.Invoke(percentage);
        StatusChanged?.Invoke(message);
    }

    public Progress<InstallProgress> CreateProgressReporter() => new(p => ReportProgress(p.Percentage, p.Message));

    public void EmitLog(string message)
    {
        AppLogger.WriteLine(SettingsService.LogsDirectory, message);
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (Application.Current?.Dispatcher is { } dispatcher)
        {
            dispatcher.Invoke(() => LogAdded?.Invoke(line));
        }
        else
        {
            LogAdded?.Invoke(line);
        }
    }

    public void RequestNavigate(int navIndex) => NavigateRequested?.Invoke(navIndex);
    public void NotifyActiveStateChanged() => ActiveStateChanged?.Invoke();
    public void NotifyExtraModsChanged() => ExtraModsChanged?.Invoke();
    public void NotifyLauncherCampaignsChanged() => LauncherCampaignsChanged?.Invoke();
    public void NotifyPackagesChanged() => PackagesChanged?.Invoke();
    public void NotifySc2PathChanged() => Sc2PathChanged?.Invoke();
    public void NotifyUiLayoutReset() => UiLayoutResetRequested?.Invoke();

    public bool EnsureGameClosed(IDialogService dialogs, string actionDescription)
    {
        if (!IsGameRunning())
            return true;

        dialogs.ShowWarning($"请先关闭《星际争霸 II》再{actionDescription}。", "游戏正在运行");
        return false;
    }
}
