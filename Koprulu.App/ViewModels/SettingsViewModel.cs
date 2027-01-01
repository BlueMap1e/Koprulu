using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koprulu.App.Services;
using Koprulu.Core.Models;
using Koprulu.Core.Services;
using Wpf.Ui.Controls;

namespace Koprulu.App.ViewModels;

internal sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppStateStore _state;
    private readonly IDialogService _dialogs;
    private readonly IThemeService _themeService;
    private readonly IShellLauncher _shellLauncher;
    private readonly OverviewViewModel _overview;
    private readonly LibraryViewModel _library;
    private readonly WindowBackdropType _backdropType;
    private readonly Version _currentAppVersion;
    private readonly string _appVersionDisplay;

    private bool _isLoadingConfiguration;

    public string StorageModeDisplay => _state.SettingsService.ModeDisplayName;
    public string DataDirectoryPath => _state.SettingsService.DataDirectory;
    public string AppVersionDisplay => _appVersionDisplay;
    public bool IsBusy => _state.IsBusy;
    internal CleanupDeleteMode CleanupDeleteMode { get; set; } = CleanupDeleteMode.SendToRecycleBin;

    [ObservableProperty] private string _sc2Path = string.Empty;
    [ObservableProperty] private bool _isSc2PathValid;
    [ObservableProperty] private int _themeModeIndex; // 0=Auto, 1=Light, 2=Dark
    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private string _updateStatusText = "点击检查 GitHub 最新版本";

    public AppThemeMode ThemeMode => Enum.IsDefined((AppThemeMode)ThemeModeIndex)
        ? (AppThemeMode)ThemeModeIndex
        : AppThemeMode.Auto;

    public ObservableCollection<string> LibraryPaths { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];

    private const int MaxUiLogEntries = 500;

    public SettingsViewModel(
        AppStateStore state,
        IDialogService dialogs,
        IThemeService themeService,
        IShellLauncher shellLauncher,
        OverviewViewModel overview,
        LibraryViewModel library,
        WindowBackdropType backdropType,
        Version currentAppVersion,
        string appVersionDisplay)
    {
        _state = state;
        _dialogs = dialogs;
        _themeService = themeService;
        _shellLauncher = shellLauncher;
        _overview = overview;
        _library = library;
        _backdropType = backdropType;
        _currentAppVersion = currentAppVersion;
        _appVersionDisplay = appVersionDisplay;

        _state.LogAdded += OnLogAdded;
        _state.Sc2PathChanged += SyncLibraryPathsFromSettings;
    }

    private bool CanExecuteMutatingCommand() => !_state.IsBusy;

    public void NotifyBusyChanged(bool isBusy)
    {
        OnPropertyChanged(nameof(IsBusy));
        ArchiveUnusedModsCommand.NotifyCanExecuteChanged();
        CleanUnmanagedGameFilesCommand.NotifyCanExecuteChanged();
        RemoveLibraryPathCommand.NotifyCanExecuteChanged();
        AddLibraryPathCommand.NotifyCanExecuteChanged();
    }

    public void BeginLoading() => _isLoadingConfiguration = true;
    public void EndLoading() => _isLoadingConfiguration = false;

    public void SyncFromState()
    {
        var resolvedTheme = _state.Settings.ResolveThemeMode();
        _state.Settings.ThemeMode = resolvedTheme;
        _state.Settings.DarkTheme = resolvedTheme == AppThemeMode.Dark;
        ThemeModeIndex = (int)resolvedTheme;
        _themeService.ApplyTheme(resolvedTheme, _backdropType);

        Sc2Path = _state.Settings.StarCraft2Path;
        IsSc2PathValid = StarCraftLocator.IsValidStarCraftDirectory(Sc2Path);
        SyncLibraryPathsFromSettings();
    }

    private void SyncLibraryPathsFromSettings()
    {
        LibraryPaths.Clear();
        foreach (var path in _state.Settings.LibraryPaths)
            LibraryPaths.Add(path);
    }

    partial void OnThemeModeIndexChanged(int value)
    {
        if (_isLoadingConfiguration)
            return;

        var mode = ThemeMode;
        _state.Settings.ThemeMode = mode;
        _state.Settings.DarkTheme = mode == AppThemeMode.Dark;
        _state.SaveSettings();
        _themeService.ApplyTheme(mode, _backdropType);
    }

    [RelayCommand]
    private void BrowseSc2Path()
    {
        var folder = _dialogs.BrowseFolder("选择《星际争霸 II》根目录（包含 StarCraft II.exe）");
        if (!string.IsNullOrWhiteSpace(folder))
            SetSc2Path(folder);
    }

    public void SetSc2Path(string path)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(path))
        {
            _dialogs.ShowWarning("所选目录中未找到 StarCraft II.exe，请重新选择。", "无效目录");
            return;
        }

        Sc2Path = path;
        IsSc2PathValid = true;
        _state.Settings.StarCraft2Path = path;
        _state.SaveSettings();
        _state.NotifySc2PathChanged();
        _overview.RefreshActiveState();
        _state.EmitLog($"已更新游戏目录: {path}");
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task AddLibraryPathAsync()
    {
        var folder = _dialogs.BrowseFolder("选择战役包存放目录");
        if (!string.IsNullOrWhiteSpace(folder))
            await _library.AddLibraryPathFromFolderAsync(folder);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task RemoveLibraryPathAsync(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        LibraryPaths.Remove(folderPath);
        _state.Settings.LibraryPaths = [.. LibraryPaths];
        _state.SaveSettings();
        _state.EmitLog($"已移除战役库目录: {folderPath}");
        await _library.ScanLibraryAsync();
    }

    [RelayCommand]
    private void OpenDataDirectory() =>
        HandleShellLaunch(_shellLauncher.TryOpenDirectory(_state.SettingsService.DataDirectory), "打开目录失败");

    [RelayCommand]
    private void OpenSavesDirectory()
    {
        var savesDir = StarCraftLocator.ResolveSavesDirectory();
        if (string.IsNullOrEmpty(savesDir) || !Directory.Exists(savesDir))
        {
            _dialogs.ShowInfo(
                "未找到《星际争霸 II》存档目录（通常位于“文档\\StarCraft II\\Accounts”）。\n请先启动过一次游戏后再试。",
                "未找到存档目录");
            return;
        }

        if (HandleShellLaunch(_shellLauncher.TryOpenDirectory(savesDir!), "打开存档失败"))
            _state.EmitLog($"已打开游戏存档目录: {savesDir}");
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task ArchiveUnusedModsAsync()
    {
        if (_state.IsBusy || !IsSc2PathValid) return;
        if (!_state.EnsureGameClosed(_dialogs, "整理 Mods 目录")) return;

        _state.SetBusy(true);
        _state.SetStatus("正在整理 Mods 目录...");
        try
        {
            int count = await Task.Run(() =>
                CampaignInstaller.ArchiveUnusedMods(Sc2Path, _state.ActiveState, _state.GetProtectedModNames()));
            var msg = count > 0
                ? $"已将 {count} 个未使用的 .SC2Mod 移至 Mods\\.disabled"
                : "Mods 目录很干净，没有需要停用的旧 Mod";
            _state.SetStatus(msg);
            _state.EmitLog(msg);
        }
        catch (Exception ex)
        {
            _state.SetStatus($"整理失败: {ex.Message}");
            _state.EmitLog($"整理 Mods 失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "整理失败");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task CleanUnmanagedGameFilesAsync()
    {
        if (_state.IsBusy || !IsSc2PathValid) return;
        if (!_state.EnsureGameClosed(_dialogs, "清理游戏目录残留")) return;

        _state.SetBusy(true);
        _state.SetStatus("正在扫描 Maps 与 Mods 目录中的未托管残留...");
        List<UnmanagedGameEntry> items;
        try
        {
            items = await Task.Run(() => GameDirectoryCleaner.FindUnmanagedItems(
                Sc2Path,
                _state.SettingsService.ManifestStore,
                _state.ActiveState,
                _state.Settings.InstalledExtraMods,
                _state.Settings.InstalledLauncherCampaigns,
                _state.ShutdownToken), _state.ShutdownToken);
        }
        catch (OperationCanceledException)
        {
            _state.SetStatus("已取消扫描");
            _state.SetBusy(false);
            return;
        }
        catch (Exception ex)
        {
            _state.SetBusy(false);
            _state.SetStatus($"扫描失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "扫描失败");
            return;
        }
        finally
        {
            if (_state.IsBusy)
                _state.SetBusy(false);
        }

        if (items.Count == 0)
        {
            const string cleanMsg = "游戏 Maps 与 Mods 目录很干净，未发现第三方未托管残留。";
            _state.SetStatus(cleanMsg);
            _state.EmitLog(cleanMsg);
            _dialogs.ShowInfo(
                "未在游戏 Maps 与 Mods 目录中检测到未托管的第三方残留。\n（官方战役槽位与 Koprulu 已托管的战役/Mod 不受影响）",
                "清理游戏目录");
            return;
        }

        long totalBytes = items.Sum(i => i.SizeBytes);
        string sizeText = FormatByteSize(totalBytes);

        var previewLines = items
            .Take(10)
            .Select(i => $"• {i.RelativePath.Replace('/', Path.DirectorySeparatorChar)}（{(i.IsDirectory ? "文件夹，" : "")}{FormatByteSize(i.SizeBytes)}）")
            .ToList();
        if (items.Count > 10)
            previewLines.Add($"• ……另有 {items.Count - 10} 项");

        bool confirmed = _dialogs.ConfirmYesNo(
            $"检测到 {items.Count} 项未受 Koprulu 托管的 Maps/Mods 残留（共 {sizeText}）：\n\n" +
            string.Join("\n", previewLines) +
            "\n\n点击“移入回收站”将清理这些项目（不会影响官方战役槽位与 Koprulu 已安装内容）。",
            "清理未托管 Maps / Mods",
            AppDialogIcon.Warning,
            yesText: "移入回收站",
            noText: "取消");

        if (!confirmed)
        {
            _state.SetStatus("已取消清理游戏目录");
            return;
        }

        _state.SetBusy(true);
        _state.ReportProgress(0, "正在清理未托管 Maps / Mods 残留...");
        var progress = _state.CreateProgressReporter();
        try
        {
            var result = await Task.Run(() => GameDirectoryCleaner.CleanUnmanagedItems(
                Sc2Path,
                items,
                CleanupDeleteMode,
                _state.IsGameRunning,
                progress,
                _state.ShutdownToken), _state.ShutdownToken);

            _overview.RefreshActiveState();
            var modeLabel = CleanupDeleteMode == CleanupDeleteMode.SendToRecycleBin ? "已移入系统回收站" : "已彻底删除";
            var doneMsg = $"已清理 {result.RemovedCount} 项未托管 Maps/Mods 残留（释放 {sizeText}，{modeLabel}）";
            _state.SetStatus(doneMsg);
            _state.EmitLog(doneMsg);
        }
        catch (OperationCanceledException)
        {
            _state.SetStatus("已取消清理游戏目录");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"清理失败: {ex.Message}");
            _state.EmitLog($"清理未托管残留失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "清理失败");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    [RelayCommand]
    private void ResetUiSettings()
    {
        if (!_dialogs.ConfirmYesNo(
                "将把外观主题、窗口尺寸、侧边栏宽度与战役库筛选恢复为默认状态。\n（游戏路径、战役库目录、自定义改名/备注与已装补丁等数据不会受影响）\n\n是否继续？",
                "重置界面设置",
                AppDialogIcon.Question,
                yesText: "重置",
                noText: "取消"))
            return;

        _state.Settings.ResetUiSettings();
        _state.SaveSettings();

        ThemeModeIndex = (int)AppThemeMode.Auto;
        _library.ResetFilters();
        _state.NotifyUiLayoutReset();

        _state.SetStatus("已恢复默认界面设置");
        _state.EmitLog("已恢复默认界面设置");
    }

    [RelayCommand]
    private void OpenReleasesPage() =>
        HandleShellLaunch(_shellLauncher.TryOpenUrl(UpdateChecker.ReleasesPageUrl), "打开网页失败");

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingUpdates) return;

        IsCheckingUpdates = true;
        UpdateStatusText = "正在检查 GitHub 最新版本...";
        try
        {
            var result = await UpdateChecker.CheckLatestReleaseAsync(_currentAppVersion, _state.ShutdownToken);
            if (result.HasUpdate)
            {
                UpdateStatusText = $"发现新版本 {result.LatestTag}（当前 {_appVersionDisplay}）";
                _state.EmitLog($"检查更新: 发现新版本 {result.LatestTag}");
                if (_dialogs.ConfirmYesNo(
                        $"发现新版本 {result.LatestTag}（当前版本 {_appVersionDisplay}）。\n\n是否立即打开 GitHub Releases 下载页面？",
                        "发现新版本",
                        AppDialogIcon.Info,
                        yesText: "前往下载",
                        noText: "稍后"))
                {
                    HandleShellLaunch(_shellLauncher.TryOpenUrl(result.ReleaseUrl), "打开网页失败");
                }
            }
            else
            {
                var latestLabel = string.IsNullOrWhiteSpace(result.LatestTag) ? _appVersionDisplay : result.LatestTag;
                UpdateStatusText = $"已是最新版本 ({latestLabel})";
                _state.EmitLog($"检查更新: 当前已是最新版本 ({_appVersionDisplay})");
                _dialogs.ShowInfo($"当前已是最新版本（{_appVersionDisplay}）。", "检查更新");
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "已取消检查更新";
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"检查更新失败: {ex.Message}";
            _state.EmitLog($"检查更新失败: {ex.Message}");
            _dialogs.ShowWarning(
                $"无法检查更新：{ex.Message}\n\n若 GitHub API 访问受限，可点击右侧按钮直接打开 Releases 页面。",
                "检查更新失败");
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    private bool HandleShellLaunch(ShellLaunchResult result, string failureTitle)
    {
        if (result.Success)
            return true;

        var msg = result.ErrorMessage ?? "操作未能完成。";
        _state.SetStatus(msg);
        _state.EmitLog(msg);

        if (!result.UserCanceled)
            _dialogs.ShowWarning(msg, failureTitle);

        return false;
    }

    private static string FormatByteSize(long bytes) =>
        bytes >= 1024L * 1024L * 1024L
            ? $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
            : $"{bytes / (1024.0 * 1024.0):F1} MB";

    private void OnLogAdded(string line)
    {
        Logs.Insert(0, line);
        while (Logs.Count > MaxUiLogEntries)
            Logs.RemoveAt(Logs.Count - 1);
    }
}
