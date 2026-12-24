using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koprulu.Core.Models;
using Koprulu.Core.Services;
using Wpf.Ui.Appearance;

namespace Koprulu.App.ViewModels;

public sealed partial class ActiveCampaignCardViewModel : ObservableObject
{
    public CampaignType Campaign { get; }
    public string CampaignName => Campaign.ToDisplayName();
    public string ShortCode => Campaign.ToShortCode();

    [ObservableProperty] private string _title = "暴雪原版战役";
    [ObservableProperty] private string _author = "Blizzard";
    [ObservableProperty] private string _version = "-";
    [ObservableProperty] private string _formatBadge = "原版";
    [ObservableProperty] private bool _isCustom;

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
    private readonly PackageScanner _scanner = new();
    private readonly CampaignInstaller _installer = new();

    private AppSettings _settings = new();
    private Dictionary<CampaignType, ActiveCampaignInfo> _activeState = new();
    private List<CampaignPackage> _allPackages = [];

    public string StorageModeDisplay => _settingsService.ModeDisplayName;
    public string DataDirectoryPath => _settingsService.DataDirectory;

    [ObservableProperty] private int _selectedNavIndex;
    [ObservableProperty] private string _sc2Path = string.Empty;
    [ObservableProperty] private bool _isSc2PathValid;
    [ObservableProperty] private bool _isDarkTheme = true;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressPercentage;
    [ObservableProperty] private string _statusMessage = "就绪";

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _campaignFilterIndex; // 0=All, 1=WoL, 2=HotS, 3=LotV, 4=NCO, 5=Unknown
    [ObservableProperty] private int _formatFilterIndex;   // 0=All, 1=CCM, 2=非CCM, 3=Mod补丁, 4=Switcher

    [ObservableProperty] private CampaignPackage? _selectedPackage;
    [ObservableProperty] private bool _isSelectedNormalCampaign;
    [ObservableProperty] private bool _isSelectedModPatch;
    [ObservableProperty] private bool _isSelectedModInstalled;
    [ObservableProperty] private bool _isSelectedLauncherCampaign;
    [ObservableProperty] private bool _isSelectedLauncherInstalled;
    [ObservableProperty] private bool _hasMultipleSelectedLauncherMaps;
    [ObservableProperty] private string? _selectedLauncherMap;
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

    public MainViewModel()
    {
        LoadConfiguration();
    }

