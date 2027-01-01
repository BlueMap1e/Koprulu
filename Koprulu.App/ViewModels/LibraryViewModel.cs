using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koprulu.App.Services;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.App.ViewModels;

internal sealed partial class LibraryViewModel : ObservableObject
{
    private readonly AppStateStore _state;
    private readonly IDialogService _dialogs;
    private readonly IShellLauncher _shellLauncher;
    private readonly OverviewViewModel _overview;
    private readonly LibraryImportCoordinator _importCoordinator;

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
    [ObservableProperty] private bool _isSelectedExternalManaged;
    [ObservableProperty] private string _selectedExternalManagedMessage = string.Empty;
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
    [ObservableProperty] private string _editTitle = string.Empty;
    [ObservableProperty] private string _editAuthor = string.Empty;
    [ObservableProperty] private string _editVersion = string.Empty;
    [ObservableProperty] private string _editDescription = string.Empty;
    [ObservableProperty] private int _editCampaignIndex;

    public bool IsBusy => _state.IsBusy;
    public ObservableCollection<CampaignPackage> FilteredPackages { get; } = [];
    public ObservableCollection<string> SelectedLauncherMaps { get; } = [];

    public LibraryViewModel(
        AppStateStore state,
        IDialogService dialogs,
        IShellLauncher shellLauncher,
        OverviewViewModel overview)
    {
        _state = state;
        _dialogs = dialogs;
        _shellLauncher = shellLauncher;
        _overview = overview;
        _importCoordinator = new LibraryImportCoordinator(state, dialogs);

        _state.ExtraModsChanged += UpdateSelectedPackageFlags;
        _state.LauncherCampaignsChanged += UpdateSelectedPackageFlags;
        _overview.LauncherSelectionPersisted += OnOverviewLauncherSelectionPersisted;
        _overview.FilterCampaignRequested += c => CampaignFilterIndex = (int)c;
    }

    private bool CanExecuteMutatingCommand() => !_state.IsBusy;

    public void NotifyBusyChanged(bool isBusy)
    {
        OnPropertyChanged(nameof(IsBusy));
        ScanLibraryCommand.NotifyCanExecuteChanged();
        AddLibraryPathCommand.NotifyCanExecuteChanged();
        InstallPackageCommand.NotifyCanExecuteChanged();
        UninstallSelectedModPatchCommand.NotifyCanExecuteChanged();
        UninstallSelectedLauncherCampaignCommand.NotifyCanExecuteChanged();
    }

