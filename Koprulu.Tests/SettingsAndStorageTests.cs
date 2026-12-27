using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class SettingsAndStorageTests : IDisposable
{
    private readonly string _tempRoot;

    public SettingsAndStorageTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluStorageTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public void SettingsService_SaveAtomic_LeavesNoTempFiles()
    {
        var configDir = Path.Combine(_tempRoot, "Config");
        var service = new SettingsService(configDir);

        service.SaveSettings(new AppSettings
        {
            StarCraft2Path = @"D:\SC2",
            LibraryPaths = [@"D:\Lib"]
        });
        service.SaveActiveState(new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = new() { Campaign = CampaignType.WoL, Title = "AtomicTest" }
        });

        Assert.Empty(Directory.EnumerateFiles(configDir, "*.tmp"));
        Assert.Equal(@"D:\SC2", service.LoadSettings().StarCraft2Path);
        Assert.Equal("AtomicTest", service.LoadActiveState()[CampaignType.WoL].Title);
    }

    [Fact]
    public void SevenZipClient_ExtractsToInjectedToolsDirectory_AndRepairsCorruptedBinary()
    {
        var isolatedToolsDir = Path.Combine(_tempRoot, "CustomTools", "Nested");
        var client = new SevenZipClient(isolatedToolsDir);

        var exePath = client.EnsureToolExtracted();
        Assert.StartsWith(Path.GetFullPath(isolatedToolsDir), exePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(exePath));
        Assert.True(File.Exists(Path.Combine(isolatedToolsDir, "7z.dll")));

        File.WriteAllText(exePath, "corrupted-binary");
        var client2 = new SevenZipClient(isolatedToolsDir);
        var repairedPath = client2.EnsureToolExtracted();
        Assert.Equal(exePath, repairedPath);
        Assert.True(new FileInfo(repairedPath).Length > 1024);
        Assert.Empty(Directory.EnumerateFiles(isolatedToolsDir, "*.tmp"));
    }

    [Fact]
    public async Task CampaignInstaller_ArchiveInstall_ReportsMonotonicProgress()
    {
        var sc2Root = Path.Combine(_tempRoot, "MockSc2");
        Directory.CreateDirectory(Path.Combine(sc2Root, "Maps"));
        Directory.CreateDirectory(Path.Combine(sc2Root, "Mods"));
        File.WriteAllText(Path.Combine(sc2Root, "StarCraft II.exe"), "mock");

        var libDir = Path.Combine(_tempRoot, "Lib");
        Directory.CreateDirectory(libDir);
        var zipPath = Path.Combine(libDir, "TestCamp.zip");
        using (var fs = new FileStream(zipPath, FileMode.Create))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("metadata.txt").Open()))
                w.Write("title=Monotonic\ncampaign=WoL\n");
            for (int i = 1; i <= 10; i++)
            {
                using var w = new StreamWriter(zip.CreateEntry($"thanson{i:00}.SC2Map").Open());
                w.Write(new string('M', 4096));
            }
        }

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "Tools"));
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));

        var installer = new CampaignInstaller(sevenZip);
        var reported = new List<double>();
        await installer.InstallAsync(pkg, sc2Root, new DirectProgress<InstallProgress>(p => reported.Add(p.Percentage)));

        Assert.NotEmpty(reported);
        Assert.Equal(100, reported[^1]);
        for (int i = 1; i < reported.Count; i++)
            Assert.True(reported[i] >= reported[i - 1], $"Progress regressed from {reported[i - 1]} to {reported[i]}");
    }

    [Fact]
    public void StoragePaths_SwitchesBetweenStandardAndPortableModes()
    {
        var roaming = Path.Combine(_tempRoot, "Roaming");
        var local = Path.Combine(_tempRoot, "Local");
        var appDir = Path.Combine(_tempRoot, "App");
        Directory.CreateDirectory(appDir);

        var std = AppStoragePaths.Resolve(appDir, roaming, local);
        Assert.False(std.IsPortable);
        Assert.Equal(Path.Combine(roaming, "Koprulu"), std.ConfigDirectory);
        Assert.Equal(Path.Combine(local, "Koprulu", "tools", "7zip-2409"), std.ToolsDirectory);
        Assert.Equal(Path.Combine(roaming, "Koprulu", "logs"), std.LogsDirectory);

        var marker = Path.Combine(appDir, AppStoragePaths.PortableMarkerFileName);
        File.WriteAllText(marker, "portable");
        var portable = AppStoragePaths.Resolve(appDir, roaming, local);
        Assert.True(portable.IsPortable);
        Assert.Equal(Path.Combine(appDir, "data"), portable.ConfigDirectory);
        Assert.Equal(Path.Combine(appDir, "data", "tools", "7zip-2409"), portable.ToolsDirectory);
        Assert.Equal(Path.Combine(appDir, "data", "logs"), portable.LogsDirectory);

        File.Delete(marker);
        File.WriteAllText(Path.Combine(appDir, "settings.json"), "{}");
        var rootPortable = AppStoragePaths.Resolve(appDir, roaming, local);
        Assert.True(rootPortable.IsPortable);
        Assert.Equal(appDir, rootPortable.ConfigDirectory);

        AppLogger.WriteLine(portable.LogsDirectory, "测试日志写入");
        var todayLog = Path.Combine(portable.LogsDirectory, $"koprulu-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(todayLog));
        Assert.Contains("测试日志写入", File.ReadAllText(todayLog));
    }

    [Fact]
    public void SettingsService_BacksUpCorruptedSettings_AndPersistsThemeAndWindowLayout()
    {
        var configDir = Path.Combine(_tempRoot, "ConfigBackupTest");
        Directory.CreateDirectory(configDir);
        var settingsPath = Path.Combine(configDir, "settings.json");
        File.WriteAllText(settingsPath, "{ invalid json");

        var service = new SettingsService(configDir);
        Assert.NotNull(service.LoadSettings());
        var backups = Directory.GetFiles(configDir, "settings.json.corrupted_*.bak");
        Assert.Single(backups);
        Assert.Equal("{ invalid json", File.ReadAllText(backups[0]));

        File.WriteAllText(settingsPath, """{"DarkTheme": false}""");
        var loadedLegacyLight = service.LoadSettings();
        Assert.Equal(AppThemeMode.Light, loadedLegacyLight.ResolveThemeMode());

        loadedLegacyLight.ThemeMode = AppThemeMode.Dark;
        loadedLegacyLight.WindowWidth = 1280;
        loadedLegacyLight.WindowHeight = 820;
        loadedLegacyLight.IsWindowMaximized = true;
        loadedLegacyLight.SidebarWidth = 260;
        service.SaveSettings(loadedLegacyLight);

        var reloaded = service.LoadSettings();
        Assert.Equal(AppThemeMode.Dark, reloaded.ResolveThemeMode());
        Assert.Equal(1280, reloaded.WindowWidth);
        Assert.Equal(820, reloaded.WindowHeight);
        Assert.True(reloaded.IsWindowMaximized);
        Assert.Equal(260, reloaded.SidebarWidth);
    }

    [Fact]
    public void AppSettings_ResetUiSettingsClearsOnlyUiAndPreservesUserData()
    {
        var configDir = Path.Combine(_tempRoot, "ResetUiConfig");
        var service = new SettingsService(configDir);

        var settings = new AppSettings
        {
            StarCraft2Path = @"D:\Games\StarCraft II",
            LibraryPaths = [@"D:\Campaigns"],
            ThemeMode = AppThemeMode.Dark,
            DarkTheme = true,
            WindowWidth = 1400,
            WindowHeight = 900,
            IsWindowMaximized = true,
            SidebarWidth = 300,
            LastWorkspaceNavIndex = 1
        };
        settings.Overrides["pack-1"] = new PackageOverride { Title = "Custom Name" };
        settings.InstalledExtraMods.Add(new ActiveExtraModInfo { Id = "mod-1", Title = "Skin" });
        settings.InstalledLauncherCampaigns.Add(new ActiveLauncherCampaignInfo { Id = "launcher-1", Title = "UEDFL" });

        settings.ResetUiSettings();
        service.SaveSettings(settings);
        var reloaded = service.LoadSettings();

        Assert.Equal(AppThemeMode.Auto, reloaded.ResolveThemeMode());
        Assert.Null(reloaded.WindowWidth);
        Assert.Null(reloaded.WindowHeight);
        Assert.False(reloaded.IsWindowMaximized);
        Assert.Null(reloaded.SidebarWidth);
        Assert.Equal(0, reloaded.LastWorkspaceNavIndex);

        Assert.Equal(@"D:\Games\StarCraft II", reloaded.StarCraft2Path);
        Assert.Single(reloaded.LibraryPaths, @"D:\Campaigns");
        Assert.Equal("Custom Name", reloaded.Overrides["pack-1"].Title);
        Assert.Single(reloaded.InstalledExtraMods);
        Assert.Single(reloaded.InstalledLauncherCampaigns);
    }

    [Fact]
    public void AppLogger_WritesDedicatedCrashLog_AndUpdateCheckerParsesReleaseJson()
    {
        var logsDir = Path.Combine(_tempRoot, "CrashLogs");
        var crashPath = AppLogger.WriteCrashLog(logsDir, "TestSource", new InvalidOperationException("boom-test"));

        Assert.NotNull(crashPath);
        Assert.True(File.Exists(crashPath));
        Assert.Contains("boom-test", File.ReadAllText(crashPath!));

        var current = new Version(1, 2, 1, 0);
        var newer = UpdateChecker.ParseReleaseJson("""{"tag_name":"v1.3.0","html_url":"https://example.com"}""", current);
        Assert.True(newer.HasUpdate);
        Assert.Equal("v1.3.0", newer.LatestTag);

        var same = UpdateChecker.ParseReleaseJson("""{"tag_name":"v1.2.1-beta.1","html_url":"https://example.com"}""", current);
        Assert.False(same.HasUpdate);
    }

    [Fact]
    public void StarCraftLocator_ResolvesMultiAccountRootOfflineSaves_AndOfflineHotkeyLocation()
    {
        var docs = Path.Combine(_tempRoot, "Docs");
        var accounts = Path.Combine(docs, "StarCraft II", "Accounts");
        var acc1Saves = Path.Combine(accounts, "123456", "1-S2-1-100", "Saves");
        Directory.CreateDirectory(acc1Saves);
        Assert.Equal(acc1Saves, StarCraftLocator.ResolveSavesDirectory(docs));

        var acc2Saves = Path.Combine(accounts, "789012", "3-S2-1-200", "Saves");
        var acc2Campaign = Path.Combine(acc2Saves, "Campaign");
        Directory.CreateDirectory(acc2Campaign);
        var oldSave = Path.Combine(acc1Saves, "old.SC2Save");
        var newSave = Path.Combine(acc2Campaign, "latest.SC2Save");
        File.WriteAllText(oldSave, "old");
        File.WriteAllText(newSave, "new");
        File.SetLastWriteTimeUtc(oldSave, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(newSave, DateTime.UtcNow);
        Assert.Equal(acc2Saves, StarCraftLocator.ResolveSavesDirectory(docs));

        var rootSaves = Path.Combine(docs, "StarCraft II", "Saves");
        Directory.CreateDirectory(Path.Combine(rootSaves, "Multiplayer"));
        var offlineSave = Path.Combine(rootSaves, "Multiplayer", "switcher_latest.SC2Save");
        File.WriteAllText(offlineSave, "offline");
        File.SetLastWriteTimeUtc(offlineSave, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(rootSaves, StarCraftLocator.ResolveSavesDirectory(docs));

        var docsOfflineOnly = Path.Combine(_tempRoot, "DocsOfflineOnly");
        var rootOnlySaves = Path.Combine(docsOfflineOnly, "StarCraft II", "Saves");
        Directory.CreateDirectory(rootOnlySaves);
        Assert.Equal(rootOnlySaves, StarCraftLocator.ResolveSavesDirectory(docsOfflineOnly));

        var docsHotkeys = Path.Combine(_tempRoot, "DocsHotkeys");
        var missing = StarCraftLocator.ResolveOfflineHotkeyLocation(docsHotkeys);
        Assert.NotNull(missing);
        Assert.False(missing.Value.DefaultHotkeyFileExists);
        Directory.CreateDirectory(missing.Value.HotkeysDirectory);
        File.WriteAllText(missing.Value.DefaultHotkeyFilePath, "[Hotkeys]\nTargetChoose=LeftMouseButton,R\n");
        var present = StarCraftLocator.ResolveOfflineHotkeyLocation(docsHotkeys);
        Assert.True(present!.Value.DefaultHotkeyFileExists);
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
