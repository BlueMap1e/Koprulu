using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koprulu.App.Services;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.App.ViewModels;

internal sealed partial class OverviewViewModel : ObservableObject
{
    private readonly AppStateStore _state;
    private readonly IDialogService _dialogs;
    private readonly IShellLauncher _shellLauncher;

    public ObservableCollection<ActiveCampaignCardViewModel> ActiveCards { get; } =
    [
        new(CampaignType.WoL),
        new(CampaignType.HotS),
        new(CampaignType.LotV),
        new(CampaignType.NCO)
    ];

    public ObservableCollection<ActiveExtraModInfo> InstalledExtraMods { get; } = [];
    public ObservableCollection<LauncherCampaignItemViewModel> InstalledLauncherCampaigns { get; } = [];

    [ObservableProperty] private bool _hasInstalledExtraMods;
    [ObservableProperty] private bool _hasInstalledLauncherCampaigns;

    public event Action<CampaignType>? FilterCampaignRequested;
    public event Action<ActiveLauncherCampaignInfo>? LauncherSelectionPersisted;

    public OverviewViewModel(AppStateStore state, IDialogService dialogs, IShellLauncher shellLauncher)
    {
        _state = state;
        _dialogs = dialogs;
        _shellLauncher = shellLauncher;

        _state.ActiveStateChanged += RefreshActiveCardsFromState;
        _state.ExtraModsChanged += RefreshExtraMods;
        _state.LauncherCampaignsChanged += SyncOrRefreshLauncherCampaigns;
    }

    private bool CanExecuteMutatingCommand() => !_state.IsBusy;

    public void NotifyBusyChanged(bool isBusy)
    {
        foreach (var card in ActiveCards)
            card.IsBusy = isBusy;

        RestoreCampaignCommand.NotifyCanExecuteChanged();
        UninstallExtraModCommand.NotifyCanExecuteChanged();
        UninstallLauncherCampaignCommand.NotifyCanExecuteChanged();
    }

    public void RefreshActiveState()
    {
        if (!_state.IsSc2PathValid) return;

        if (CampaignInstaller.ReconcileStateWithDisk(
                _state.Sc2Path,
                _state.Settings.InstalledExtraMods,
                _state.Settings.InstalledLauncherCampaigns,
                _state.SettingsService.ManifestStore))
        {
            _state.SaveSettings();
            RefreshExtraMods();
            RefreshLauncherCampaigns();
        }

        _state.ActiveState = CampaignInstaller.DetectActiveCampaigns(_state.Sc2Path, _state.ActiveState);
        _state.SaveActiveState();
        RefreshActiveCardsFromState();
    }

    public void RefreshExtraMods()
    {
        InstalledExtraMods.Clear();
        foreach (var mod in _state.Settings.InstalledExtraMods)
            InstalledExtraMods.Add(mod);
        HasInstalledExtraMods = InstalledExtraMods.Count > 0;
    }

    public void RefreshLauncherCampaigns()
    {
        InstalledLauncherCampaigns.Clear();
        foreach (var launcher in _state.Settings.InstalledLauncherCampaigns)
            InstalledLauncherCampaigns.Add(new LauncherCampaignItemViewModel(launcher));
        HasInstalledLauncherCampaigns = InstalledLauncherCampaigns.Count > 0;
    }

    private void SyncOrRefreshLauncherCampaigns()
    {
        if (InstalledLauncherCampaigns.Count != _state.Settings.InstalledLauncherCampaigns.Count ||
            !InstalledLauncherCampaigns.Select(x => x.Id).SequenceEqual(_state.Settings.InstalledLauncherCampaigns.Select(x => x.Id), StringComparer.OrdinalIgnoreCase))
        {
            RefreshLauncherCampaigns();
            return;
        }

        foreach (var item in InstalledLauncherCampaigns)
            item.SyncFromModel();
    }

    private void RefreshActiveCardsFromState()
    {
        foreach (var card in ActiveCards)
        {
            if (_state.ActiveState.TryGetValue(card.Campaign, out var info))
                card.UpdateFrom(info);
        }
    }

