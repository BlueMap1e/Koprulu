using System.IO.Compression;
using System.Windows;
using Koprulu.App;
using Koprulu.App.Services;
using Koprulu.App.ViewModels;
using Koprulu.Core.Models;
using Koprulu.Core.Services;
using Wpf.Ui.Controls;

namespace Koprulu.Tests.ViewModels;

public sealed class AppViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public AppViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluVmTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                PathSafety.DeleteDirectoryNoFollow(_tempRoot);
        }
        catch { /* Best-effort cleanup */ }
    }

    [Fact]
    public void BusyState_DisablesMutatingCommandsAcrossAllViewModels()
    {
        var (vm, _, _, _) = CreateIsolatedMainViewModel("Busy");

        Assert.True(vm.Library.ScanLibraryCommand.CanExecute(null));
        Assert.True(vm.Library.AddLibraryPathCommand.CanExecute(null));
        Assert.True(vm.Library.InstallPackageCommand.CanExecute(null));
        Assert.True(vm.Overview.RestoreCampaignCommand.CanExecute(CampaignType.WoL));
        Assert.True(vm.Settings.ArchiveUnusedModsCommand.CanExecute(null));
        Assert.True(vm.Settings.CleanUnmanagedGameFilesCommand.CanExecute(null));

        // Simulate busy state via internal state store notification
        var stateField = typeof(MainViewModel).GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var state = (AppStateStore)stateField.GetValue(vm)!;
        state.SetBusy(true);

        Assert.True(vm.IsBusy);
        Assert.False(vm.Library.ScanLibraryCommand.CanExecute(null));
        Assert.False(vm.Library.AddLibraryPathCommand.CanExecute(null));
        Assert.False(vm.Library.InstallPackageCommand.CanExecute(null));
        Assert.False(vm.Overview.RestoreCampaignCommand.CanExecute(CampaignType.WoL));
        Assert.False(vm.Settings.ArchiveUnusedModsCommand.CanExecute(null));
        Assert.False(vm.Settings.CleanUnmanagedGameFilesCommand.CanExecute(null));

        state.SetBusy(false);
        Assert.True(vm.Library.ScanLibraryCommand.CanExecute(null));
    }

    [Fact]
    public async Task SwitcherEntrySelection_SyncsBidirectionallyBetweenOverviewAndLibraryBanner()
    {
        var (vm, sc2Root, libDir, _) = CreateIsolatedMainViewModel("SwitcherSync");
        CreateZipIn(libDir, "MultiEntrySwitcher.zip", new Dictionary<string, string>
        {
            ["Maps/myswitcher/Launcher_Start.SC2Map"] = "entry-1",
            ["Maps/myswitcher/Mission_02.SC2Map"] = "entry-2"
        });

        await vm.Library.ScanLibraryAsync();
        var pkg = Assert.Single(vm.Library.FilteredPackages);
        Assert.True(pkg.IsLauncherCampaign);
        Assert.Equal("myswitcher/Launcher_Start.SC2Map", vm.Library.SelectedLauncherMapBannerPath);

        // Install via LibraryViewModel
        await vm.Library.InstallPackageCommand.ExecuteAsync(pkg);
        var overviewItem = Assert.Single(vm.Overview.InstalledLauncherCampaigns);

        // 1. Change in Library -> updates Overview item
        vm.Library.SelectedLauncherMap = "myswitcher/Mission_02.SC2Map";
        Assert.Equal("myswitcher/Mission_02.SC2Map", vm.Library.SelectedLauncherMapBannerPath);
        Assert.Equal(@"myswitcher\Mission_02.SC2Map", overviewItem.LauncherMapRelativePath);

        // 2. Change in Overview -> updates Library banner & SelectedLauncherMap
        overviewItem.LauncherMapRelativePath = @"myswitcher\Launcher_Start.SC2Map";
        vm.Overview.PersistLauncherSelection(overviewItem);
        Assert.Equal("myswitcher/Launcher_Start.SC2Map", vm.Library.SelectedLauncherMap);
        Assert.Equal("myswitcher/Launcher_Start.SC2Map", vm.Library.SelectedLauncherMapBannerPath);
        Assert.True(Directory.Exists(sc2Root));
    }

    [Fact]
    public void LaunchGame_HandlesUacCancel1223Gracefully_WithoutWarningDialog()
    {
        var fakeLauncher = new FakeShellLauncher
        {
            NextResult = new ShellLaunchResult(false, UserCanceled: true, ErrorMessage: "已取消管理员授权启动")
        };
        var fakeDialogs = new FakeDialogService();
        var (vm, _, _, _) = CreateIsolatedMainViewModel("UacCancel", shellLauncher: fakeLauncher, dialogs: fakeDialogs);

        vm.LaunchGameCommand.Execute(null);

        Assert.Empty(fakeDialogs.Warnings);
        Assert.Contains("已取消", vm.StatusMessage);
    }

    [Fact]
    public void LaunchGame_ShowsWarningOnNonCancelLaunchError()
    {
        var fakeLauncher = new FakeShellLauncher
        {
            NextResult = new ShellLaunchResult(false, UserCanceled: false, ErrorMessage: "无法启动游戏: 找不到文件")
        };
        var fakeDialogs = new FakeDialogService();
        var (vm, _, _, _) = CreateIsolatedMainViewModel("LaunchErr", shellLauncher: fakeLauncher, dialogs: fakeDialogs);

        vm.LaunchGameCommand.Execute(null);

        Assert.Single(fakeDialogs.Warnings);
        Assert.Contains("无法启动游戏", vm.StatusMessage);
    }

    [Fact]
    public async Task LibraryFiltering_AndMetadataOverridePersistence_WorkCorrectly()
    {
        var (vm, _, libDir, settingsService) = CreateIsolatedMainViewModel("FilterAndMeta");
        CreateZipIn(libDir, "AlphaWoL.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=Alpha\nauthor=Alice\nversion=1.0\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "m1"
        });
        CreateZipIn(libDir, "BetaHotS(非CCM).zip", new Dictionary<string, string>
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "m2"
        });

        await vm.Library.ScanLibraryAsync();
        Assert.Equal(2, vm.Library.FilteredPackages.Count);

        vm.Library.SearchQuery = "Alpha";
        Assert.Single(vm.Library.FilteredPackages);

        vm.Library.SearchQuery = "";
        vm.Library.CampaignFilterIndex = (int)CampaignType.HotS;
        Assert.Single(vm.Library.FilteredPackages);
        Assert.Equal("BetaHotS", vm.Library.FilteredPackages[0].Title);

        vm.Library.ResetFilters();
        Assert.Equal(2, vm.Library.FilteredPackages.Count);

        vm.Library.SelectedPackage = vm.Library.FilteredPackages.Single(p => p.Title == "BetaHotS");
        vm.Library.EditTitle = "CustomBeta";
        vm.Library.EditAuthor = "Bob";
        vm.Library.EditVersion = "2.5";
        vm.Library.SavePackageMetadataCommand.Execute(null);

        var reloaded = settingsService.LoadSettings();
        Assert.Equal("CustomBeta", reloaded.Overrides[vm.Library.SelectedPackage!.Id].Title);
    }

    [Fact]
    public async Task AddAndRemoveLibraryPaths_UpdatesSettingsAndRescans()
    {
        var (vm, _, _, settingsService) = CreateIsolatedMainViewModel("LibPaths");
        var extraLib = Path.Combine(_tempRoot, "ExtraLib");
        Directory.CreateDirectory(extraLib);
        CreateZipIn(extraLib, "ExtraCamp.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/nova/nova01.SC2Map"] = "nova"
        });

        await vm.Library.AddLibraryPathFromFolderAsync(extraLib);
        Assert.Contains(extraLib, vm.Settings.LibraryPaths);
        Assert.Single(vm.Library.FilteredPackages, p => p.Title == "ExtraCamp");

        await vm.Settings.RemoveLibraryPathCommand.ExecuteAsync(extraLib);
        Assert.DoesNotContain(extraLib, vm.Settings.LibraryPaths);
        Assert.Empty(vm.Library.FilteredPackages);
        Assert.DoesNotContain(extraLib, settingsService.LoadSettings().LibraryPaths);
    }

    [Fact]
    public void SetSc2Path_RejectsInvalidFolder_AndAcceptsValidFolder()
    {
        var fakeDialogs = new FakeDialogService();
        var (vm, _, _, _) = CreateIsolatedMainViewModel("SetSc2", dialogs: fakeDialogs);

        var invalidDir = Path.Combine(_tempRoot, "NotSc2");
        Directory.CreateDirectory(invalidDir);
        vm.Settings.SetSc2Path(invalidDir);
        Assert.Single(fakeDialogs.Warnings);

        var newValidDir = Path.Combine(_tempRoot, "ValidSc2_2");
        Directory.CreateDirectory(Path.Combine(newValidDir, "Maps", "Campaign"));
        Directory.CreateDirectory(Path.Combine(newValidDir, "Mods"));
        File.WriteAllText(Path.Combine(newValidDir, "StarCraft II.exe"), "mock");

        vm.Settings.SetSc2Path(newValidDir);
        Assert.Equal(newValidDir, vm.Settings.Sc2Path);
        Assert.True(vm.IsSc2PathValid);
    }

    [Fact]
    public void ResetUiSettings_ResetsThemeAndFilters_WhilePreservingSc2AndLibraryPaths()
    {
        var fakeDialogs = new FakeDialogService { NextConfirm = true };
        var fakeTheme = new FakeThemeService();
        var (vm, sc2Root, libDir, _) = CreateIsolatedMainViewModel("ResetUi", dialogs: fakeDialogs, themeService: fakeTheme);

        vm.Settings.ThemeModeIndex = (int)AppThemeMode.Dark;
        vm.Library.SearchQuery = "something";
        vm.Library.CampaignFilterIndex = 2;

        bool layoutEventFired = false;
        vm.UiLayoutResetRequested += () => layoutEventFired = true;

        vm.Settings.ResetUiSettingsCommand.Execute(null);

        Assert.True(layoutEventFired);
        Assert.Equal((int)AppThemeMode.Auto, vm.Settings.ThemeModeIndex);
        Assert.Equal(string.Empty, vm.Library.SearchQuery);
        Assert.Equal(0, vm.Library.CampaignFilterIndex);
        Assert.Equal(sc2Root, vm.Settings.Sc2Path);
        Assert.Contains(libDir, vm.Settings.LibraryPaths);
    }

    [Fact]
    public async Task ImportDroppedFilesAsync_NotifiesInsteadOfSilentReturn_WhenBusy()
    {
        var (vm, _, _, _) = CreateIsolatedMainViewModel("DropBusy");
        var stateField = typeof(MainViewModel).GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var state = (AppStateStore)stateField.GetValue(vm)!;
        state.SetBusy(true);

        await vm.ImportDroppedFilesAsync([@"D:\Fake.zip"]);

        Assert.Contains("当前有任务正在进行", vm.StatusMessage);
        Assert.Contains(vm.Settings.Logs, l => l.Contains("当前有任务正在进行"));
    }

    [Fact]
    public void Overview_FilterByCampaign_NavigatesToLibraryAndSetsFilter()
    {
        var (vm, _, _, _) = CreateIsolatedMainViewModel("NavFilter");
        vm.SelectedNavIndex = 0;

        vm.Overview.FilterByCampaignCommand.Execute(CampaignType.LotV);

        Assert.Equal(1, vm.SelectedNavIndex);
        Assert.Equal((int)CampaignType.LotV, vm.Library.CampaignFilterIndex);
    }

    [Fact]
    public void LauncherCampaignItemViewModel_SyncFromModel_NotifiesAvailableMapsChanges()
    {
        var model = new ActiveLauncherCampaignInfo
        {
            Id = "pkg-1",
            Title = "MultiSwitcher",
            Campaign = CampaignType.WoL,
            SourcePath = @"C:\Lib\MultiSwitcher.zip",
            LauncherMapRelativePath = @"camp\m1.SC2Map",
            AvailableMaps = [@"camp\m1.SC2Map", @"camp\m2.SC2Map"]
        };

        var item = new LauncherCampaignItemViewModel(model);
        var changedProps = new List<string>();
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null)
                changedProps.Add(e.PropertyName);
        };

        // No-op sync should not emit spurious PropertyChanged notifications
        item.SyncFromModel();
        Assert.Empty(changedProps);

        // Model.AvailableMaps replaced after rescan + selection updated
        var initialListRef = item.AvailableMaps;
        model.AvailableMaps = [@"camp\m1.SC2Map", @"camp\m2.SC2Map", @"camp\m3.SC2Map"];
        model.LauncherMapRelativePath = @"camp\m3.SC2Map";

        item.SyncFromModel();

        Assert.Contains(nameof(LauncherCampaignItemViewModel.AvailableMaps), changedProps);
        Assert.Contains(nameof(LauncherCampaignItemViewModel.LauncherMapRelativePath), changedProps);
        Assert.NotSame(initialListRef, item.AvailableMaps);
        Assert.Equal([@"camp\m1.SC2Map", @"camp\m2.SC2Map", @"camp\m3.SC2Map"], item.AvailableMaps);
        Assert.Equal(@"camp\m3.SC2Map", item.LauncherMapRelativePath);

        // In-place mutation of Model.AvailableMaps also produces a fresh snapshot + notification
        changedProps.Clear();
        var secondListRef = item.AvailableMaps;
        model.AvailableMaps.RemoveAt(0);

        item.SyncFromModel();

        Assert.Single(changedProps, nameof(LauncherCampaignItemViewModel.AvailableMaps));
        Assert.NotSame(secondListRef, item.AvailableMaps);
        Assert.Equal([@"camp\m2.SC2Map", @"camp\m3.SC2Map"], item.AvailableMaps);
    }

    [Fact]
    public void Overview_OpenOfflineHotkeysGuide_PromptsAndOpensHotkeysDirectory()
    {
        var expectedLocation = StarCraftLocator.ResolveOfflineHotkeyLocation();

        // 1. User declines prompt -> confirmation shown, shell launcher not invoked
        var declineDialogs = new FakeDialogService { NextConfirm = false };
        var declineLauncher = new FakeShellLauncher();
        var (declineVm, _, _, _) = CreateIsolatedMainViewModel("HotkeysGuideDecline", shellLauncher: declineLauncher, dialogs: declineDialogs);

        declineVm.Overview.OpenOfflineHotkeysGuideCommand.Execute(null);

        Assert.Empty(declineDialogs.Errors);
        Assert.Empty(declineDialogs.Warnings);
        Assert.Empty(declineLauncher.OpenedPaths);

        if (expectedLocation is { } info)
        {
            var confirm = Assert.Single(declineDialogs.Confirmations);
            Assert.Equal("Switcher 离线快捷键 / 快捷施法", confirm.Title);
            Assert.Equal(info.DefaultHotkeyFileExists ? "定位文件" : "打开目录", confirm.YesText);
            Assert.Contains(
                info.DefaultHotkeyFileExists ? info.DefaultHotkeyFilePath : info.HotkeysDirectory,
                confirm.Message);

            // 2. User accepts prompt -> confirmation shown and fake launcher receives expected target
            var acceptDialogs = new FakeDialogService { NextConfirm = true };
            var acceptLauncher = new FakeShellLauncher();
            var (acceptVm, _, _, _) = CreateIsolatedMainViewModel("HotkeysGuideAccept", shellLauncher: acceptLauncher, dialogs: acceptDialogs);

            acceptVm.Overview.OpenOfflineHotkeysGuideCommand.Execute(null);

            Assert.Single(acceptDialogs.Confirmations);
            var opened = Assert.Single(acceptLauncher.OpenedPaths);
            Assert.Equal(
                info.DefaultHotkeyFileExists ? info.DefaultHotkeyFilePath : info.HotkeysDirectory,
                opened);
            Assert.Empty(acceptDialogs.Errors);
            Assert.Empty(acceptDialogs.Warnings);
        }
        else
        {
            Assert.Single(declineDialogs.Infos);
            Assert.Empty(declineDialogs.Confirmations);
        }
    }

    [Fact]
    public async Task Overview_UninstallExtraMod_AndRestoreCampaign_UpdateStateAndCards()
    {
        var (vm, sc2Root, libDir, _) = CreateIsolatedMainViewModel("OverviewLifecycle");
        CreateZipIn(libDir, "BaseWol.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=BaseWol\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "wol-map"
        });
        CreateZipIn(libDir, "ExtraPatch.zip", new Dictionary<string, string>
        {
            ["Mods/ExtraSkin.SC2Mod"] = "skin-mod"
        });

        await vm.Library.ScanLibraryAsync();
        var wolPkg = vm.Library.FilteredPackages.Single(p => p.Title == "BaseWol");
        var modPkg = vm.Library.FilteredPackages.Single(p => p.Title == "ExtraPatch");

        await vm.Library.InstallPackageCommand.ExecuteAsync(wolPkg);
        await vm.Library.InstallPackageCommand.ExecuteAsync(modPkg);

        var wolCard = vm.Overview.ActiveCards.Single(c => c.Campaign == CampaignType.WoL);
        Assert.True(wolCard.IsCustom);
        Assert.Equal("BaseWol", wolCard.Title);
        var extraItem = Assert.Single(vm.Overview.InstalledExtraMods);

        await vm.Overview.UninstallExtraModCommand.ExecuteAsync(extraItem);
        Assert.Empty(vm.Overview.InstalledExtraMods);
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Mods\ExtraSkin.SC2Mod")));

        await vm.Overview.RestoreCampaignCommand.ExecuteAsync(CampaignType.WoL);
        Assert.False(wolCard.IsCustom);
        Assert.Equal("暴雪原版战役", wolCard.Title);
    }

    [Fact]
    public async Task Library_InstallEncryptedPendingPackage_PromptsPasswordAndDeploysModPatch()
    {
        var fakeDialogs = new FakeDialogService { NextPassword = "vm-secret" };
        var (vm, sc2Root, libDir, _) = CreateIsolatedMainViewModel("VmEncPending", dialogs: fakeDialogs);

        var srcDir = Path.Combine(_tempRoot, "EncPendingSrc");
        Directory.CreateDirectory(Path.Combine(srcDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(srcDir, @"Mods\VmPatch.SC2Mod"), "vm-mod");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "VmEncTools"));
        var exe = sevenZip.EnsureToolExtracted();
        var archivePath = Path.Combine(libDir, "HiddenVmPack.7z");
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = srcDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "a", "-y", "-pvm-secret", "-mhe=on", archivePath, "*" })
            psi.ArgumentList.Add(arg);
        using (var proc = System.Diagnostics.Process.Start(psi)!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        await vm.Library.ScanLibraryAsync();
        var pkg = Assert.Single(vm.Library.FilteredPackages);
        Assert.Equal(PackageKind.EncryptedPending, pkg.Kind);

        await vm.Library.InstallPackageCommand.ExecuteAsync(pkg);
        Assert.Single(vm.Overview.InstalledExtraMods);
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Mods\VmPatch.SC2Mod")));
    }

    [Fact]
    public async Task Library_InstallEncryptedPendingPartialPatch_PromptsPartialPatchDeciderAndHandlesPreserveOrCancel()
    {
        var fakeDialogs = new FakeDialogService
        {
            NextPassword = "vm-patch-secret",
            NextYesNoCancel = System.Windows.MessageBoxResult.Yes
        };
        var (vm, sc2Root, libDir, _) = CreateIsolatedMainViewModel("VmEncPartial", dialogs: fakeDialogs);

        var baseEntries = new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "base-1",
            ["Maps/campaign/traynor01.SC2Map"] = "base-2"
        };
        for (int i = 3; i <= 10; i++)
            baseEntries[$"Maps/campaign/m{i:00}.SC2Map"] = $"base-{i}";
        CreateZipIn(libDir, "BaseWol.zip", baseEntries);

        var patchSrc = Path.Combine(_tempRoot, "EncPartialSrc");
        Directory.CreateDirectory(Path.Combine(patchSrc, "Maps", "campaign"));
        await File.WriteAllTextAsync(Path.Combine(patchSrc, @"Maps\campaign\thanson01.SC2Map"), "enc-patched-1");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "VmEncPartialTools"));
        var exe = sevenZip.EnsureToolExtracted();
        var archivePath = Path.Combine(libDir, "HiddenPartialPatch.7z");
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = patchSrc,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "a", "-y", "-pvm-patch-secret", "-mhe=on", archivePath, "*" })
            psi.ArgumentList.Add(arg);
        using (var proc = System.Diagnostics.Process.Start(psi)!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        await vm.Library.ScanLibraryAsync();
        var basePkg = vm.Library.FilteredPackages.Single(p => p.Title == "BaseWol");
        var encPkg = vm.Library.FilteredPackages.Single(p => p.Kind == PackageKind.EncryptedPending);

        await vm.Library.InstallPackageCommand.ExecuteAsync(basePkg);
        await vm.Library.InstallPackageCommand.ExecuteAsync(encPkg);

        Assert.Single(fakeDialogs.YesNoCancels);
        Assert.Empty(fakeDialogs.Errors);
        Assert.Equal("enc-patched-1", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("base-2", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\traynor01.SC2Map")));

        // Cancel on the partial patch prompt does not show an error dialog or overwrite maps
        fakeDialogs.NextYesNoCancel = System.Windows.MessageBoxResult.Cancel;
        await File.WriteAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map"), "before-cancel");
        await vm.Library.InstallPackageCommand.ExecuteAsync(encPkg);

        Assert.Equal(2, fakeDialogs.YesNoCancels.Count);
        Assert.Empty(fakeDialogs.Errors);
        Assert.Equal("before-cancel", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
    }

    [Fact]
    public async Task LibraryViewModel_ShowsNoticeAndBlocksInstall_ForExternalManagedPackage()
    {
        var fakeDialogs = new FakeDialogService();
        var (vm, sc2Root, libDir, _) = CreateIsolatedMainViewModel("ExtManagedVm", dialogs: fakeDialogs);
        CreateZipIn(libDir, "StarSpire.zip", new Dictionary<string, string>
        {
            ["metadata.json"] = """
            {
              "name": "杀戮尖塔",
              "author": "王枫",
              "version": "2.0.0",
              "campaign": "custom",
              "miyin": {
                "format": 3,
                "launch": "custom-launcher",
                "companion": { "version": 1, "manifest": "package.json" }
              }
            }
            """,
            ["Maps/ArchipelagoCampaign/WoL/ap_all_in.SC2Map"] = "map"
        });

        await vm.Library.ScanLibraryAsync();
        var pkg = Assert.Single(vm.Library.FilteredPackages);
        Assert.True(pkg.IsExternalManaged);
        Assert.True(vm.Library.IsSelectedExternalManaged);
        Assert.False(vm.Library.IsSelectedNormalCampaign);
        Assert.False(vm.Library.IsSelectedLauncherCampaign);
        Assert.False(vm.Library.IsSelectedModPatch);

        await vm.Library.InstallPackageCommand.ExecuteAsync(pkg);

        Assert.Single(fakeDialogs.Infos);
        Assert.Empty(fakeDialogs.Errors);
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign")));
    }

    [Fact]
    public async Task SettingsViewModel_CleanUnmanagedGameFiles_RespectsConfirmationAndCleansResiduals()
    {
        var fakeDialogs = new FakeDialogService { NextConfirm = false };
        var (vm, sc2Root, _, _) = CreateIsolatedMainViewModel("CleanVm", dialogs: fakeDialogs);
        vm.Settings.CleanupDeleteMode = CleanupDeleteMode.PermanentDelete;

        var leftoverDir = Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign", "WoL");
        Directory.CreateDirectory(leftoverDir);
        await File.WriteAllTextAsync(Path.Combine(leftoverDir, "ap_all_in.SC2Map"), "ap");

        // Cancel confirmation -> keeps file
        await vm.Settings.CleanUnmanagedGameFilesCommand.ExecuteAsync(null);
        Assert.Single(fakeDialogs.Confirmations);
        Assert.True(Directory.Exists(leftoverDir));

        // Confirm -> deletes unmanaged file
        fakeDialogs.NextConfirm = true;
        await vm.Settings.CleanUnmanagedGameFilesCommand.ExecuteAsync(null);
        Assert.Equal(2, fakeDialogs.Confirmations.Count);
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign")));

        // Clean state -> shows info dialog
        await vm.Settings.CleanUnmanagedGameFilesCommand.ExecuteAsync(null);
        Assert.Single(fakeDialogs.Infos);
    }

    private (MainViewModel Vm, string Sc2Root, string LibDir, SettingsService Settings) CreateIsolatedMainViewModel(
        string name,
        IShellLauncher? shellLauncher = null,
        IDialogService? dialogs = null,
        IThemeService? themeService = null)
    {
        var root = Path.Combine(_tempRoot, name);
        var sc2Root = Path.Combine(root, "SC2");
        var libDir = Path.Combine(root, "Lib");
        var configDir = Path.Combine(root, "Config");
        Directory.CreateDirectory(Path.Combine(sc2Root, "Maps", "Campaign"));
        Directory.CreateDirectory(Path.Combine(sc2Root, "Mods"));
        Directory.CreateDirectory(Path.Combine(sc2Root, "Support64"));
        File.WriteAllText(Path.Combine(sc2Root, "StarCraft II.exe"), "mock");
        File.WriteAllText(Path.Combine(sc2Root, @"Support64\SC2Switcher_x64.exe"), "mock");
        Directory.CreateDirectory(libDir);

        var settingsService = new SettingsService(configDir);
        settingsService.SaveSettings(new AppSettings
        {
            StarCraft2Path = sc2Root,
            LibraryPaths = [libDir]
        });

        var sevenZip = new SevenZipClient(Path.Combine(root, "Tools"));
        var vm = new MainViewModel(
            WindowBackdropType.None,
            shellLauncher: shellLauncher ?? new FakeShellLauncher(),
            dialogs: dialogs ?? new FakeDialogService(),
            themeService: themeService ?? new FakeThemeService(),
            settingsService: settingsService,
            sevenZip: sevenZip,
            isGameRunning: () => false);

        return (vm, sc2Root, libDir, settingsService);
    }

    private static string CreateZipIn(string dir, string fileName, Dictionary<string, string> files)
    {
        var path = Path.Combine(dir, fileName);
        using var stream = new FileStream(path, FileMode.Create);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (entryName, content) in files)
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
        return path;
    }

    private sealed class FakeDialogService : IDialogService
    {
        public List<string> Infos { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<string> Errors { get; } = [];
        public List<(string Message, string Title, AppDialogIcon Icon, string YesText, string NoText)> Confirmations { get; } = [];
        public List<(string Message, string Title)> YesNoCancels { get; } = [];
        public bool NextConfirm { get; set; } = true;
        public System.Windows.MessageBoxResult NextYesNoCancel { get; set; } = System.Windows.MessageBoxResult.Yes;
        public string? NextPassword { get; set; }
        public string? NextFolder { get; set; }

        public void ShowInfo(string message, string title = "Koprulu") => Infos.Add(message);
        public void ShowWarning(string message, string title = "Koprulu") => Warnings.Add(message);
        public void ShowError(string message, string title = "错误") => Errors.Add(message);
        public bool ConfirmYesNo(string message, string title = "确认", AppDialogIcon icon = AppDialogIcon.Question, string yesText = "是", string noText = "否")
        {
            Confirmations.Add((message, title, icon, yesText, noText));
            return NextConfirm;
        }
        public System.Windows.MessageBoxResult AskYesNoCancel(string message, string title = "选择", AppDialogIcon icon = AppDialogIcon.Question, string yesText = "是", string noText = "否", string cancelText = "取消")
        {
            YesNoCancels.Add((message, title));
            return NextYesNoCancel;
        }
        public string? PromptPassword(string packageTitle, bool isRetry = false) => NextPassword;
        public string? BrowseFolder(string title) => NextFolder;
    }

    private sealed class FakeThemeService : IThemeService
    {
        public AppThemeMode LastAppliedMode { get; private set; }
        public void ApplyTheme(AppThemeMode mode, WindowBackdropType backdropType) => LastAppliedMode = mode;
    }

    private sealed class FakeShellLauncher : IShellLauncher
    {
        public ShellLaunchResult NextResult { get; set; } = new ShellLaunchResult(true);
        public List<string> OpenedPaths { get; } = [];

        public ShellLaunchResult TryLaunchGame(string sc2RootPath) => NextResult;
        public ShellLaunchResult TryLaunchMap(string sc2RootPath, string mapRelativeToMapsFolder) => NextResult;
        public ShellLaunchResult TryOpenDirectory(string directoryPath)
        {
            OpenedPaths.Add(directoryPath);
            return NextResult;
        }
        public ShellLaunchResult TryRevealInExplorer(string fileOrDirectoryPath)
        {
            OpenedPaths.Add(fileOrDirectoryPath);
            return NextResult;
        }
        public ShellLaunchResult TryOpenUrl(string url) => NextResult;
    }
}
