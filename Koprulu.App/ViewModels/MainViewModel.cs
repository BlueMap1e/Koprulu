using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koprulu.App.Services;
using Koprulu.Core.Models;
using Koprulu.Core.Services;
using Wpf.Ui.Appearance;

namespace Koprulu.App.ViewModels;

public sealed partial class ActiveCampaignCardViewModel : ObservableObject
{
    public CampaignType Campaign { get; }
    public string CampaignName => Campaign.ToDisplayName();

    [ObservableProperty] private string _title = "暴雪原版战役";
    [ObservableProperty] private string _author = "Blizzard";
    [ObservableProperty] private string _version = "-";
    [ObservableProperty] private string _formatBadge = "原版";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool _isCustom;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool _isBusy;

    public bool CanRestore => IsCustom && !IsBusy;

    public ActiveCampaignCardViewModel(CampaignType campaign)
    {
        Campaign = campaign;
    }

    public void UpdateFrom(ActiveCampaignInfo info)
    {
        Title = info.Title;
        Author = info.Author;
        Version = info.Version;
        FormatBadge = info.FormatBadge;
        IsCustom = info.IsCustom;
    }
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly SettingsService _settingsService = new();
    private readonly ISevenZipService _sevenZip;
    private readonly PackageScanner _scanner;
    private readonly PackageImporter _importer = new();
    private readonly CampaignInstaller _installer;
    private readonly IShellLauncher _shellLauncher;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Wpf.Ui.Controls.WindowBackdropType _backdropType;

    private AppSettings _settings = new();
    private Dictionary<CampaignType, ActiveCampaignInfo> _activeState = new();
    private List<CampaignPackage> _allPackages = [];
    private bool _isLoadingConfiguration;

    public event Action? UiLayoutResetRequested;

    public string StorageModeDisplay => _settingsService.ModeDisplayName;
    public string DataDirectoryPath => _settingsService.DataDirectory;

    public static Version CurrentAppVersion =>
        typeof(MainViewModel).Assembly.GetName().Version is { } v
            ? UpdateChecker.NormalizeVersion(v)
            : new Version(1, 2, 1, 0);

    public string AppVersionDisplay =>
        $"v{CurrentAppVersion.Major}.{CurrentAppVersion.Minor}.{CurrentAppVersion.Build}";

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private string _sc2Path = string.Empty;
    [ObservableProperty] private bool _isSc2PathValid;
    [ObservableProperty] private int _themeModeIndex; // 0=Auto, 1=Light, 2=Dark
    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private string _updateStatusText = "点击检查 GitHub 最新版本";