    [RelayCommand]
    private void FilterByCampaign(CampaignType campaign)
    {
        FilterCampaignRequested?.Invoke(campaign);
        _state.RequestNavigate(1);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    private async Task RestoreCampaignAsync(CampaignType campaign)
    {
        if (_state.IsBusy || !_state.IsSc2PathValid) return;
        if (!_state.EnsureGameClosed(_dialogs, "还原原版战役")) return;

        _state.SetBusy(true);
        _state.ReportProgress(0, $"正在还原 {campaign.ToDisplayName()}...");
        var progress = _state.CreateProgressReporter();

        try
        {
            var info = await _state.Installer.RestoreDefaultAsync(
                campaign, _state.Sc2Path, _state.ActiveState, progress, protectedMods: _state.GetProtectedModNames());
            _state.ActiveState[campaign] = info;
            _state.SaveActiveState();
            RefreshActiveState();
            _state.EmitLog($"已将 {campaign.ToDisplayName()} 还原为暴雪原版（未使用的 Mod 已自动退回）");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"还原失败: {ex.Message}");
            _state.EmitLog($"还原失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "还原失败");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    public async Task UninstallExtraModAsync(ActiveExtraModInfo? modInfo)
    {
        if (modInfo == null || _state.IsBusy || !_state.IsSc2PathValid) return;
        if (!_state.EnsureGameClosed(_dialogs, "卸载 Mod 补丁")) return;

        _state.SetBusy(true);
        _state.ReportProgress(0, $"正在卸载 {modInfo.Title}...");
        var progress = _state.CreateProgressReporter();

        try
        {
            var remaining = _state.Settings.InstalledExtraMods
                .Where(m => !m.Id.Equals(modInfo.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await _state.Installer.UninstallExtraModAsync(
                modInfo, _state.Sc2Path, _state.ActiveState, remaining, progress, _state.Settings.InstalledLauncherCampaigns);
            _state.Settings.InstalledExtraMods = remaining;
            _state.SaveSettings();
            _state.NotifyExtraModsChanged();
            _state.EmitLog($"已卸载 Mod 补丁: {modInfo.Title}");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"卸载失败: {ex.Message}");
            _state.EmitLog($"卸载 Mod 补丁失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "卸载失败");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteMutatingCommand))]
    public async Task UninstallLauncherCampaignAsync(LauncherCampaignItemViewModel? item)
    {
        if (item == null) return;
        await UninstallLauncherCampaignByModelAsync(item.Model);
    }

    public async Task UninstallLauncherCampaignByModelAsync(ActiveLauncherCampaignInfo? launcherInfo)
    {
        if (launcherInfo == null || _state.IsBusy || !_state.IsSc2PathValid) return;
        if (!_state.EnsureGameClosed(_dialogs, "卸载 Switcher 战役")) return;

        _state.SetBusy(true);
        _state.ReportProgress(0, $"正在卸载 {launcherInfo.Title}...");
        var progress = _state.CreateProgressReporter();

        try
        {
            var remaining = _state.Settings.InstalledLauncherCampaigns
                .Where(c => !c.Id.Equals(launcherInfo.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            await _state.Installer.UninstallLauncherCampaignAsync(
                launcherInfo, _state.Sc2Path, _state.ActiveState, _state.Settings.InstalledExtraMods, remaining, progress);
            _state.Settings.InstalledLauncherCampaigns = remaining;
            _state.SaveSettings();
            _state.NotifyLauncherCampaignsChanged();
            _state.EmitLog($"已卸载 Switcher 战役: {launcherInfo.Title}");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"卸载失败: {ex.Message}");
            _state.EmitLog($"卸载 Switcher 战役失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "卸载失败");
        }
        finally
        {
            _state.SetBusy(false);
        }
    }

    [RelayCommand]
    private void LaunchLauncherCampaign(LauncherCampaignItemViewModel? item)
    {
        if (item != null)
            LaunchLauncherCampaignByModel(item.Model);
    }

    public void LaunchLauncherCampaignByModel(ActiveLauncherCampaignInfo? launcherInfo)
    {
        if (launcherInfo == null) return;
        if (!_state.IsSc2PathValid)
        {
            _dialogs.ShowWarning("请先设置有效的《星际争霸 II》目录。", "Koprulu");
            return;
        }

        var result = _shellLauncher.TryLaunchMap(_state.Sc2Path, launcherInfo.LauncherMapRelativePath);
        if (!result.Success)
        {
            var msg = result.ErrorMessage ?? "操作未能完成。";
            _state.SetStatus(msg);
            _state.EmitLog(msg);
            if (!result.UserCanceled)
                _dialogs.ShowWarning(msg, "启动失败");
            return;
        }

        _state.SetStatus($"已通过 SC2Switcher 启动: {launcherInfo.Title}");
        _state.EmitLog($"已通过 SC2Switcher 启动: {launcherInfo.Title}（{launcherInfo.LauncherMapRelativePath}）");
    }

    public void PersistLauncherSelection(LauncherCampaignItemViewModel? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.LauncherMapRelativePath))
            return;

        item.Model.LauncherMapRelativePath = item.LauncherMapRelativePath;
        _state.SaveSettings();
        LauncherSelectionPersisted?.Invoke(item.Model);
    }

    [RelayCommand]
    private void OpenOfflineHotkeysGuide()
    {
        var location = StarCraftLocator.ResolveOfflineHotkeyLocation();
        if (location is not { } info)
        {
            _dialogs.ShowInfo("未能定位系统的“文档”目录。", "离线快捷键");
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

        bool openTarget = _dialogs.ConfirmYesNo(
            message,
            "Switcher 离线快捷键 / 快捷施法",
            AppDialogIcon.Info,
            yesText: info.DefaultHotkeyFileExists ? "定位文件" : "打开目录",
            noText: "关闭");

        if (!openTarget) return;

        var launchResult = info.DefaultHotkeyFileExists
            ? _shellLauncher.TryRevealInExplorer(info.DefaultHotkeyFilePath)
            : _shellLauncher.TryOpenDirectory(info.HotkeysDirectory);

        if (launchResult.Success)
        {
            _state.EmitLog(info.DefaultHotkeyFileExists
                ? $"已定位离线快捷键文件: {info.DefaultHotkeyFilePath}"
                : $"已打开离线快捷键目录: {info.HotkeysDirectory}");
        }
        else if (!launchResult.UserCanceled)
        {
            _dialogs.ShowWarning(launchResult.ErrorMessage ?? "操作未能完成。", info.DefaultHotkeyFileExists ? "定位快捷键文件失败" : "打开快捷键目录失败");
        }
    }
}
