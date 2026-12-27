using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class TransactionRollbackTests : IDisposable
{
    private readonly string _tempRoot;

    public TransactionRollbackTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluTxTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                PathSafety.DeleteDirectoryNoFollow(_tempRoot);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public async Task InstalledManifest_RecordsAllOwnerTypes_AndOnlyDeletesExclusiveEntriesOnUninstall()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Manifest");
        var configDir = Path.Combine(_tempRoot, "Config");
        var settingsService = new SettingsService(configDir);
        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "Tools"));
        var installer = new CampaignInstaller(sevenZip, settingsService.ManifestStore);

        var libDir = Path.Combine(_tempRoot, "Lib");
        var wolDir = Path.Combine(libDir, "WolCamp");
        Directory.CreateDirectory(Path.Combine(wolDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(wolDir, "metadata.txt"), "title=WolCamp\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(wolDir, "thanson01.SC2Map"), "wol-map");
        await File.WriteAllTextAsync(Path.Combine(wolDir, @"Mods\Shared.SC2Mod"), "shared-mod");

        var extraModDir = Path.Combine(libDir, "ExtraMod");
        Directory.CreateDirectory(Path.Combine(extraModDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(extraModDir, @"Mods\Shared.SC2Mod"), "shared-mod");
        await File.WriteAllTextAsync(Path.Combine(extraModDir, @"Mods\OnlyExtra.SC2Mod"), "only-extra");

        var switcherDir = Path.Combine(libDir, "SwitcherCamp");
        Directory.CreateDirectory(Path.Combine(switcherDir, "Maps", "MyCustom"));
        await File.WriteAllTextAsync(Path.Combine(switcherDir, @"Maps\MyCustom\m01.SC2Map"), "switcher-map");

        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);

        var wolPkg = pkgs.Single(p => p.Title == "WolCamp");
        var extraPkg = new CampaignPackage
        {
            Id = extraModDir,
            Title = "ExtraPatch",
            Format = PackageFormat.Standard,
            Kind = PackageKind.ModPatch,
            SourcePath = extraModDir,
            IsDirectory = true
        };
        var switcherPkg = pkgs.Single(p => p.Kind == PackageKind.LauncherCampaign);

        var activeState = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(wolPkg, sc2Root)
        };
        var extraInfo = await installer.InstallExtraModAsync(extraPkg, sc2Root);
        var switcherInfo = await installer.InstallLauncherCampaignAsync(switcherPkg, sc2Root);

        Assert.True(File.Exists(settingsService.ManifestFilePath));
        var loadedManifest = settingsService.ManifestStore.Load();
        Assert.Equal(3, loadedManifest.Owners.Count);
        Assert.Contains(InstalledManifestOwnerIds.ForSlot(CampaignType.WoL), loadedManifest.Owners.Keys);
        Assert.Contains(InstalledManifestOwnerIds.ForExtraMod(extraInfo.Id), loadedManifest.Owners.Keys);
        Assert.Contains(InstalledManifestOwnerIds.ForLauncherCampaign(switcherInfo.Id), loadedManifest.Owners.Keys);

        // Uninstall ExtraMod: OnlyExtra.SC2Mod must be removed, Shared.SC2Mod still owned by WoL must remain!
        await installer.UninstallExtraModAsync(extraInfo, sc2Root, activeState, remainingExtraMods: [], activeLauncherCampaigns: [switcherInfo]);
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Mods\OnlyExtra.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Mods\Shared.SC2Mod")));

        // Uninstall Switcher: map removed and owner removed
        await installer.UninstallLauncherCampaignAsync(switcherInfo, sc2Root, activeState);
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Maps\MyCustom\m01.SC2Map")));
        Assert.DoesNotContain(InstalledManifestOwnerIds.ForLauncherCampaign(switcherInfo.Id), settingsService.ManifestStore.Load().Owners.Keys);

        // Restore WoL: now Shared.SC2Mod has no remaining owners and must be removed cleanly
        await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Root, activeState);
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Mods\Shared.SC2Mod")));
        Assert.Empty(settingsService.ManifestStore.Load().Owners);
    }

    [Fact]
    public async Task InstallAsync_PartialPatch_MergesManifestEntriesInsteadOfWipingBaseEntries()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Patch");
        var configDir = Path.Combine(_tempRoot, "ConfigPatch");
        var settingsService = new SettingsService(configDir);
        var installer = new CampaignInstaller(new SevenZipClient(Path.Combine(_tempRoot, "Tools")), settingsService.ManifestStore);

        var libDir = Path.Combine(_tempRoot, "LibPatch");
        var baseDir = Path.Combine(libDir, "BaseWol");
        Directory.CreateDirectory(baseDir);
        await File.WriteAllTextAsync(Path.Combine(baseDir, "metadata.txt"), "title=Base\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(baseDir, "thanson01.SC2Map"), "map1");
        await File.WriteAllTextAsync(Path.Combine(baseDir, "thanson02.SC2Map"), "map2");

        var patchDir = Path.Combine(libDir, "PatchWol");
        Directory.CreateDirectory(patchDir);
        await File.WriteAllTextAsync(Path.Combine(patchDir, "metadata.txt"), "title=Patch\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(patchDir, "thanson02.SC2Map"), "map2-v2");
        await File.WriteAllTextAsync(Path.Combine(patchDir, "thanson03.SC2Map"), "map3");

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        var basePkg = pkgs.Single(p => p.Title == "Base");
        var patchPkg = pkgs.Single(p => p.Title == "Patch");

        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Root)
        };
        await installer.InstallAsync(patchPkg, sc2Root, state, preserveExistingMaps: true);

        var owner = settingsService.ManifestStore.GetOwner(InstalledManifestOwnerIds.ForSlot(CampaignType.WoL));
        Assert.NotNull(owner);
        var relPaths = owner.Entries.Select(e => e.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Maps/Campaign/thanson01.SC2Map", relPaths);
        Assert.Contains("Maps/Campaign/thanson02.SC2Map", relPaths);
        Assert.Contains("Maps/Campaign/thanson03.SC2Map", relPaths);
    }

    [Fact]
    public async Task FileTransactionEngine_PreservesBackupAndThrowsExplicitError_WhenRollbackFailsDueToLock()
    {
        var sc2Root = CreateMockSc2Root("MockSc2RollbackFail");
        var backupRoot = FileTransactionEngine.CreateBackupRoot(sc2Root);
        var targetFile = Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map");
        Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
        await File.WriteAllTextAsync(targetFile, "original-content");

        var newSourceFile = Path.Combine(_tempRoot, "new.SC2Map");
        await File.WriteAllTextAsync(newSourceFile, "new-content");

        var tx = new FileTransactionEngine(backupRoot, sc2Root);
        tx.CopyFileWithBackup(newSourceFile, targetFile);

        // Lock targetFile exclusively so Rollback cannot delete/overwrite it
        using var lockStream = new FileStream(targetFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var ex = Assert.Throws<FileTransactionRollbackException>(() => tx.Rollback());
        Assert.Equal(Path.GetFullPath(backupRoot), ex.BackupDirectory);
        Assert.Contains(backupRoot, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(backupRoot));
    }

    [Fact]
    public async Task InstalledManifestStore_MigratesFromLegacyActiveState()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Migrate");
        var campDir = Path.Combine(sc2Root, @"Maps\Campaign");
        await File.WriteAllTextAsync(Path.Combine(campDir, "thanson01.SC2Map"), "legacy-wol");
        await File.WriteAllTextAsync(Path.Combine(sc2Root, @"Mods\LegacyMod.SC2Mod"), "legacy-mod");

        var configDir = Path.Combine(_tempRoot, "LegacyConfig");
        var service = new SettingsService(configDir);

        var legacyState = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = new()
            {
                Campaign = CampaignType.WoL,
                Title = "LegacyWoL",
                FormatBadge = "CCM",
                SourcePath = @"D:\Packs\Legacy.zip",
                ActivatedAt = DateTime.Now,
                InstalledMods = ["LegacyMod.SC2Mod"]
            }
        };

        bool migrated = service.ManifestStore.MigrateFromLegacyIfNeeded(sc2Root, legacyState);
        Assert.True(migrated);
        Assert.True(File.Exists(service.ManifestFilePath));

        var owner = service.ManifestStore.GetOwner(InstalledManifestOwnerIds.ForSlot(CampaignType.WoL));
        Assert.NotNull(owner);
        Assert.Contains(owner.Entries, e => e.RelativePath.Equals("Maps/Campaign/thanson01.SC2Map", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(owner.Entries, e => e.RelativePath.Equals("Mods/LegacyMod.SC2Mod", StringComparison.OrdinalIgnoreCase));
    }

    private string CreateMockSc2Root(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        Directory.CreateDirectory(Path.Combine(root, "Support64"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        return root;
    }
}