    public AppThemeMode ThemeMode => Enum.IsDefined((AppThemeMode)ThemeModeIndex)
        ? (AppThemeMode)ThemeModeIndex
        : AppThemeMode.Auto;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressPercentage;
    [ObservableProperty] private string _statusMessage = "就绪";

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _campaignFilterIndex; // 0=All, 1=WoL, 2=HotS, 3=LotV, 4=NCO, 5=Unknown
    [ObservableProperty] private int _formatFilterIndex;   // 0=All, 1=CCM, 2=非CCM, 3=Mod补丁, 4=Switcher

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedLauncherMapBannerPath))]
    private CampaignPackage? _selectedPackage;
    [ObservableProperty] private bool _isSelectedNormalCampaign;
    [ObservableProperty] private bool _isSelectedModPatch;
    [ObservableProperty] private bool _isSelectedModInstalled;
    [ObservableProperty] private bool _isSelectedLauncherCampaign;
    [ObservableProperty] private bool _isSelectedLauncherInstalled;
    [ObservableProperty] private bool _hasMultipleSelectedLauncherMaps;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedLauncherMapBannerPath))]
    private string? _selectedLauncherMap;

    public string SelectedLauncherMapBannerPath =>
        !string.IsNullOrWhiteSpace(SelectedLauncherMap)
            ? SelectedLauncherMap
            : (SelectedPackage?.LauncherMapRelativePath ?? string.Empty);
    [ObservableProperty] private bool _isSelectedCampaignUnknown;
    [ObservableProperty] private bool _isSelectedEncrypted;
    [ObservableProperty] private string _selectedEncryptionMessage = string.Empty;
    [ObservableProperty] private bool _isSelectedPartialCampaign;
    [ObservableProperty] private string _selectedPartialCampaignMessage = string.Empty;
    [ObservableProperty] private bool _hasInstalledExtraMods;
    [ObservableProperty] private bool _hasInstalledLauncherCampaigns;
    [ObservableProperty] private string _editTitle = string.Empty;
    [ObservableProperty] private string _editAuthor = string.Empty;
    [ObservableProperty] private string _editVersion = string.Empty;
    [ObservableProperty] private string _editDescription = string.Empty;
    [ObservableProperty] private int _editCampaignIndex;

    public ObservableCollection<ActiveCampaignCardViewModel> ActiveCards { get; } =
    [
        new(CampaignType.WoL),
        new(CampaignType.HotS),
        new(CampaignType.LotV),
        new(CampaignType.NCO)
    ];

    public ObservableCollection<CampaignPackage> FilteredPackages { get; } = [];
    public ObservableCollection<string> SelectedLauncherMaps { get; } = [];
    public ObservableCollection<ActiveExtraModInfo> InstalledExtraMods { get; } = [];
    public ObservableCollection<ActiveLauncherCampaignInfo> InstalledLauncherCampaigns { get; } = [];
    public ObservableCollection<string> LibraryPaths { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];

    public MainViewModel(
        Wpf.Ui.Controls.WindowBackdropType backdropType = Wpf.Ui.Controls.WindowBackdropType.Mica,
        IShellLauncher? shellLauncher = null)
    {
        _backdropType = backdropType;
        _shellLauncher = shellLauncher ?? new ShellLauncher();
        _sevenZip = new SevenZipClient(_settingsService.StoragePaths.ToolsDirectory);
        _scanner = new PackageScanner(Path.Combine(_settingsService.DataDirectory, "scan_cache.json"), _sevenZip);
        _installer = new CampaignInstaller(_sevenZip, _settingsService.ManifestStore);
        LoadConfiguration();
    }

    public (double? Width, double? Height, bool IsMaximized, double? SidebarWidth) GetSavedWindowLayout() =>
        (_settings.WindowWidth, _settings.WindowHeight, _settings.IsWindowMaximized, _settings.SidebarWidth);

    public void SaveWindowLayout(double width, double height, bool isMaximized, double sidebarWidth)
    {
        if (width >= 400 && height >= 300)
        {
            _settings.WindowWidth = Math.Round(width, 0);
            _settings.WindowHeight = Math.Round(height, 0);
        }
        _settings.IsWindowMaximized = isMaximized;
        if (sidebarWidth >= 120)
        {
            _settings.SidebarWidth = Math.Round(sidebarWidth, 0);
        }
        _settingsService.SaveSettings(_settings);
    }

    public void CancelPendingOperations()
    {
        if (!_shutdownCts.IsCancellationRequested)
        {
            _shutdownCts.Cancel();
        }
    }

    private void LoadConfiguration()
    {
        _isLoadingConfiguration = true;
        try
        {
            _settings = _settingsService.LoadSettings();
            _activeState = _settingsService.LoadActiveState();

            var resolvedTheme = _settings.ResolveThemeMode();
            _settings.ThemeMode = resolvedTheme;
            _settings.DarkTheme = resolvedTheme == AppThemeMode.Dark;
            ThemeModeIndex = (int)resolvedTheme;
            ApplyTheme(resolvedTheme, _backdropType);

            var savedNav = _settings.LastWorkspaceNavIndex is 0 or 1 ? _settings.LastWorkspaceNavIndex : 0;
            _settings.LastWorkspaceNavIndex = savedNav;
            SelectedNavIndex = savedNav;
        }
        finally
        {
            _isLoadingConfiguration = false;
        }

        if (string.IsNullOrWhiteSpace(_settings.StarCraft2Path) ||
            !StarCraftLocator.IsValidStarCraftDirectory(_settings.StarCraft2Path))
        {
            var detected = StarCraftLocator.AutoDetectStarCraftDirectory();
            if (!string.IsNullOrEmpty(detected))
            {
                _settings.StarCraft2Path = detected;
                AppendLog($"已自动定位《星际争霸 II》目录: {detected}");
            }
        }

        Sc2Path = _settings.StarCraft2Path;
        IsSc2PathValid = StarCraftLocator.IsValidStarCraftDirectory(Sc2Path);
        if (IsSc2PathValid)
        {
            _settingsService.ManifestStore.MigrateFromLegacyIfNeeded(
                Sc2Path,
                _activeState,
                _settings.InstalledExtraMods,
                _settings.InstalledLauncherCampaigns);
        }

        if (_settings.LibraryPaths.Count == 0)
        {
            var detectedLibs = StarCraftLocator.AutoDetectLibraryPaths(Sc2Path);
            foreach (var lib in detectedLibs)
            {
                _settings.LibraryPaths.Add(lib);
                AppendLog($"已自动添加战役库目录: {lib}");
            }
        }

        LibraryPaths.Clear();
        foreach (var path in _settings.LibraryPaths)
        {
            LibraryPaths.Add(path);
        }

        _settingsService.SaveSettings(_settings);
        RefreshExtraMods();
        RefreshLauncherCampaigns();
        RefreshActiveState();
    }

    public async Task InitializeAsync()
    {
        _ = Task.Run(() =>
        {
            try
            {
                int cleaned = CampaignInstaller.CleanupOrphanStagingDirectories(IsSc2PathValid ? Sc2Path : null);
                if (cleaned > 0)
                {
                    AppendLog($"启动自检：已清理 {cleaned} 个过期临时暂存目录。");
                }
            }
            catch
            {
                // Best-effort startup cleanup
            }
        });

        await ScanLibraryAsync();
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        if (_isLoadingConfiguration || value is not (0 or 1))
            return;

        if (_settings.LastWorkspaceNavIndex != value)
        {
            _settings.LastWorkspaceNavIndex = value;
            _settingsService.SaveSettings(_settings);
        }
    }

    partial void OnThemeModeIndexChanged(int value)
    {
        if (_isLoadingConfiguration)
            return;

        var mode = ThemeMode;
        _settings.ThemeMode = mode;
        _settings.DarkTheme = mode == AppThemeMode.Dark;
        _settingsService.SaveSettings(_settings);
        ApplyTheme(mode, _backdropType);
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilters();
    partial void OnCampaignFilterIndexChanged(int value) => ApplyFilters();
    partial void OnFormatFilterIndexChanged(int value) => ApplyFilters();

    partial void OnSelectedPackageChanged(CampaignPackage? value)
    {
        SelectedLauncherMaps.Clear();
        if (value != null)
        {
            EditTitle = value.Title;
            EditAuthor = value.Author;
            EditVersion = value.Version;
            EditDescription = value.Description;
            EditCampaignIndex = (int)value.Campaign;

            if (value.IsLauncherCampaign)
            {
                foreach (var m in value.SwitcherMapCandidates)
                    SelectedLauncherMaps.Add(m);

                var installed = _settings.InstalledLauncherCampaigns.FirstOrDefault(
                    c => c.Id.Equals(value.Id, StringComparison.OrdinalIgnoreCase));
                var preferred = installed?.LauncherMapRelativePath.Replace('\\', '/');
                SelectedLauncherMap = (!string.IsNullOrEmpty(preferred) && SelectedLauncherMaps.Contains(preferred))
                    ? preferred
                    : (value.LauncherMapRelativePath ?? SelectedLauncherMaps.FirstOrDefault());
            }
            else
            {
                SelectedLauncherMap = null;
            }
        }
        else
        {
            SelectedLauncherMap = null;
        }
        HasMultipleSelectedLauncherMaps = SelectedLauncherMaps.Count > 1;
        UpdateSelectedPackageFlags();
    }

    private bool CanExecuteMutatingCommand() => !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        foreach (var card in ActiveCards)
        {
            card.IsBusy = value;
        }

        InstallPackageCommand.NotifyCanExecuteChanged();
        RestoreCampaignCommand.NotifyCanExecuteChanged();
        UninstallSelectedModPatchCommand.NotifyCanExecuteChanged();
        UninstallExtraModCommand.NotifyCanExecuteChanged();
        UninstallSelectedLauncherCampaignCommand.NotifyCanExecuteChanged();
        UninstallLauncherCampaignCommand.NotifyCanExecuteChanged();
        ScanLibraryCommand.NotifyCanExecuteChanged();
        ArchiveUnusedModsCommand.NotifyCanExecuteChanged();
        RemoveLibraryPathCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedLauncherMapChanged(string? value)
    {
        if (SelectedPackage is not { IsLauncherCampaign: true } pkg || string.IsNullOrWhiteSpace(value))
            return;

        pkg.LauncherMapRelativePath = value;
        var installed = _settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase) ||
                 c.SourcePath.Equals(pkg.SourcePath, StringComparison.OrdinalIgnoreCase));
        if (installed != null)
        {
            var systemRel = value.Replace('/', Path.DirectorySeparatorChar);
            if (!string.Equals(installed.LauncherMapRelativePath, systemRel, StringComparison.OrdinalIgnoreCase))
            {
                installed.LauncherMapRelativePath = systemRel;
                _settingsService.SaveSettings(_settings);
            }
        }
    }

    public void PersistLauncherSelection(ActiveLauncherCampaignInfo? changedInfo = null)
    {
        if (changedInfo != null && !string.IsNullOrWhiteSpace(changedInfo.LauncherMapRelativePath))
        {
            var normalizedRel = changedInfo.LauncherMapRelativePath.Replace('\\', '/');
            var matchingPkg = _allPackages.FirstOrDefault(
                p => p.Id.Equals(changedInfo.Id, StringComparison.OrdinalIgnoreCase) ||
                     p.SourcePath.Equals(changedInfo.SourcePath, StringComparison.OrdinalIgnoreCase));
            if (matchingPkg != null)
            {
                matchingPkg.LauncherMapRelativePath = normalizedRel;
            }

            if (SelectedPackage != null &&
                (SelectedPackage.Id.Equals(changedInfo.Id, StringComparison.OrdinalIgnoreCase) ||
                 SelectedPackage.SourcePath.Equals(changedInfo.SourcePath, StringComparison.OrdinalIgnoreCase)))
            {
                if (SelectedLauncherMaps.Contains(normalizedRel))
                {
                    SelectedLauncherMap = normalizedRel;
                }
                else
                {
                    SelectedPackage.LauncherMapRelativePath = normalizedRel;
                    OnPropertyChanged(nameof(SelectedLauncherMapBannerPath));
                }
            }
        }

        _settingsService.SaveSettings(_settings);
    }

    private void UpdateSelectedPackageFlags()
    {
        IsSelectedNormalCampaign = SelectedPackage?.Kind is PackageKind.Campaign or PackageKind.EncryptedPending;
        IsSelectedModPatch = SelectedPackage?.Kind == PackageKind.ModPatch;
        IsSelectedModInstalled = SelectedPackage is { Kind: PackageKind.ModPatch } pkg &&
                                 _settings.InstalledExtraMods.Any(m => m.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase));
        IsSelectedLauncherCampaign = SelectedPackage?.Kind == PackageKind.LauncherCampaign;
        IsSelectedLauncherInstalled = SelectedPackage is { Kind: PackageKind.LauncherCampaign } lp &&
                                      _settings.InstalledLauncherCampaigns.Any(c => c.Id.Equals(lp.Id, StringComparison.OrdinalIgnoreCase));
        IsSelectedCampaignUnknown = SelectedPackage is { Kind: PackageKind.Campaign, Campaign: CampaignType.Unknown };

        IsSelectedEncrypted = SelectedPackage?.IsEncrypted == true;
        SelectedEncryptionMessage = SelectedPackage is { IsEncrypted: true } encPkg
            ? (!string.IsNullOrEmpty(encPkg.SuggestedPassword)
                ? $"加密压缩包（已从文件名识别密码：{encPkg.SuggestedPassword}，安装时自动尝试）"
                : "加密压缩包：安装时将提示输入解压密码。")
            : string.Empty;

        IsSelectedPartialCampaign = SelectedPackage?.IsPartialCampaignWarning == true;
        SelectedPartialCampaignMessage = SelectedPackage is { IsPartialCampaignWarning: true } partPkg
            ? $"该包仅包含 {partPkg.MapCount} 张地图，属于局部补丁或未完结战役。激活时可选择保留其余已装关卡并直接覆盖，避免误删完整战役。"
            : string.Empty;
    }

    private void RefreshExtraMods()
    {
        InstalledExtraMods.Clear();
        foreach (var mod in _settings.InstalledExtraMods)
        {
            InstalledExtraMods.Add(mod);
        }
        HasInstalledExtraMods = InstalledExtraMods.Count > 0;
        UpdateSelectedPackageFlags();
    }

    private void RefreshLauncherCampaigns()
    {
        InstalledLauncherCampaigns.Clear();
        foreach (var launcher in _settings.InstalledLauncherCampaigns)
        {
            InstalledLauncherCampaigns.Add(launcher);
        }
        HasInstalledLauncherCampaigns = InstalledLauncherCampaigns.Count > 0;
        UpdateSelectedPackageFlags();
    }

    private IEnumerable<string> GetProtectedModNames() =>
        _settings.InstalledExtraMods.SelectMany(m => m.InstalledMods)
            .Concat(_settings.InstalledLauncherCampaigns.SelectMany(c => c.InstalledMods));

    private static void ApplyTheme(AppThemeMode mode, Wpf.Ui.Controls.WindowBackdropType backdropType)
    {
        switch (mode)
        {
            case AppThemeMode.Light:
                ApplicationThemeManager.Apply(ApplicationTheme.Light, backdropType);
                break;
            case AppThemeMode.Dark:
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, backdropType);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                break;
        }
    }

    public void RefreshActiveState()
    {
        if (!IsSc2PathValid) return;

        if (CampaignInstaller.ReconcileStateWithDisk(
                Sc2Path,
                _settings.InstalledExtraMods,
                _settings.InstalledLauncherCampaigns,
                _settingsService.ManifestStore))
        {
            _settingsService.SaveSettings(_settings);
            RefreshExtraMods();
            RefreshLauncherCampaigns();
        }

        _activeState = CampaignInstaller.DetectActiveCampaigns(Sc2Path, _activeState);
        _settingsService.SaveActiveState(_activeState);

        foreach (var card in ActiveCards)
        {
            if (_activeState.TryGetValue(card.Campaign, out var info))
            {
                card.UpdateFrom(info);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    public async Task ScanLibraryAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        ProgressPercentage = 0;
        StatusMessage = "正在扫描战役库...";
        try
        {
            _allPackages = await _scanner.ScanAsync(LibraryPaths, _settings.Overrides, _shutdownCts.Token);
            SyncInstalledLauncherAvailableMaps();
            ApplyFilters();
            var summary = _scanner.LastScanSummary;
            StatusMessage = summary != null
                ? $"扫描完成，共发现 {_allPackages.Count} 个战役包（耗时 {summary.ElapsedMs} ms，缓存命中 {summary.CacheHits} 个 / 扫描 {summary.CacheMisses} 个）"
                : $"扫描完成，共发现 {_allPackages.Count} 个战役包（扫描目录数: {LibraryPaths.Count}）";
            AppendLog(StatusMessage);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "扫描已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描失败: {ex.Message}";
            AppendLog($"错误: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SyncInstalledLauncherAvailableMaps()
    {
        bool changed = false;
        foreach (var installed in _settings.InstalledLauncherCampaigns)
        {
            var pkg = _allPackages.FirstOrDefault(p => p.Id.Equals(installed.Id, StringComparison.OrdinalIgnoreCase));
            if (pkg is { IsLauncherCampaign: true, SwitcherMapCandidates.Count: > 0 })
            {
                var updated = pkg.SwitcherMapCandidates
                    .Select(m => m.Replace('/', Path.DirectorySeparatorChar))
                    .ToList();
                if (!installed.AvailableMaps.SequenceEqual(updated, StringComparer.OrdinalIgnoreCase))
                {
                    installed.AvailableMaps = updated;
                    changed = true;
                }
            }
        }
        if (changed)
        {
            _settingsService.SaveSettings(_settings);
            RefreshLauncherCampaigns();
        }
    }

    private void ApplyFilters()
    {
        var query = SearchQuery.Trim();
        var filtered = _allPackages.Where(p =>
        {
            if (!string.IsNullOrEmpty(query))
            {
                bool match = p.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                             || p.Author.Contains(query, StringComparison.OrdinalIgnoreCase)
                             || Path.GetFileName(p.SourcePath).Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!match) return false;
            }

            if (CampaignFilterIndex > 0)
            {
                var target = CampaignFilterIndex switch
                {
                    1 => CampaignType.WoL,
                    2 => CampaignType.HotS,
                    3 => CampaignType.LotV,
                    4 => CampaignType.NCO,
                    _ => CampaignType.Unknown
                };
                if (p.Campaign != target) return false;
            }

            if (FormatFilterIndex == 1 && (p.Kind != PackageKind.Campaign || p.Format != PackageFormat.Ccm)) return false;
            if (FormatFilterIndex == 2 && (p.Kind != PackageKind.Campaign || p.Format != PackageFormat.Standard)) return false;
            if (FormatFilterIndex == 3 && !p.IsModPatch) return false;
            if (FormatFilterIndex == 4 && !p.IsLauncherCampaign) return false;

            return true;
        }).ToList();

        var previousId = SelectedPackage?.Id;
        FilteredPackages.Clear();
        foreach (var pkg in filtered)
        {
            FilteredPackages.Add(pkg);
        }

        SelectedPackage = FilteredPackages.FirstOrDefault(p => p.Id == previousId)
                          ?? FilteredPackages.FirstOrDefault();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task InstallPackageAsync(CampaignPackage? package)
    {
        var target = package ?? SelectedPackage;
        if (target == null || IsBusy) return;

        if (!IsSc2PathValid)
        {
            AppDialog.ShowWarning("请先在“设置”中指定有效的《星际争霸 II》目录。", "Koprulu");
            SelectedNavIndex = 2;
            return;
        }

        if (target.Kind == PackageKind.Campaign && target.Campaign == CampaignType.Unknown)
        {
            // Fallback: if the user already picked a campaign in the editor panel, auto-save it and continue
            if (SelectedPackage == target && (CampaignType)EditCampaignIndex != CampaignType.Unknown)
            {
                SavePackageMetadata();
            }
            else
            {
                AppDialog.ShowInfo("该战役包尚未识别出所属战役（自由之翼/虫群之心/虚空之遗/诺娃），请先在右侧编辑面板指定分类。", "Koprulu");
                return;
            }
        }

        bool allowWhenGameRunning = false;
        if (StarCraftLocator.IsStarCraftRunning())
        {
            var runningMsg = target.IsModPatch
                ? "检测到《星际争霸 II》正在运行，部署 Mod 补丁可能导致文件被占用失败。\n是否仍要继续？"
                : target.IsLauncherCampaign
                    ? "检测到《星际争霸 II》正在运行，部署 Switcher 战役可能导致文件被占用失败。\n是否仍要继续？"
                    : "检测到《星际争霸 II》正在运行，切换战役可能导致文件被占用失败。\n是否仍要继续？";
            if (!AppDialog.ConfirmYesNo(runningMsg, "游戏正在运行", AppDialogIcon.Warning, "继续", "取消"))
                return;

            allowWhenGameRunning = true;
        }

        bool preserveExistingMaps = false;
        if (target.Kind == PackageKind.Campaign && target.IsPartialCampaignWarning)
        {
            var choice = AppDialog.AskYesNoCancel(
                $"检测到「{target.Title}」仅包含 {target.MapCount} 张地图，可能是局部补丁或未完结战役。\n\n" +
                "• 保留并覆盖：保留当前已安装的其他关卡，仅覆盖本包内的地图（推荐用于更新补丁）\n" +
                "• 清空重装：按常规流程先清空原有战役目录再安装\n" +
                "• 取消：取消本次安装",
                "局部地图补丁提示",
                AppDialogIcon.Warning,
                yesText: "保留并覆盖",
                noText: "清空重装",
                cancelText: "取消");

            if (choice == MessageBoxResult.Cancel)
                return;

            preserveExistingMaps = choice == MessageBoxResult.Yes;
        }

        string? archivePassword = target.SuggestedPassword;
        if (target.IsEncrypted && string.IsNullOrEmpty(archivePassword))
        {
            archivePassword = PasswordPromptWindow.Show(target.Title, isRetry: false);
            if (archivePassword == null)
                return;
        }

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = CreateProgressReporter();

        try
        {
            while (true)
            {
                try
                {
                    if (target.IsEncryptedPending)
                    {
                        var pendingResult = await _installer.InstallEncryptedPendingAsync(
                            target,
                            Sc2Path,
                            _activeState,
                            progress,
                            _shutdownCts.Token,
                            protectedMods: GetProtectedModNames(),
                            archivePassword: archivePassword,
                            allowWhenGameRunning: allowWhenGameRunning);

                        if (pendingResult.ExtraMod is { } resolvedExtra)
                        {
                            _settings.InstalledExtraMods.RemoveAll(m => m.Id.Equals(resolvedExtra.Id, StringComparison.OrdinalIgnoreCase));
                            _settings.InstalledExtraMods.Add(resolvedExtra);
                            _settingsService.SaveSettings(_settings);
                            RefreshExtraMods();
                            AppendLog($"已解密并安装 Mod 补丁: {resolvedExtra.Title}（{string.Join(", ", resolvedExtra.InstalledMods)}）");
                            foreach (var warn in resolvedExtra.ConflictWarnings) AppendLog(warn);
                        }
                        else if (pendingResult.LauncherCampaign is { } resolvedLauncher)
                        {
                            _settings.InstalledLauncherCampaigns.RemoveAll(c => c.Id.Equals(resolvedLauncher.Id, StringComparison.OrdinalIgnoreCase));
                            _settings.InstalledLauncherCampaigns.Add(resolvedLauncher);
                            _settingsService.SaveSettings(_settings);
                            RefreshLauncherCampaigns();
                            AppendLog($"已解密并安装 Switcher 战役: {resolvedLauncher.Title}（入口: {resolvedLauncher.LauncherMapRelativePath}）");
                            foreach (var warn in resolvedLauncher.ConflictWarnings) AppendLog(warn);
                        }
                        else if (pendingResult.ActiveCampaign is { } resolvedActive)
                        {
                            _activeState[resolvedActive.Campaign] = resolvedActive;
                            _settingsService.SaveActiveState(_activeState);
                            RefreshActiveState();
                            AppendLog($"已解密并激活 [{resolvedActive.Campaign.ToShortCode()}] {resolvedActive.Title} ({resolvedActive.FormatBadge})");
                            foreach (var warn in resolvedActive.ConflictWarnings) AppendLog(warn);
                        }
                    }
                    else if (target.IsModPatch)
                    {
                        var extraInfo = await _installer.InstallExtraModAsync(
                            target, Sc2Path, progress, _shutdownCts.Token, archivePassword: archivePassword, allowWhenGameRunning: allowWhenGameRunning);
                        _settings.InstalledExtraMods.RemoveAll(m => m.Id.Equals(extraInfo.Id, StringComparison.OrdinalIgnoreCase));
                        _settings.InstalledExtraMods.Add(extraInfo);
                        _settingsService.SaveSettings(_settings);
                        RefreshExtraMods();
                        AppendLog($"已安装 Mod 补丁: {target.Title}（{string.Join(", ", extraInfo.InstalledMods)}）");
                        foreach (var warn in extraInfo.ConflictWarnings) AppendLog(warn);
                    }
                    else if (target.IsLauncherCampaign)
                    {
                        var launcherInfo = await _installer.InstallLauncherCampaignAsync(
                            target, Sc2Path, progress, _shutdownCts.Token, archivePassword: archivePassword, allowWhenGameRunning: allowWhenGameRunning);
                        _settings.InstalledLauncherCampaigns.RemoveAll(c => c.Id.Equals(launcherInfo.Id, StringComparison.OrdinalIgnoreCase));
                        _settings.InstalledLauncherCampaigns.Add(launcherInfo);
                        _settingsService.SaveSettings(_settings);
                        RefreshLauncherCampaigns();
                        AppendLog($"已安装 Switcher 战役: {target.Title}（入口: {launcherInfo.LauncherMapRelativePath}，Mod: {launcherInfo.InstalledMods.Count} 个）");
                        foreach (var warn in launcherInfo.ConflictWarnings) AppendLog(warn);
                    }
                    else
                    {
                        var activeInfo = await _installer.InstallAsync(
                            target,
                            Sc2Path,
                            _activeState,
                            progress,
                            _shutdownCts.Token,
                            protectedMods: GetProtectedModNames(),
                            archivePassword: archivePassword,
                            preserveExistingMaps: preserveExistingMaps,
                            allowWhenGameRunning: allowWhenGameRunning);
                        _activeState[activeInfo.Campaign] = activeInfo;
                        _settingsService.SaveActiveState(_activeState);
                        RefreshActiveState();
                        var modeTag = preserveExistingMaps ? "增量覆盖" : activeInfo.FormatBadge;
                        AppendLog($"已激活 [{activeInfo.Campaign.ToShortCode()}] {activeInfo.Title} ({modeTag})，部署 Mod: {activeInfo.InstalledMods.Count} 个");
                        foreach (var warn in activeInfo.ConflictWarnings) AppendLog(warn);
                    }

                    break;
                }
                catch (ArchivePasswordException)
                {
                    target.IsEncrypted = true;
                    var retryPwd = PasswordPromptWindow.Show(target.Title, isRetry: true);
                    if (retryPwd == null)
                    {
                        StatusMessage = "已取消安装加密压缩包";
                        AppendLog($"已取消安装加密压缩包: {target.Title}");
                        break;
                    }
                    archivePassword = retryPwd;
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"安装失败: {ex.Message}";
            AppendLog($"安装失败: {ex.Message}");
            AppDialog.ShowError(ex.Message, "安装失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task RestoreCampaignAsync(CampaignType campaign)
    {
        if (IsBusy || !IsSc2PathValid) return;
        if (!EnsureGameClosed("还原原版战役")) return;

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = CreateProgressReporter();

        try
        {
            var info = await _installer.RestoreDefaultAsync(
                campaign, Sc2Path, _activeState, progress, protectedMods: GetProtectedModNames());
            _activeState[campaign] = info;
            _settingsService.SaveActiveState(_activeState);
            RefreshActiveState();
            AppendLog($"已将 {campaign.ToDisplayName()} 还原为暴雪原版（未使用的 Mod 已自动退回）");
        }
        catch (Exception ex)
        {
            StatusMessage = $"还原失败: {ex.Message}";
            AppendLog($"还原失败: {ex.Message}");
            AppDialog.ShowError(ex.Message, "还原失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void FilterByCampaign(CampaignType campaign)
    {
        CampaignFilterIndex = (int)campaign;
        SelectedNavIndex = 1;
    }

    [RelayCommand]
    private void SavePackageMetadata()
    {
        if (SelectedPackage == null) return;

        var ov = new PackageOverride
        {
            Title = EditTitle.Trim(),
            Author = EditAuthor.Trim(),
            Version = EditVersion.Trim(),
            Description = EditDescription.Trim(),
            Campaign = (CampaignType)EditCampaignIndex
        };

        _settings.Overrides[SelectedPackage.Id] = ov;
        _settingsService.SaveSettings(_settings);

        SelectedPackage.Title = string.IsNullOrEmpty(ov.Title) ? SelectedPackage.Title : ov.Title;
        SelectedPackage.Author = string.IsNullOrEmpty(ov.Author) ? SelectedPackage.Author : ov.Author;
        SelectedPackage.Version = string.IsNullOrEmpty(ov.Version) ? SelectedPackage.Version : ov.Version;
        SelectedPackage.Description = ov.Description ?? string.Empty;
        if (ov.Campaign.HasValue && ov.Campaign.Value != CampaignType.Unknown)
            SelectedPackage.Campaign = ov.Campaign.Value;

        ApplyFilters();
        UpdateSelectedPackageFlags();
        StatusMessage = $"已保存 {SelectedPackage.Title} 的自定义信息";
        AppendLog(StatusMessage);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task UninstallSelectedModPatchAsync()
    {
        if (SelectedPackage == null) return;
        var info = _settings.InstalledExtraMods.FirstOrDefault(
            m => m.Id.Equals(SelectedPackage.Id, StringComparison.OrdinalIgnoreCase));
        if (info != null)
        {
            await UninstallExtraModAsync(info);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task UninstallExtraModAsync(ActiveExtraModInfo? modInfo)
    {
        if (modInfo == null || IsBusy || !IsSc2PathValid) return;
        if (!EnsureGameClosed("卸载 Mod 补丁")) return;

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = CreateProgressReporter();

        try
        {
            var remaining = _settings.InstalledExtraMods
                .Where(m => !m.Id.Equals(modInfo.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await _installer.UninstallExtraModAsync(
                modInfo, Sc2Path, _activeState, remaining, progress, _settings.InstalledLauncherCampaigns);
            _settings.InstalledExtraMods = remaining;
            _settingsService.SaveSettings(_settings);
            RefreshExtraMods();
            AppendLog($"已卸载 Mod 补丁: {modInfo.Title}");
        }
        catch (Exception ex)
        {
            StatusMessage = $"卸载失败: {ex.Message}";
            AppendLog($"卸载 Mod 补丁失败: {ex.Message}");
            AppDialog.ShowError(ex.Message, "卸载失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task UninstallSelectedLauncherCampaignAsync()
    {
        if (SelectedPackage == null) return;
        var info = _settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(SelectedPackage.Id, StringComparison.OrdinalIgnoreCase));
        if (info != null)
        {
            await UninstallLauncherCampaignAsync(info);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task UninstallLauncherCampaignAsync(ActiveLauncherCampaignInfo? launcherInfo)
    {
        if (launcherInfo == null || IsBusy || !IsSc2PathValid) return;
        if (!EnsureGameClosed("卸载 Switcher 战役")) return;

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = CreateProgressReporter();

        try
        {
            var remaining = _settings.InstalledLauncherCampaigns
                .Where(c => !c.Id.Equals(launcherInfo.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await _installer.UninstallLauncherCampaignAsync(
                launcherInfo, Sc2Path, _activeState, _settings.InstalledExtraMods, remaining, progress);
            _settings.InstalledLauncherCampaigns = remaining;
            _settingsService.SaveSettings(_settings);
            RefreshLauncherCampaigns();
            AppendLog($"已卸载 Switcher 战役: {launcherInfo.Title}");
        }
        catch (Exception ex)
        {
            StatusMessage = $"卸载失败: {ex.Message}";
            AppendLog($"卸载 Switcher 战役失败: {ex.Message}");
            AppDialog.ShowError(ex.Message, "卸载失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void LaunchSelectedLauncherCampaign()
    {
        if (SelectedPackage == null) return;
        var info = _settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(SelectedPackage.Id, StringComparison.OrdinalIgnoreCase));
        if (info != null)
        {
            LaunchLauncherCampaign(info);
        }
    }

    [RelayCommand]
    private void LaunchLauncherCampaign(ActiveLauncherCampaignInfo? launcherInfo)
    {
        if (launcherInfo == null) return;
        if (!IsSc2PathValid)
        {
            AppDialog.ShowWarning("请先设置有效的《星际争霸 II》目录。", "Koprulu");
            return;
        }

        var result = _shellLauncher.TryLaunchMap(Sc2Path, launcherInfo.LauncherMapRelativePath);
        if (!HandleShellLaunchResult(result, "启动失败"))
            return;

        StatusMessage = $"已通过 SC2Switcher 启动: {launcherInfo.Title}";
        AppendLog($"已通过 SC2Switcher 启动: {launcherInfo.Title}（{launcherInfo.LauncherMapRelativePath}）");
    }

    [RelayCommand]
    private void OpenPackageLocation()
    {
        if (SelectedPackage == null || (!File.Exists(SelectedPackage.SourcePath) && !Directory.Exists(SelectedPackage.SourcePath)))
            return;

        HandleShellLaunchResult(_shellLauncher.TryRevealInExplorer(SelectedPackage.SourcePath), "打开位置失败");
    }

    [RelayCommand]
    private void OpenDataDirectory()
    {
        HandleShellLaunchResult(_shellLauncher.TryOpenDirectory(_settingsService.DataDirectory), "打开目录失败");
    }

    [RelayCommand]
    private void OpenSavesDirectory()
    {
        var savesDir = StarCraftLocator.ResolveSavesDirectory();
        if (string.IsNullOrEmpty(savesDir) || !Directory.Exists(savesDir))
        {
            AppDialog.ShowInfo(
                "未找到《星际争霸 II》存档目录（通常位于“文档\\StarCraft II\\Accounts”）。\n请先启动过一次游戏后再试。",
                "未找到存档目录");
            return;
        }

        if (HandleShellLaunchResult(_shellLauncher.TryOpenDirectory(savesDir), "打开存档失败"))
        {
            AppendLog($"已打开游戏存档目录: {savesDir}");
        }
    }

    [RelayCommand]
    private void OpenOfflineHotkeysGuide()
    {
        var location = StarCraftLocator.ResolveOfflineHotkeyLocation();
        if (location is not { } info)
        {
            AppDialog.ShowInfo("未能定位系统的“文档”目录。", "离线快捷键");
            return;
        }

        string message = info.DefaultHotkeyFileExists
            ? $"Switcher 战役以离线模式运行，快捷键独立保存在文档根目录（不会影响战网账号方案）：\n" +
              $"• 配置文件：{info.DefaultHotkeyFilePath}\n\n" +
              "设置多键「快捷施法」步骤：\n" +
              "1. 用记事本打开 0_Default.SC2Hotkeys\n" +
              "2. 在 [Hotkeys] 下修改 TargetChoose= 行，用英文逗号添加按键，例如：\n" +
              "   TargetChoose=LeftMouseButton,Q,W,E,R,T,A,S,D,F\n" +
              "3. 保存后重启游戏或重开对局生效；改好后切勿再到游戏内界面重绑「选择技能或 AI 目标」，否则多键配置会被覆盖回单键。"
            : $"Switcher 战役以离线模式运行，快捷键独立保存在文档根目录（不会影响战网账号方案）：\n" +
              $"• 目标目录：{info.HotkeysDirectory}\n\n" +
              "当前尚未检测到 0_Default.SC2Hotkeys，可按以下步骤配置多键「快捷施法」：\n" +
              "1. 先启动一次 Switcher 战役，在游戏内「选项 → 快捷键」随意修改并保存一次以生成该文件；\n" +
              "2. 用记事本打开 0_Default.SC2Hotkeys，在 [Hotkeys] 下修改 TargetChoose= 行，例如：\n" +
              "   TargetChoose=LeftMouseButton,Q,W,E,R,T,A,S,D,F\n" +
              "3. 改好后切勿再到游戏内界面重绑「选择技能或 AI 目标」，否则会被覆盖回单键。";

        bool openTarget = AppDialog.ConfirmYesNo(
            message,
            "Switcher 离线快捷键 / 快捷施法",
            AppDialogIcon.Info,
            yesText: info.DefaultHotkeyFileExists ? "定位文件" : "打开目录",
            noText: "关闭");

        if (!openTarget) return;

        if (info.DefaultHotkeyFileExists)
        {
            if (HandleShellLaunchResult(_shellLauncher.TryRevealInExplorer(info.DefaultHotkeyFilePath), "定位快捷键文件失败"))
            {
                AppendLog($"已定位离线快捷键文件: {info.DefaultHotkeyFilePath}");
            }
        }
        else if (HandleShellLaunchResult(_shellLauncher.TryOpenDirectory(info.HotkeysDirectory), "打开快捷键目录失败"))
        {
            AppendLog($"已打开离线快捷键目录: {info.HotkeysDirectory}");
        }
    }

    [RelayCommand]
    private void ResetUiSettings()
    {
        if (!AppDialog.ConfirmYesNo(
                "将把外观主题、窗口尺寸、侧边栏宽度与战役库筛选恢复为默认状态。\n（游戏路径、战役库目录、自定义改名/备注与已装补丁等数据不会受影响）\n\n是否继续？",
                "重置界面设置",
                AppDialogIcon.Question,
                yesText: "重置",
                noText: "取消"))
            return;

        _settings.ResetUiSettings();
        _settingsService.SaveSettings(_settings);

        ThemeModeIndex = (int)AppThemeMode.Auto;
        SearchQuery = string.Empty;
        CampaignFilterIndex = 0;
        FormatFilterIndex = 0;
        UiLayoutResetRequested?.Invoke();

        StatusMessage = "已恢复默认界面设置";
        AppendLog(StatusMessage);
    }

    [RelayCommand]
    private void OpenReleasesPage()
    {
        HandleShellLaunchResult(_shellLauncher.TryOpenUrl(UpdateChecker.ReleasesPageUrl), "打开网页失败");
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingUpdates) return;

        IsCheckingUpdates = true;
        UpdateStatusText = "正在检查 GitHub 最新版本...";
        try
        {
            var result = await UpdateChecker.CheckLatestReleaseAsync(CurrentAppVersion, _shutdownCts.Token);
            if (result.HasUpdate)
            {
                UpdateStatusText = $"发现新版本 {result.LatestTag}（当前 {AppVersionDisplay}）";
                AppendLog($"检查更新: 发现新版本 {result.LatestTag}");
                if (AppDialog.ConfirmYesNo(
                        $"发现新版本 {result.LatestTag}（当前版本 {AppVersionDisplay}）。\n\n是否立即打开 GitHub Releases 下载页面？",
                        "发现新版本",
                        AppDialogIcon.Info,
                        yesText: "前往下载",
                        noText: "稍后"))
                {
                    HandleShellLaunchResult(_shellLauncher.TryOpenUrl(result.ReleaseUrl), "打开网页失败");
                }
            }
            else
            {
                var latestLabel = string.IsNullOrWhiteSpace(result.LatestTag) ? AppVersionDisplay : result.LatestTag;
                UpdateStatusText = $"已是最新版本 ({latestLabel})";
                AppendLog($"检查更新: 当前已是最新版本 ({AppVersionDisplay})");
                AppDialog.ShowInfo($"当前已是最新版本（{AppVersionDisplay}）。", "检查更新");
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText = "已取消检查更新";
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"检查更新失败: {ex.Message}";
            AppendLog($"检查更新失败: {ex.Message}");
            AppDialog.ShowWarning(
                $"无法检查更新：{ex.Message}\n\n若 GitHub API 访问受限，可点击右侧按钮直接打开 Releases 页面。",
                "检查更新失败");
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task ArchiveUnusedModsAsync()
    {
        if (IsBusy || !IsSc2PathValid) return;
        if (!EnsureGameClosed("整理 Mods 目录")) return;

        IsBusy = true;
        StatusMessage = "正在整理 Mods 目录...";
        try
        {
            int count = await Task.Run(() =>
                CampaignInstaller.ArchiveUnusedMods(Sc2Path, _activeState, GetProtectedModNames()));
            StatusMessage = count > 0
                ? $"已将 {count} 个未使用的 .SC2Mod 移至 Mods\\.disabled"
                : "Mods 目录很干净，没有需要停用的旧 Mod";
            AppendLog(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"整理失败: {ex.Message}";
            AppendLog($"整理 Mods 失败: {ex.Message}");
            AppDialog.ShowError(ex.Message, "整理失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void LaunchGame()
    {
        if (!IsSc2PathValid)
        {
            AppDialog.ShowWarning("请先设置有效的《星际争霸 II》目录。", "Koprulu");
            return;
        }

        if (HandleShellLaunchResult(_shellLauncher.TryLaunchGame(Sc2Path), "启动游戏失败"))
        {
            AppendLog("已启动《星际争霸 II》");
        }
    }

    public void SetSc2Path(string path)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(path))
        {
            AppDialog.ShowWarning("所选目录中未找到 StarCraft II.exe，请重新选择。", "无效目录");
            return;
        }

        Sc2Path = path;
        IsSc2PathValid = true;
        _settings.StarCraft2Path = path;
        _settingsService.SaveSettings(_settings);
        RefreshActiveState();
        AppendLog($"已更新游戏目录: {path}");
    }

    public async Task AddLibraryPathAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        if (LibraryPaths.Any(p => p.Equals(folderPath, StringComparison.OrdinalIgnoreCase))) return;

        LibraryPaths.Add(folderPath);
        _settings.LibraryPaths = [.. LibraryPaths];
        _settingsService.SaveSettings(_settings);
        AppendLog($"已添加战役库目录: {folderPath}");
        await ScanLibraryAsync();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task RemoveLibraryPathAsync(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        LibraryPaths.Remove(folderPath);
        _settings.LibraryPaths = [.. LibraryPaths];
        _settingsService.SaveSettings(_settings);
        AppendLog($"已移除战役库目录: {folderPath}");
        await ScanLibraryAsync();
    }

    public async Task ImportDroppedFilesAsync(string[] paths)
    {
        if (IsBusy)
        {
            StatusMessage = "当前有任务正在进行，请稍候完成后再拖入导入。";
            AppendLog(StatusMessage);
            return;
        }

        IsBusy = true;
        ProgressPercentage = 0;
        StatusMessage = "正在分析拖入文件...";
        bool shouldScanAfter = false;

        try
        {
            var classified = await Task.Run(() => PackageImporter.ClassifyDroppedPaths(paths), _shutdownCts.Token);
            var filesToImport = new List<string>(classified.PackageFiles);
            var dirsToImport = new List<string>(classified.PackageDirectories);
            bool libraryPathsAdded = false;

            if (classified.GeneralDirectories.Count > 0)
            {
                var folderPreview = classified.GeneralDirectories.Count == 1
                    ? $"文件夹「{Path.GetFileName(classified.GeneralDirectories[0])}」"
                    : $"{classified.GeneralDirectories.Count} 个文件夹（如「{Path.GetFileName(classified.GeneralDirectories[0])}」）";

                var choice = AppDialog.AskYesNoCancel(
                    $"检测到{folderPreview}不是单个战役包目录：\n\n" +
                    "• 复制进主库：扫描其中的战役包并复制到主战役库（推荐，不依赖原目录）\n" +
                    "• 添加扫描目录：直接将该目录添加到战役库扫描列表\n" +
                    "• 跳过：忽略这些文件夹",
                    "导入文件夹确认",
                    AppDialogIcon.Question,
                    yesText: "复制进主库",
                    noText: "添加扫描目录",
                    cancelText: "跳过");

                if (choice == MessageBoxResult.Yes)
                {
                    StatusMessage = "正在扫描拖入文件夹内的战役包...";
                    var collected = await Task.Run(() =>
                    {
                        var fList = new List<string>();
                        var dList = new List<string>();
                        foreach (var dir in classified.GeneralDirectories)
                        {
                            var (foundFiles, foundDirs) = PackageImporter.CollectImportableItemsFromDirectory(dir, _shutdownCts.Token);
                            fList.AddRange(foundFiles);
                            dList.AddRange(foundDirs);
                        }
                        return (fList, dList);
                    }, _shutdownCts.Token);
                    filesToImport.AddRange(collected.fList);
                    dirsToImport.AddRange(collected.dList);
                }
                else if (choice == MessageBoxResult.No)
                {
                    foreach (var dir in classified.GeneralDirectories)
                    {
                        if (!LibraryPaths.Any(p => p.Equals(dir, StringComparison.OrdinalIgnoreCase)))
                        {
                            LibraryPaths.Add(dir);
                            libraryPathsAdded = true;
                            AppendLog($"已添加战役库目录: {dir}");
                        }
                    }
                    if (libraryPathsAdded)
                    {
                        _settings.LibraryPaths = [.. LibraryPaths];
                        _settingsService.SaveSettings(_settings);
                    }
                }
            }

            if (filesToImport.Count == 0 && dirsToImport.Count == 0)
            {
                if (libraryPathsAdded)
                {
                    shouldScanAfter = true;
                }
                else if (classified.IgnoredCount > 0)
                {
                    StatusMessage = "未检测到可导入的战役包、Mod 或地图文件";
                }
                else
                {
                    StatusMessage = "就绪";
                }
                return;
            }

            var targetLib = LibraryPaths.FirstOrDefault();
            if (string.IsNullOrEmpty(targetLib) || !Directory.Exists(targetLib))
            {
                AppDialog.ShowInfo("请先在“设置”中添加至少一个战役库目录。", "Koprulu");
                if (libraryPathsAdded)
                {
                    shouldScanAfter = true;
                }
                return;
            }

            var progress = CreateProgressReporter();
            var summary = await _importer.ImportAsync(
                filesToImport,
                dirsToImport,
                targetLib,
                progress,
                _shutdownCts.Token);

            if (summary.ImportedItemCount > 0)
            {
                var mb = summary.TotalBytesCopied / (1024.0 * 1024.0);
                var msg = $"已导入 {summary.ImportedItemCount} 个战役包/组件到主战役库（{mb:F1} MB）";
                if (summary.SkippedSameLocationCount > 0)
                    msg += $"，已跳过 {summary.SkippedSameLocationCount} 个已在库中的项目";
                AppendLog(msg);
            }
            else if (summary.SkippedSameLocationCount > 0)
            {
                StatusMessage = "所选项目已在当前战役库中，无需重复导入";
                AppendLog(StatusMessage);
            }
            else
            {
                StatusMessage = "文件夹中未发现可导入的战役包或 Mod";
            }

            shouldScanAfter = true;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "导入已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导入失败: {ex.Message}";
            AppendLog($"导入失败: {ex.Message}");
            AppDialog.ShowError(ex.Message, "导入失败");
        }
        finally
        {
            IsBusy = false;
        }

        if (shouldScanAfter)
        {
            await ScanLibraryAsync();
        }
    }

    public void HandleUnexpectedUiError(string context, Exception ex)
    {
        AppLogger.WriteLine(_settingsService.LogsDirectory, $"[ERROR] {context}: {ex}");
        StatusMessage = $"{context}: {ex.Message}";
        AppendLog(StatusMessage);
        AppDialog.ShowError($"{context}：\n{ex.Message}", "操作失败");
    }

    private bool HandleShellLaunchResult(ShellLaunchResult result, string failureTitle)
    {
        if (result.Success)
            return true;

        var msg = result.ErrorMessage ?? "操作未能完成。";
        StatusMessage = msg;
        AppendLog(msg);

        if (!result.UserCanceled)
        {
            AppDialog.ShowWarning(msg, failureTitle);
        }

        return false;
    }

    private Progress<InstallProgress> CreateProgressReporter() => new(p =>
    {
        ProgressPercentage = p.Percentage;
        StatusMessage = p.Message;
    });

    private bool EnsureGameClosed(string actionDescription)
    {
        if (!StarCraftLocator.IsStarCraftRunning())
            return true;

        AppDialog.ShowWarning($"请先关闭《星际争霸 II》再{actionDescription}。", "游戏正在运行");
        return false;
    }

    private const int MaxUiLogEntries = 500;

    private void AppendLog(string message)
    {
        AppLogger.WriteLine(_settingsService.LogsDirectory, message);
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Application.Current?.Dispatcher.Invoke(() =>
        {
            Logs.Insert(0, line);
            while (Logs.Count > MaxUiLogEntries)
            {
                Logs.RemoveAt(Logs.Count - 1);
            }
        });
    }
}