    public void ResetFilters()
    {
        SearchQuery = string.Empty;
        CampaignFilterIndex = 0;
        FormatFilterIndex = 0;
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

                var installed = _state.Settings.InstalledLauncherCampaigns.FirstOrDefault(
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
        var installed = _state.Settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase) ||
                 c.SourcePath.Equals(pkg.SourcePath, StringComparison.OrdinalIgnoreCase));
        if (installed != null)
        {
            var systemRel = value.Replace('/', Path.DirectorySeparatorChar);
            if (!string.Equals(installed.LauncherMapRelativePath, systemRel, StringComparison.OrdinalIgnoreCase))
            {
                installed.LauncherMapRelativePath = systemRel;
                _state.SaveSettings();
                _state.NotifyLauncherCampaignsChanged();
            }
        }
    }

    private void OnOverviewLauncherSelectionPersisted(ActiveLauncherCampaignInfo changedInfo)
    {
        if (string.IsNullOrWhiteSpace(changedInfo.LauncherMapRelativePath))
            return;

        var normalizedRel = changedInfo.LauncherMapRelativePath.Replace('\\', '/');
        var matchingPkg = _state.AllPackages.FirstOrDefault(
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
                SelectedLauncherMap = normalizedRel;
            else
            {
                SelectedPackage.LauncherMapRelativePath = normalizedRel;
                OnPropertyChanged(nameof(SelectedLauncherMapBannerPath));
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    public async Task ScanLibraryAsync()
    {
        if (_state.IsBusy) return;

        _state.SetBusy(true);
        _state.ReportProgress(0, "正在扫描战役库...");
        try
        {
            _state.AllPackages = await _state.Scanner.ScanAsync(
                _state.Settings.LibraryPaths, _state.Settings.Overrides, _state.ShutdownToken);
            SyncInstalledLauncherAvailableMaps();
            ApplyFilters();
            var summary = _state.Scanner.LastScanSummary;
            var msg = summary != null
                ? $"扫描完成，共发现 {_state.AllPackages.Count} 个战役包（耗时 {summary.ElapsedMs} ms，缓存命中 {summary.CacheHits} 个 / 扫描 {summary.CacheMisses} 个）"
                : $"扫描完成，共发现 {_state.AllPackages.Count} 个战役包（扫描目录数: {_state.Settings.LibraryPaths.Count}）";
            _state.SetStatus(msg);
            _state.EmitLog(msg);
            _state.NotifyPackagesChanged();
        }
        catch (OperationCanceledException)
        {
            _state.SetStatus("扫描已取消");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"扫描失败: {ex.Message}");
            _state.EmitLog($"错误: {ex.Message}");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task AddLibraryPathAsync()
    {
        var folder = _dialogs.BrowseFolder("选择战役包存放目录");
        if (!string.IsNullOrWhiteSpace(folder))
            await AddLibraryPathFromFolderAsync(folder);
    }

    public async Task AddLibraryPathFromFolderAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        if (_state.Settings.LibraryPaths.Any(p => p.Equals(folderPath, StringComparison.OrdinalIgnoreCase))) return;

        _state.Settings.LibraryPaths.Add(folderPath);
        _state.SaveSettings();
        _state.NotifySc2PathChanged();
        _state.EmitLog($"已添加战役库目录: {folderPath}");
        await ScanLibraryAsync();
    }

    private void SyncInstalledLauncherAvailableMaps()
    {
        bool changed = false;
        foreach (var installed in _state.Settings.InstalledLauncherCampaigns)
        {
            var pkg = _state.AllPackages.FirstOrDefault(p => p.Id.Equals(installed.Id, StringComparison.OrdinalIgnoreCase));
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
            _state.SaveSettings();
            _state.NotifyLauncherCampaignsChanged();
        }
    }

    public void ApplyFilters()
    {
        var query = SearchQuery.Trim();
        var filtered = _state.AllPackages.Where(p =>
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
            if (FormatFilterIndex == 5 && !p.IsExternalManaged) return false;

            return true;
        }).ToList();

        var previousId = SelectedPackage?.Id;
        FilteredPackages.Clear();
        foreach (var pkg in filtered)
            FilteredPackages.Add(pkg);

        SelectedPackage = previousId != null
            ? FilteredPackages.FirstOrDefault(p => p.Id == previousId) ?? FilteredPackages.FirstOrDefault()
            : FilteredPackages.FirstOrDefault();
    }

    private void UpdateSelectedPackageFlags()
    {
        IsSelectedNormalCampaign = SelectedPackage?.Kind is PackageKind.Campaign or PackageKind.EncryptedPending;
        IsSelectedModPatch = SelectedPackage?.Kind == PackageKind.ModPatch;
        IsSelectedModInstalled = SelectedPackage is { Kind: PackageKind.ModPatch } pkg &&
                                 _state.Settings.InstalledExtraMods.Any(m => m.Id.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase));
        IsSelectedLauncherCampaign = SelectedPackage?.Kind == PackageKind.LauncherCampaign;
        IsSelectedLauncherInstalled = SelectedPackage is { Kind: PackageKind.LauncherCampaign } lp &&
                                      _state.Settings.InstalledLauncherCampaigns.Any(c => c.Id.Equals(lp.Id, StringComparison.OrdinalIgnoreCase));
        IsSelectedExternalManaged = SelectedPackage?.IsExternalManaged == true;
        SelectedExternalManagedMessage = SelectedPackage is { IsExternalManaged: true } extPkg
            ? (extPkg.ExternalManagementNotice ?? "该包使用外置启动器或专用补丁协议，Koprulu 不接管部署。")
            : string.Empty;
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

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task InstallPackageAsync(CampaignPackage? pkg)
    {
        var target = pkg ?? SelectedPackage;
        if (target == null || _state.IsBusy) return;

        if (target.IsExternalManaged)
        {
            var notice = target.ExternalManagementNotice
                ?? $"「{target.Title}」使用外置启动器或专用补丁协议，Koprulu 不予部署。";
            _state.SetStatus($"已拦截非通用协议包: {target.Title}");
            _state.EmitLog($"已拦截部署 [{target.FormatBadge}] {target.Title}：{notice}");
            _dialogs.ShowInfo(notice, $"暂不直接部署（{target.FormatBadge}）");
            return;
        }

        if (!_state.IsSc2PathValid)
        {
            _dialogs.ShowWarning("请先在“设置”中指定有效的《星际争霸 II》目录。", "Koprulu");
            _state.RequestNavigate(2);
            return;
        }

        if (target.Kind == PackageKind.Campaign && target.Campaign == CampaignType.Unknown)
        {
            if (SelectedPackage == target && (CampaignType)EditCampaignIndex != CampaignType.Unknown)
                SavePackageMetadata();
            else
            {
                _dialogs.ShowInfo("该战役包尚未识别出所属战役（自由之翼/虫群之心/虚空之遗/诺娃），请先在右侧编辑面板指定分类。", "Koprulu");
                return;
            }
        }

        bool allowWhenGameRunning = false;
        if (_state.IsGameRunning())
        {
            var runningMsg = target.IsModPatch
                ? "检测到《星际争霸 II》正在运行，部署 Mod 补丁可能导致文件被占用失败。\n是否仍要继续？"
                : target.IsLauncherCampaign
                    ? "检测到《星际争霸 II》正在运行，部署 Switcher 战役可能导致文件被占用失败。\n是否仍要继续？"
                    : "检测到《星际争霸 II》正在运行，切换战役可能导致文件被占用失败。\n是否仍要继续？";
            if (!_dialogs.ConfirmYesNo(runningMsg, "游戏正在运行", AppDialogIcon.Warning, "继续", "取消"))
                return;

            allowWhenGameRunning = true;
        }

        bool preserveExistingMaps = false;
        if (target.Kind == PackageKind.Campaign && target.IsPartialCampaignWarning)
        {
            var decision = PromptPartialPatchDecision(target);
            if (decision is null)
                return;

            preserveExistingMaps = decision.Value;
        }

        CampaignType? pendingFallbackCampaign =
            target.IsEncryptedPending &&
            SelectedPackage == target &&
            (CampaignType)EditCampaignIndex != CampaignType.Unknown
                ? (CampaignType)EditCampaignIndex
                : null;

        string? archivePassword = target.SuggestedPassword;
        if (target.IsEncrypted && string.IsNullOrEmpty(archivePassword))
        {
            archivePassword = _dialogs.PromptPassword(target.Title, isRetry: false);
            if (archivePassword == null)
                return;
        }

        _state.SetBusy(true);
        _state.ReportProgress(0, $"正在安装 {target.Title}...");
        var progress = _state.CreateProgressReporter();

        try
        {
            while (true)
            {
                try
                {
                    if (target.IsEncryptedPending)
                    {
                        var pendingResult = await _state.Installer.InstallEncryptedPendingAsync(
                            target, _state.Sc2Path, _state.ActiveState, progress, _state.ShutdownToken,
                            protectedMods: _state.GetProtectedModNames(), archivePassword: archivePassword,
                            campaignResolver: pendingFallbackCampaign.HasValue ? _ => pendingFallbackCampaign.Value : null,
                            partialPatchDecider: PromptPartialPatchDecisionAsync,
                            allowWhenGameRunning: allowWhenGameRunning);

                        if (pendingResult.ExtraMod is { } resolvedExtra)
                        {
                            _state.Settings.InstalledExtraMods.RemoveAll(m => m.Id.Equals(resolvedExtra.Id, StringComparison.OrdinalIgnoreCase));
                            _state.Settings.InstalledExtraMods.Add(resolvedExtra);
                            _state.SaveSettings();
                            _state.NotifyExtraModsChanged();
                            _state.EmitLog($"已解密并安装 Mod 补丁: {resolvedExtra.Title}（{string.Join(", ", resolvedExtra.InstalledMods)}）");
                            foreach (var warn in resolvedExtra.ConflictWarnings) _state.EmitLog(warn);
                        }
                        else if (pendingResult.LauncherCampaign is { } resolvedLauncher)
                        {
                            _state.Settings.InstalledLauncherCampaigns.RemoveAll(c => c.Id.Equals(resolvedLauncher.Id, StringComparison.OrdinalIgnoreCase));
                            _state.Settings.InstalledLauncherCampaigns.Add(resolvedLauncher);
                            _state.SaveSettings();
                            _state.NotifyLauncherCampaignsChanged();
                            _state.EmitLog($"已解密并安装 Switcher 战役: {resolvedLauncher.Title}（入口: {resolvedLauncher.LauncherMapRelativePath}）");
                            foreach (var warn in resolvedLauncher.ConflictWarnings) _state.EmitLog(warn);
                        }
                        else if (pendingResult.ActiveCampaign is { } resolvedActive)
                        {
                            _state.ActiveState[resolvedActive.Campaign] = resolvedActive;
                            _state.SaveActiveState();
                            _overview.RefreshActiveState();
                            _state.EmitLog($"已解密并激活 [{resolvedActive.Campaign.ToShortCode()}] {resolvedActive.Title} ({resolvedActive.FormatBadge})");
                            foreach (var warn in resolvedActive.ConflictWarnings) _state.EmitLog(warn);
                        }
                    }
                    else if (target.IsModPatch)
                    {
                        var extraInfo = await _state.Installer.InstallExtraModAsync(
                            target, _state.Sc2Path, progress, _state.ShutdownToken, archivePassword: archivePassword, allowWhenGameRunning: allowWhenGameRunning);
                        _state.Settings.InstalledExtraMods.RemoveAll(m => m.Id.Equals(extraInfo.Id, StringComparison.OrdinalIgnoreCase));
                        _state.Settings.InstalledExtraMods.Add(extraInfo);
                        _state.SaveSettings();
                        _state.NotifyExtraModsChanged();
                        _state.EmitLog($"已安装 Mod 补丁: {target.Title}（{string.Join(", ", extraInfo.InstalledMods)}）");
                        foreach (var warn in extraInfo.ConflictWarnings) _state.EmitLog(warn);
                    }
                    else if (target.IsLauncherCampaign)
                    {
                        var launcherInfo = await _state.Installer.InstallLauncherCampaignAsync(
                            target, _state.Sc2Path, progress, _state.ShutdownToken, archivePassword: archivePassword, allowWhenGameRunning: allowWhenGameRunning);
                        _state.Settings.InstalledLauncherCampaigns.RemoveAll(c => c.Id.Equals(launcherInfo.Id, StringComparison.OrdinalIgnoreCase));
                        _state.Settings.InstalledLauncherCampaigns.Add(launcherInfo);
                        _state.SaveSettings();
                        _state.NotifyLauncherCampaignsChanged();
                        _state.EmitLog($"已安装 Switcher 战役: {target.Title}（入口: {launcherInfo.LauncherMapRelativePath}，Mod: {launcherInfo.InstalledMods.Count} 个）");
                        foreach (var warn in launcherInfo.ConflictWarnings) _state.EmitLog(warn);
                    }
                    else
                    {
                        var activeInfo = await _state.Installer.InstallAsync(
                            target, _state.Sc2Path, _state.ActiveState, progress, _state.ShutdownToken,
                            protectedMods: _state.GetProtectedModNames(), archivePassword: archivePassword,
                            preserveExistingMaps: preserveExistingMaps, allowWhenGameRunning: allowWhenGameRunning);
                        _state.ActiveState[activeInfo.Campaign] = activeInfo;
                        _state.SaveActiveState();
                        _overview.RefreshActiveState();
                        var modeTag = preserveExistingMaps ? "增量覆盖" : activeInfo.FormatBadge;
                        _state.EmitLog($"已激活 [{activeInfo.Campaign.ToShortCode()}] {activeInfo.Title} ({modeTag})，部署 Mod: {activeInfo.InstalledMods.Count} 个");
                        foreach (var warn in activeInfo.ConflictWarnings) _state.EmitLog(warn);
                    }

                    break;
                }
                catch (ArchivePasswordException)
                {
                    target.IsEncrypted = true;
                    var retryPwd = _dialogs.PromptPassword(target.Title, isRetry: true);
                    if (retryPwd == null)
                    {
                        _state.SetStatus("已取消安装加密压缩包");
                        _state.EmitLog($"已取消安装加密压缩包: {target.Title}");
                        break;
                    }
                    archivePassword = retryPwd;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _state.SetStatus($"已取消安装: {target.Title}");
            _state.EmitLog($"已取消安装: {target.Title}");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"安装失败: {ex.Message}");
            _state.EmitLog($"安装失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "安装失败");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    private bool? PromptPartialPatchDecision(CampaignPackage package)
    {
        var choice = _dialogs.AskYesNoCancel(
            $"检测到「{package.Title}」仅包含 {package.MapCount} 张地图，可能是局部补丁或未完结战役。\n\n" +
            "• 保留并覆盖：保留当前已安装的其他关卡，仅覆盖本包内的地图（推荐用于更新补丁）\n" +
            "• 清空重装：按常规流程先清空原有战役目录再安装\n" +
            "• 取消：取消本次安装",
            "局部地图补丁提示",
            AppDialogIcon.Warning,
            yesText: "保留并覆盖",
            noText: "清空重装",
            cancelText: "取消");

        return choice switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null
        };
    }

    private Task<bool?> PromptPartialPatchDecisionAsync(CampaignPackage package)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(() => PromptPartialPatchDecision(package)).Task;

        return Task.FromResult(PromptPartialPatchDecision(package));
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

        _state.Settings.Overrides[SelectedPackage.Id] = ov;
        _state.SaveSettings();

        SelectedPackage.Title = string.IsNullOrEmpty(ov.Title) ? SelectedPackage.Title : ov.Title;
        SelectedPackage.Author = string.IsNullOrEmpty(ov.Author) ? SelectedPackage.Author : ov.Author;
        SelectedPackage.Version = string.IsNullOrEmpty(ov.Version) ? SelectedPackage.Version : ov.Version;
        SelectedPackage.Description = ov.Description ?? string.Empty;
        if (ov.Campaign.HasValue && ov.Campaign.Value != CampaignType.Unknown)
            SelectedPackage.Campaign = ov.Campaign.Value;

        ApplyFilters();
        UpdateSelectedPackageFlags();
        var msg = $"已保存 {SelectedPackage.Title} 的自定义信息";
        _state.SetStatus(msg);
        _state.EmitLog(msg);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task UninstallSelectedModPatchAsync()
    {
        if (SelectedPackage == null) return;
        var info = _state.Settings.InstalledExtraMods.FirstOrDefault(
            m => m.Id.Equals(SelectedPackage.Id, StringComparison.OrdinalIgnoreCase));
        if (info != null)
            await _overview.UninstallExtraModAsync(info);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task UninstallSelectedLauncherCampaignAsync()
    {
        if (SelectedPackage == null) return;
        var info = _state.Settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(SelectedPackage.Id, StringComparison.OrdinalIgnoreCase));
        if (info != null)
            await _overview.UninstallLauncherCampaignByModelAsync(info);
    }

    [RelayCommand]
    private void LaunchSelectedLauncherCampaign()
    {
        if (SelectedPackage == null) return;
        var info = _state.Settings.InstalledLauncherCampaigns.FirstOrDefault(
            c => c.Id.Equals(SelectedPackage.Id, StringComparison.OrdinalIgnoreCase));
        if (info != null)
            _overview.LaunchLauncherCampaignByModel(info);
    }

    [RelayCommand]
    private void OpenPackageLocation()
    {
        if (SelectedPackage == null || (!File.Exists(SelectedPackage.SourcePath) && !Directory.Exists(SelectedPackage.SourcePath)))
            return;

        var res = _shellLauncher.TryRevealInExplorer(SelectedPackage.SourcePath);
        if (!res.Success && !res.UserCanceled)
        {
            var msg = res.ErrorMessage ?? "操作未能完成。";
            _state.SetStatus(msg);
            _state.EmitLog(msg);
            _dialogs.ShowWarning(msg, "打开位置失败");
        }
    }

    public async Task ImportDroppedFilesAsync(string[] paths)
    {
        if (await _importCoordinator.ImportDroppedFilesAsync(paths))
            await ScanLibraryAsync();
    }
}
