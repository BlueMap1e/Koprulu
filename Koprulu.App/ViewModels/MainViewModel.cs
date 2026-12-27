using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koprulu.App.Services;
using Koprulu.Core.Models;
using Koprulu.Core.Services;
using Wpf.Ui.Controls;

namespace Koprulu.App.ViewModels;

internal sealed partial class MainViewModel : ObservableObject
{
    private readonly AppStateStore _state;
    private readonly IDialogService _dialogs;
    private readonly IShellLauncher _shellLauncher;
    private readonly CancellationTokenSource _shutdownCts = new();
    private bool _isLoadingConfiguration;

    public OverviewViewModel Overview { get; }
    public LibraryViewModel Library { get; }
    public SettingsViewModel Settings { get; }

    public event Action? UiLayoutResetRequested;

    public static Version CurrentAppVersion =>
        typeof(MainViewModel).Assembly.GetName().Version is { } v
            ? UpdateChecker.NormalizeVersion(v)
            : new Version(1, 3, 1, 0);

    public string AppVersionDisplay =>
        $"v{CurrentAppVersion.Major}.{CurrentAppVersion.Minor}.{CurrentAppVersion.Build}";

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressPercentage;
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] private bool _isSc2PathValid;

    public AppThemeMode ThemeMode => Settings.ThemeMode;

    public MainViewModel(
        WindowBackdropType backdropType = WindowBackdropType.Mica,
        IShellLauncher? shellLauncher = null,
        IDialogService? dialogs = null,
        IThemeService? themeService = null,
        SettingsService? settingsService = null,
        ISevenZipService? sevenZip = null,
        Func<bool>? isGameRunning = null)
    {
        _shellLauncher = shellLauncher ?? new ShellLauncher();
        _dialogs = dialogs ?? new DialogService();
        var theme = themeService ?? new ThemeService();

        _state = new AppStateStore(
            settingsService: settingsService,
            sevenZip: sevenZip,
            isGameRunning: isGameRunning,
            shutdownToken: _shutdownCts.Token);

        Overview = new OverviewViewModel(_state, _dialogs, _shellLauncher);
        Library = new LibraryViewModel(_state, _dialogs, _shellLauncher, Overview);
        Settings = new SettingsViewModel(
            _state, _dialogs, theme, _shellLauncher, Overview, Library,
            backdropType, CurrentAppVersion, AppVersionDisplay);

        _state.BusyChanged += busy =>
        {
            IsBusy = busy;
            Overview.NotifyBusyChanged(busy);
            Library.NotifyBusyChanged(busy);
            Settings.NotifyBusyChanged(busy);
        };
        _state.ProgressChanged += pct => ProgressPercentage = pct;
        _state.StatusChanged += msg => StatusMessage = msg;
        _state.NavigateRequested += nav => SelectedNavIndex = nav;
        _state.Sc2PathChanged += () => IsSc2PathValid = _state.IsSc2PathValid;
        _state.UiLayoutResetRequested += () => UiLayoutResetRequested?.Invoke();

        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.ThemeModeIndex))
                OnPropertyChanged(nameof(ThemeMode));
        };

        LoadConfiguration();
    }

    public (double? Width, double? Height, bool IsMaximized, double? SidebarWidth) GetSavedWindowLayout() =>
        (_state.Settings.WindowWidth, _state.Settings.WindowHeight, _state.Settings.IsWindowMaximized, _state.Settings.SidebarWidth);

    public void SaveWindowLayout(double width, double height, bool isMaximized, double sidebarWidth)
    {
        if (width >= 400 && height >= 300)
        {
            _state.Settings.WindowWidth = Math.Round(width, 0);
            _state.Settings.WindowHeight = Math.Round(height, 0);
        }
        _state.Settings.IsWindowMaximized = isMaximized;
        if (sidebarWidth >= 120)
            _state.Settings.SidebarWidth = Math.Round(sidebarWidth, 0);

        _state.SaveSettings();
    }

    public void CancelPendingOperations()
    {
        if (!_shutdownCts.IsCancellationRequested)
            _shutdownCts.Cancel();
    }

    private void LoadConfiguration()
    {
        _isLoadingConfiguration = true;
        Settings.BeginLoading();
        try
        {
            _state.Settings = _state.SettingsService.LoadSettings();
            _state.ActiveState = _state.SettingsService.LoadActiveState();

            Settings.SyncFromState();
            IsSc2PathValid = _state.IsSc2PathValid;

            var savedNav = _state.Settings.LastWorkspaceNavIndex is 0 or 1 ? _state.Settings.LastWorkspaceNavIndex : 0;
            _state.Settings.LastWorkspaceNavIndex = savedNav;
            SelectedNavIndex = savedNav;
        }
        finally
        {
            Settings.EndLoading();
            _isLoadingConfiguration = false;
        }

        if (string.IsNullOrWhiteSpace(_state.Settings.StarCraft2Path) ||
            !StarCraftLocator.IsValidStarCraftDirectory(_state.Settings.StarCraft2Path))
        {
            var detected = StarCraftLocator.AutoDetectStarCraftDirectory();
            if (!string.IsNullOrEmpty(detected))
            {
                _state.Settings.StarCraft2Path = detected;
                _state.EmitLog($"已自动定位《星际争霸 II》目录: {detected}");
            }
        }

        Settings.SyncFromState();
        IsSc2PathValid = _state.IsSc2PathValid;

        if (IsSc2PathValid)
        {
            _state.SettingsService.ManifestStore.MigrateFromLegacyIfNeeded(
                _state.Sc2Path,
                _state.ActiveState,
                _state.Settings.InstalledExtraMods,
                _state.Settings.InstalledLauncherCampaigns);
        }

        if (_state.Settings.LibraryPaths.Count == 0)
        {
            var detectedLibs = StarCraftLocator.AutoDetectLibraryPaths(_state.Sc2Path);
            foreach (var lib in detectedLibs)
            {
                _state.Settings.LibraryPaths.Add(lib);
                _state.EmitLog($"已自动添加战役库目录: {lib}");
            }
            Settings.SyncFromState();
        }

        _state.SaveSettings();
        Overview.RefreshExtraMods();
        Overview.RefreshLauncherCampaigns();
        Overview.RefreshActiveState();
    }

    public async Task InitializeAsync()
    {
        _ = Task.Run(() =>
        {
            try
            {
                int cleaned = CampaignInstaller.CleanupOrphanStagingDirectories(_state.IsSc2PathValid ? _state.Sc2Path : null);
                if (cleaned > 0)
                    _state.EmitLog($"启动自检：已清理 {cleaned} 个过期临时暂存目录。");
            }
            catch
            {
                // Best-effort startup cleanup
            }
        });

        await Library.ScanLibraryAsync();
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        if (_isLoadingConfiguration || value is not (0 or 1))
            return;

        if (_state.Settings.LastWorkspaceNavIndex != value)
        {
            _state.Settings.LastWorkspaceNavIndex = value;
            _state.SaveSettings();
        }
    }

    [RelayCommand]
    private void LaunchGame()
    {
        if (!_state.IsSc2PathValid)
        {
            _dialogs.ShowWarning("请先设置有效的《星际争霸 II》目录。", "Koprulu");
            return;
        }

        var result = _shellLauncher.TryLaunchGame(_state.Sc2Path);
        if (result.Success)
        {
            _state.EmitLog("已启动《星际争霸 II》");
        }
        else
        {
            var msg = result.ErrorMessage ?? "操作未能完成。";
            _state.SetStatus(msg);
            _state.EmitLog(msg);
            if (!result.UserCanceled)
                _dialogs.ShowWarning(msg, "启动游戏失败");
        }
    }

    public Task ImportDroppedFilesAsync(string[] paths) => Library.ImportDroppedFilesAsync(paths);

    public void HandleUnexpectedUiError(string context, Exception ex)
    {
        AppLogger.WriteLine(_state.SettingsService.LogsDirectory, $"[ERROR] {context}: {ex}");
        var msg = $"{context}: {ex.Message}";
        _state.SetStatus(msg);
        _state.EmitLog(msg);
        _dialogs.ShowError($"{context}：\n{ex.Message}", "操作失败");
    }
}