    private void LoadConfiguration()
    {
        _settings = _settingsService.LoadSettings();
        _activeState = _settingsService.LoadActiveState();

        IsDarkTheme = _settings.DarkTheme;
        ApplyTheme(IsDarkTheme);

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
        await ScanLibraryAsync();
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _settings.DarkTheme = value;
        _settingsService.SaveSettings(_settings);
        ApplyTheme(value);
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

    partial void OnSelectedLauncherMapChanged(string? value)
    {
        if (SelectedPackage is not { IsLauncherCampaign: true } pkg || string.IsNullOrWhiteSpace(value))
            return;

        pkg.LauncherMapRelativePath = value;
        var installed = _settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase));
        if (installed != null)
        {
            var systemRel = value.Replace('/', Path.DirectorySeparatorChar);
            if (!string.Equals(installed.LauncherMapRelativePath, systemRel, StringComparison.OrdinalIgnoreCase))
            {
                installed.LauncherMapRelativePath = systemRel;
                _settingsService.SaveSettings(_settings);
                RefreshLauncherCampaigns();
            }
        }
    }

    public void PersistLauncherSelection()
    {
        _settingsService.SaveSettings(_settings);
    }

    private void UpdateSelectedPackageFlags()
    {
        IsSelectedNormalCampaign = SelectedPackage?.Kind == PackageKind.Campaign;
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

    private static void ApplyTheme(bool dark)
    {
        ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
    }

    public void RefreshActiveState()
    {
        if (!IsSc2PathValid) return;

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

    [RelayCommand]
    public async Task ScanLibraryAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        ProgressPercentage = 0;
        StatusMessage = "正在扫描战役库...";
        try
        {
            _allPackages = await _scanner.ScanAsync(LibraryPaths, _settings.Overrides);
            SyncInstalledLauncherAvailableMaps();
            ApplyFilters();
            StatusMessage = $"扫描完成，共发现 {_allPackages.Count} 个战役包（扫描目录数: {LibraryPaths.Count}）";
            AppendLog(StatusMessage);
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

    [RelayCommand]
    private async Task InstallPackageAsync(CampaignPackage? package)
    {
        var target = package ?? SelectedPackage;
        if (target == null || IsBusy) return;

        if (!IsSc2PathValid)
        {
            MessageBox.Show("请先在“设置”中指定有效的《星际争霸 II》目录。", "Koprulu", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                MessageBox.Show("该战役包尚未识别出所属战役（自由之翼/虫群之心/虚空之遗/诺娃），请先在右侧编辑面板指定分类。", "Koprulu", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }

        if (StarCraftLocator.IsStarCraftRunning())
        {
            var confirm = MessageBox.Show(
                target.IsModPatch
                    ? "检测到《星际争霸 II》正在运行，部署 Mod 补丁可能导致文件被占用失败。\n是否仍要继续？"
                    : target.IsLauncherCampaign
                        ? "检测到《星际争霸 II》正在运行，部署 Switcher 战役可能导致文件被占用失败。\n是否仍要继续？"
                        : "检测到《星际争霸 II》正在运行，切换战役可能导致文件被占用失败。\n是否仍要继续？",
                "游戏正在运行",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        bool preserveExistingMaps = false;
        if (target.Kind == PackageKind.Campaign && target.IsPartialCampaignWarning)
        {
            var choice = MessageBox.Show(
                $"检测到「{target.Title}」仅包含 {target.MapCount} 张地图，可能是局部补丁或未完结战役。\n\n" +
                "• 点击【是】：保留当前已安装的其他关卡，仅覆盖本包内的地图（推荐用于更新补丁）\n" +
                "• 点击【否】：按常规流程先清空原有战役目录再安装\n" +
                "• 点击【取消】：取消本次安装",
                "局部地图补丁提示",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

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
        var progress = new Progress<InstallProgress>(p =>
        {
            ProgressPercentage = p.Percentage;
            StatusMessage = p.Message;
        });

        try
        {
            while (true)
            {
                try
                {
                    if (target.IsModPatch)
                    {
                        var extraInfo = await _installer.InstallExtraModAsync(
                            target, Sc2Path, progress, archivePassword: archivePassword);
                        _settings.InstalledExtraMods.RemoveAll(m => m.Id.Equals(extraInfo.Id, StringComparison.OrdinalIgnoreCase));
                        _settings.InstalledExtraMods.Add(extraInfo);
                        _settingsService.SaveSettings(_settings);
                        RefreshExtraMods();
                        AppendLog($"已安装 Mod 补丁: {target.Title}（{string.Join(", ", extraInfo.InstalledMods)}）");
                    }
                    else if (target.IsLauncherCampaign)
                    {
                        var launcherInfo = await _installer.InstallLauncherCampaignAsync(
                            target, Sc2Path, progress, archivePassword: archivePassword);
                        _settings.InstalledLauncherCampaigns.RemoveAll(c => c.Id.Equals(launcherInfo.Id, StringComparison.OrdinalIgnoreCase));
                        _settings.InstalledLauncherCampaigns.Add(launcherInfo);
                        _settingsService.SaveSettings(_settings);
                        RefreshLauncherCampaigns();
                        AppendLog($"已安装 Switcher 战役: {target.Title}（入口: {launcherInfo.LauncherMapRelativePath}，Mod: {launcherInfo.InstalledMods.Count} 个）");
                    }
                    else
                    {
                        var activeInfo = await _installer.InstallAsync(
                            target,
                            Sc2Path,
                            _activeState,
                            progress,
                            protectedMods: GetProtectedModNames(),
                            archivePassword: archivePassword,
                            preserveExistingMaps: preserveExistingMaps);
                        _activeState[target.Campaign] = activeInfo;
                        _settingsService.SaveActiveState(_activeState);
                        RefreshActiveState();
                        var modeTag = preserveExistingMaps ? "增量覆盖" : target.FormatBadge;
                        AppendLog($"已激活 [{target.Campaign.ToShortCode()}] {target.Title} ({modeTag})，部署 Mod: {activeInfo.InstalledMods.Count} 个");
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
            MessageBox.Show(ex.Message, "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreCampaignAsync(CampaignType campaign)
    {
        if (IsBusy || !IsSc2PathValid) return;

        if (StarCraftLocator.IsStarCraftRunning())
        {
            MessageBox.Show("请先关闭《星际争霸 II》再还原原版战役。", "游戏正在运行", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = new Progress<InstallProgress>(p =>
        {
            ProgressPercentage = p.Percentage;
            StatusMessage = p.Message;
        });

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
            MessageBox.Show(ex.Message, "还原失败", MessageBoxButton.OK, MessageBoxImage.Error);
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

    [RelayCommand]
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

    [RelayCommand]
    private async Task UninstallExtraModAsync(ActiveExtraModInfo? modInfo)
    {
        if (modInfo == null || IsBusy || !IsSc2PathValid) return;

        if (StarCraftLocator.IsStarCraftRunning())
        {
            MessageBox.Show("请先关闭《星际争霸 II》再卸载 Mod 补丁。", "游戏正在运行", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = new Progress<InstallProgress>(p =>
        {
            ProgressPercentage = p.Percentage;
            StatusMessage = p.Message;
        });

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
            MessageBox.Show(ex.Message, "卸载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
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

    [RelayCommand]
    private async Task UninstallLauncherCampaignAsync(ActiveLauncherCampaignInfo? launcherInfo)
    {
        if (launcherInfo == null || IsBusy || !IsSc2PathValid) return;

        if (StarCraftLocator.IsStarCraftRunning())
        {
            MessageBox.Show("请先关闭《星际争霸 II》再卸载 Switcher 战役。", "游戏正在运行", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        ProgressPercentage = 0;
        var progress = new Progress<InstallProgress>(p =>
        {
            ProgressPercentage = p.Percentage;
            StatusMessage = p.Message;
        });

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
            MessageBox.Show(ex.Message, "卸载失败", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show("请先设置有效的《星际争霸 II》目录。", "Koprulu", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!StarCraftLocator.LaunchMap(Sc2Path, launcherInfo.LauncherMapRelativePath))
        {
            MessageBox.Show(
                $"未找到入口地图 Maps\\{launcherInfo.LauncherMapRelativePath} 或 SC2Switcher，请尝试重新安装该 Switcher 战役。",
                "启动失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        StatusMessage = $"已通过 SC2Switcher 启动: {launcherInfo.Title}";
        AppendLog($"已通过 SC2Switcher 启动: {launcherInfo.Title}（{launcherInfo.LauncherMapRelativePath}）");
    }

    [RelayCommand]
    private void OpenPackageLocation()
    {
        if (SelectedPackage == null || !File.Exists(SelectedPackage.SourcePath) && !Directory.Exists(SelectedPackage.SourcePath))
            return;

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{SelectedPackage.SourcePath}\"",
            UseShellExecute = true
        });
    }

    [RelayCommand]
    private void OpenDataDirectory()
    {
        Directory.CreateDirectory(_settingsService.DataDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{_settingsService.DataDirectory}\"",
            UseShellExecute = true
        });
    }

    [RelayCommand]
    private async Task ArchiveUnusedModsAsync()
    {
        if (IsBusy || !IsSc2PathValid) return;

        if (StarCraftLocator.IsStarCraftRunning())
        {
            MessageBox.Show("请先关闭《星际争霸 II》再整理 Mods 目录。", "游戏正在运行", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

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
            MessageBox.Show(ex.Message, "整理失败", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show("请先设置有效的《星际争霸 II》目录。", "Koprulu", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StarCraftLocator.LaunchGame(Sc2Path);
        AppendLog("已启动《星际争霸 II》");
    }

    public void SetSc2Path(string path)
    {
        if (!StarCraftLocator.IsValidStarCraftDirectory(path))
        {
            MessageBox.Show("所选目录中未找到 StarCraft II.exe，请重新选择。", "无效目录", MessageBoxButton.OK, MessageBoxImage.Warning);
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

    [RelayCommand]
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
        var archives = paths.Where(p =>
            (PackageScanner.IsSupportedArchive(p)
             || p.EndsWith(".SC2Mod", StringComparison.OrdinalIgnoreCase)
             || p.EndsWith(".SC2Map", StringComparison.OrdinalIgnoreCase))
            && File.Exists(p)).ToList();
        if (archives.Count == 0) return;

        var targetLib = LibraryPaths.FirstOrDefault();
        if (string.IsNullOrEmpty(targetLib) || !Directory.Exists(targetLib))
        {
            MessageBox.Show("请先在“设置”中添加至少一个战役库目录。", "Koprulu", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        foreach (var archive in archives)
        {
            var dest = Path.Combine(targetLib, Path.GetFileName(archive));
            if (!archive.Equals(dest, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(archive, dest, overwrite: true);
                AppendLog($"已导入压缩包到战役库: {Path.GetFileName(archive)}");
            }
        }

        await ScanLibraryAsync();
    }

    private void AppendLog(string message)
    {
        AppLogger.WriteLine(_settingsService.LogsDirectory, message);
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Application.Current?.Dispatcher.Invoke(() => Logs.Insert(0, line));
    }
}
