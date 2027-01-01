using System.Diagnostics;
using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class ExternalProtocolAndCleanupTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SevenZipClient _sevenZip;

    public ExternalProtocolAndCleanupTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluExtTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
        _sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "Tools"));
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
    public void ArchiveVolumeHelper_IdentifiesFirstVolumesAndBaseNamesCorrectly()
    {
        Assert.True(PackageScanner.IsSupportedArchive("星际尖塔.7z.001"));
        Assert.False(PackageScanner.IsSupportedArchive("星际尖塔.7z.002"));
        Assert.False(PackageScanner.IsSupportedArchive("星际尖塔.7z.004"));

        Assert.True(PackageScanner.IsSupportedArchive("Pack.zip.001"));
        Assert.False(PackageScanner.IsSupportedArchive("Pack.zip.002"));

        Assert.True(PackageScanner.IsSupportedArchive("Mod.part01.rar"));
        Assert.True(PackageScanner.IsSupportedArchive("Mod.part1.rar"));
        Assert.False(PackageScanner.IsSupportedArchive("Mod.part02.rar"));
        Assert.False(PackageScanner.IsSupportedArchive("Mod.part10.rar"));

        Assert.Equal("星际尖塔", ArchiveVolumeHelper.GetArchiveBaseNameWithoutExtension("星际尖塔.7z.001"));
        Assert.Equal("Mod", ArchiveVolumeHelper.GetArchiveBaseNameWithoutExtension("Mod.part01.rar"));
        Assert.Equal("7Z分卷", ArchiveVolumeHelper.GetArchiveSourceKindLabel("星际尖塔.7z.001"));
        Assert.Equal("RAR分卷", ArchiveVolumeHelper.GetArchiveSourceKindLabel("Mod.part01.rar"));
    }

    [Fact]
    public async Task ScannerAndImporter_SupportMultiVolume7zWithExternalCompanion_AndBlockInstall()
    {
        var sourceDir = Path.Combine(_tempRoot, "StarSpireSrc");
        Directory.CreateDirectory(Path.Combine(sourceDir, "Maps", "ArchipelagoCampaign", "WoL"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "Maps", "SlayZhCNRuntime", "HotS"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "Mods", "ArchipelagoCore.SC2Mod"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "启动器"));

        await File.WriteAllTextAsync(Path.Combine(sourceDir, "metadata.json"), """
        {
          "name": "杀戮尖塔",
          "author": "王枫",
          "version": "2.0.0",
          "campaign": "custom",
          "description": "外置启动器测试包",
          "miyin": {
            "format": 3,
            "launch": "custom-launcher",
            "companion": { "version": 1, "manifest": "package.json" }
          }
        }
        """);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "package.json"), """
        {
          "content": { "root": "." },
          "launcher": { "dir": "启动器", "exe": "启动器/星际尖塔.exe" }
        }
        """);
        var rng = new Random(42);
        byte[] MakeIncompressible(int len)
        {
            var buf = new byte[len];
            rng.NextBytes(buf);
            return buf;
        }

        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "Maps", "ArchipelagoCampaign", "WoL", "ap_all_in.SC2Map"),
            MakeIncompressible(2048));
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "Maps", "SlayZhCNRuntime", "HotS", "ap_lab_rat.SC2Map"),
            MakeIncompressible(2048));
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "Mods", "ArchipelagoCore.SC2Mod", "DocumentInfo"),
            MakeIncompressible(1024));
        await File.WriteAllBytesAsync(
            Path.Combine(sourceDir, "启动器", "星际尖塔.exe"),
            MakeIncompressible(2048));

        var libDir = Path.Combine(_tempRoot, "LibMultiVol");
        Directory.CreateDirectory(libDir);
        var vol1Path = CreateSplit7zVolumes(sourceDir, Path.Combine(libDir, "星际尖塔.7z"), volumeSizeBytes: 1500);
        Assert.True(File.Exists(vol1Path));
        Assert.True(File.Exists(Path.Combine(libDir, "星际尖塔.7z.002")));

        var cachePath = Path.Combine(_tempRoot, "scan_cache.json");
        var scanner = new PackageScanner(cachePath, _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);

        var pkg = Assert.Single(pkgs);
        Assert.Equal(vol1Path, pkg.SourcePath);
        Assert.Equal(PackageKind.ExternalManaged, pkg.Kind);
        Assert.True(pkg.IsExternalManaged);
        Assert.False(pkg.IsLauncherCampaign);
        Assert.Equal("外置启动器", pkg.FormatBadge);
        Assert.Equal("7Z分卷", pkg.SourceKindLabel);
        Assert.Equal("杀戮尖塔", pkg.Title);
        Assert.Equal("2.0.0", pkg.Version);
        Assert.Equal("王枫", pkg.Author);
        Assert.True(pkg.SizeBytes > new FileInfo(vol1Path).Length);

        // Second scan hits cache
        var pkgsCached = await scanner.ScanAsync([libDir]);
        Assert.Single(pkgsCached);
        Assert.Equal(1, scanner.LastScanSummary?.CacheHits);

        // PackageImporter copies all split volumes when dropping .7z.001
        var importDest = Path.Combine(_tempRoot, "ImportedLib");
        var classification = PackageImporter.ClassifyDroppedPaths([vol1Path]);
        Assert.Single(classification.PackageFiles);
        var importer = new PackageImporter();
        await importer.ImportAsync(classification.PackageFiles, [], importDest);
        Assert.True(File.Exists(Path.Combine(importDest, "星际尖塔.7z.001")));
        Assert.True(File.Exists(Path.Combine(importDest, "星际尖塔.7z.002")));

        // Installer refuses to deploy ExternalManaged packages
        var sc2Root = CreateMockSc2Root("MockSc2ExtBlock");
        var installer = new CampaignInstaller(_sevenZip, isGameRunningCheck: () => false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(pkg, sc2Root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallLauncherCampaignAsync(pkg, sc2Root));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign")));
    }

    [Fact]
    public async Task Scanner_DetectsUnpackedCompanionFolderAndMiyinIncrementalPatches_AsExternalManaged()
    {
        var libDir = Path.Combine(_tempRoot, "LibMixedExt");
        Directory.CreateDirectory(libDir);

        // 1. Unpacked folder with package.json only (no metadata.json)
        var unpackedDir = Path.Combine(libDir, "CompanionOnlyPack");
        Directory.CreateDirectory(Path.Combine(unpackedDir, "Maps", "CustomHub"));
        Directory.CreateDirectory(Path.Combine(unpackedDir, "launcher"));
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "Maps", "CustomHub", "hub.SC2Map"), "map");
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "launcher", "panel.exe"), "exe");
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "package.json"), """
        {
          "content": { "root": "." },
          "launcher": { "dir": "launcher", "exe": "launcher/panel.exe", "title": "自定义面板测试" }
        }
        """);

        // 2. Miyin single incremental patch zip
        var singlePatchZip = CreateZipIn(libDir, "patch-1.2.0-1.3.0.zip", new Dictionary<string, string>
        {
            ["miyin-patch.json"] = """
            {
              "format": 1,
              "mod_name": "星际尖塔",
              "from_version": "1.2.0",
              "to_version": "1.3.0",
              "writes": [{ "path": "Mods/Test.SC2Mod", "size": 3, "sha256": "abc" }],
              "deletes": []
            }
            """,
            ["payload/Mods/Test.SC2Mod"] = "mod"
        });

        // 3. Miyin aggregate incremental patch zip
        var aggPatchZip = CreateZipIn(libDir, "patch-agg.zip", new Dictionary<string, string>
        {
            ["miyin-patch-aggregate.json"] = """
            {
              "format": 1,
              "mod_name": "星际尖塔聚合",
              "to_version": "1.5.0",
              "patches": [],
              "plans": []
            }
            """
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);

        Assert.Equal(3, pkgs.Count);

        var dirPkg = pkgs.Single(p => p.IsDirectory);
        Assert.Equal(PackageKind.ExternalManaged, dirPkg.Kind);
        Assert.Equal("自定义面板测试", dirPkg.Title);
        Assert.Equal("外置启动器", dirPkg.FormatBadge);

        var singlePatch = pkgs.Single(p => p.SourcePath == singlePatchZip);
        Assert.Equal(PackageKind.ExternalManaged, singlePatch.Kind);
        Assert.Equal("专用补丁", singlePatch.FormatBadge);
        Assert.Equal("星际尖塔", singlePatch.Title);
        Assert.Equal("1.2.0 -> 1.3.0", singlePatch.Version);

        var aggPatch = pkgs.Single(p => p.SourcePath == aggPatchZip);
        Assert.Equal(PackageKind.ExternalManaged, aggPatch.Kind);
        Assert.Equal("专用补丁", aggPatch.FormatBadge);
        Assert.Equal("1.5.0", aggPatch.Version);

        var sc2Root = CreateMockSc2Root("MockSc2PatchBlock");
        var installer = new CampaignInstaller(_sevenZip, isGameRunningCheck: () => false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallExtraModAsync(singlePatch, sc2Root));
    }

    [Fact]
    public async Task GameDirectoryCleaner_FindsAndRemovesOnlyUnmanagedItems_PreservingOfficialAndManaged()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Cleanup");

        // Official / protected campaign slot maps
        var officialWol = Path.Combine(sc2Root, "Maps", "Campaign", "thanson01.SC2Map");
        var officialHots = Path.Combine(sc2Root, "Maps", "Campaign", "swarm", "zchar01.SC2Map");
        await File.WriteAllTextAsync(officialWol, "wol");
        await File.WriteAllTextAsync(officialHots, "hots");

        // Managed Switcher map inside Maps/CustomCampaigns + unmanaged sibling inside Maps/CustomCampaigns
        var managedSwitcher = Path.Combine(sc2Root, "Maps", "CustomCampaigns", "ManagedPack", "Launcher.SC2Map");
        Directory.CreateDirectory(Path.GetDirectoryName(managedSwitcher)!);
        await File.WriteAllTextAsync(managedSwitcher, "managed-map");

        var unmanagedCustom = Path.Combine(sc2Root, "Maps", "CustomCampaigns", "UnmanagedPack", "junk.SC2Map");
        Directory.CreateDirectory(Path.GetDirectoryName(unmanagedCustom)!);
        await File.WriteAllTextAsync(unmanagedCustom, "unmanaged-map");

        // Unmanaged external launcher leftovers in Maps/ & Mods/
        var archipelagoMap = Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign", "WoL", "ap_all_in.SC2Map");
        Directory.CreateDirectory(Path.GetDirectoryName(archipelagoMap)!);
        await File.WriteAllTextAsync(archipelagoMap, "ap-map");
        var slayRelease = Path.Combine(sc2Root, "Maps", "SlayRelease.json");
        await File.WriteAllTextAsync(slayRelease, "{}");

        var disabledMod = Path.Combine(sc2Root, "Mods", ".disabled", "Archived.SC2Mod");
        Directory.CreateDirectory(Path.GetDirectoryName(disabledMod)!);
        await File.WriteAllTextAsync(disabledMod, "disabled");

        var managedMod = Path.Combine(sc2Root, "Mods", "Managed.SC2Mod", "DocumentInfo");
        Directory.CreateDirectory(Path.GetDirectoryName(managedMod)!);
        await File.WriteAllTextAsync(managedMod, "managed-mod");

        var unmanagedModDir = Path.Combine(sc2Root, "Mods", "SlayQCP1Runtime", "ArchipelagoPlayer.SC2Mod");
        Directory.CreateDirectory(Path.GetDirectoryName(unmanagedModDir)!);
        await File.WriteAllTextAsync(unmanagedModDir, "unmanaged-mod");

        var manifestStore = new InstalledManifestStore(Path.Combine(_tempRoot, "manifest.json"));
        manifestStore.RecordOwnerDeployment(
            InstalledManifestOwnerIds.ForLauncherCampaign("pack-1"),
            "ManagedPack",
            null,
            [new InstalledManifestEntry { RelativePath = @"Maps\CustomCampaigns\ManagedPack\Launcher.SC2Map" }]);

        var activeState = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = new()
            {
                Campaign = CampaignType.WoL,
                InstalledMods = ["Managed.SC2Mod"]
            }
        };
        var launcherCampaigns = new List<ActiveLauncherCampaignInfo>
        {
            new()
            {
                Id = "pack-1",
                InstalledMaps = [@"CustomCampaigns\ManagedPack\Launcher.SC2Map"]
            }
        };

        var unmanaged = GameDirectoryCleaner.FindUnmanagedItems(
            sc2Root, manifestStore, activeState, extraMods: null, launcherCampaigns);

        Assert.Equal(4, unmanaged.Count);
        Assert.Contains(unmanaged, x => x.RelativePath == "Maps/ArchipelagoCampaign" && x.IsDirectory);
        Assert.Contains(unmanaged, x => x.RelativePath == "Maps/CustomCampaigns/UnmanagedPack" && x.IsDirectory);
        Assert.Contains(unmanaged, x => x.RelativePath == "Maps/SlayRelease.json" && !x.IsDirectory);
        Assert.Contains(unmanaged, x => x.RelativePath == "Mods/SlayQCP1Runtime" && x.IsDirectory);

        // Refuses when game is running
        Assert.Throws<InvalidOperationException>(() =>
            GameDirectoryCleaner.CleanUnmanagedItems(
                sc2Root, unmanaged, CleanupDeleteMode.PermanentDelete, isGameRunningCheck: () => true));

        var result = GameDirectoryCleaner.CleanUnmanagedItems(
            sc2Root, unmanaged, CleanupDeleteMode.PermanentDelete, isGameRunningCheck: () => false);

        Assert.Equal(4, result.RemovedCount);
        Assert.True(File.Exists(officialWol));
        Assert.True(File.Exists(officialHots));
        Assert.True(File.Exists(managedSwitcher));
        Assert.True(File.Exists(disabledMod));
        Assert.True(File.Exists(managedMod));
        Assert.True(Directory.Exists(Path.Combine(sc2Root, "Maps", "CustomCampaigns")));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign")));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "CustomCampaigns", "UnmanagedPack")));
        Assert.False(File.Exists(slayRelease));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Mods", "SlayQCP1Runtime")));

        Assert.Empty(GameDirectoryCleaner.FindUnmanagedItems(
            sc2Root, manifestStore, activeState, extraMods: null, launcherCampaigns));
    }

    [Fact]
    public async Task GameDirectoryCleaner_PreservesInstalledSwitcherInMapsSubdir_WhileSweepingMiyinStarSpireLayout()
    {
        var sc2Root = CreateMockSc2Root("MockSc2StarSpireCoexist");

        // Koprulu-installed Switcher campaign in Maps/uedfl + Mods/UEDFL_*.SC2Mod
        var uedflMap = Path.Combine(sc2Root, "Maps", "uedfl", "UEDFL_Launcher.SC2Map");
        Directory.CreateDirectory(Path.GetDirectoryName(uedflMap)!);
        await File.WriteAllTextAsync(uedflMap, "uedfl-launcher");
        var uedflMod = Path.Combine(sc2Root, "Mods", "UEDFL_Assets.SC2Mod");
        await File.WriteAllTextAsync(uedflMod, "uedfl-assets");

        // StarSpire deployed by Miyin alongside UEDFL
        var apMap = Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign", "WoL", "ap_all_in.SC2Map");
        var slayMap = Path.Combine(sc2Root, "Maps", "SlayZhCNRuntime", "HotS", "ap_lab_rat.SC2Map");
        var apCore = Path.Combine(sc2Root, "Mods", "ArchipelagoCore.SC2Mod", "DocumentInfo");
        var slayQc = Path.Combine(sc2Root, "Mods", "SlayQCP1Runtime", "ArchipelagoPlayer.SC2Mod");
        var spireQa = Path.Combine(sc2Root, "Mods", "SpireArmys22QA", "ArchipelagoTriggers.SC2Mod");
        foreach (var f in new[] { apMap, slayMap, apCore, slayQc, spireQa })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            await File.WriteAllTextAsync(f, "starspire");
        }

        var manifestStore = new InstalledManifestStore(Path.Combine(_tempRoot, "coexist_manifest.json"));
        manifestStore.RecordOwnerDeployment(
            InstalledManifestOwnerIds.ForLauncherCampaign("uedfl"),
            "UEDFL 1.14 中文版",
            null,
            [
                new InstalledManifestEntry { RelativePath = @"Maps\uedfl\UEDFL_Launcher.SC2Map" },
                new InstalledManifestEntry { RelativePath = @"Mods\UEDFL_Assets.SC2Mod" }
            ]);

        var launcherCampaigns = new List<ActiveLauncherCampaignInfo>
        {
            new()
            {
                Id = "uedfl",
                InstalledMaps = [@"uedfl\UEDFL_Launcher.SC2Map"],
                InstalledMods = ["UEDFL_Assets.SC2Mod"]
            }
        };

        var unmanaged = GameDirectoryCleaner.FindUnmanagedItems(
            sc2Root, manifestStore, activeState: null, extraMods: null, launcherCampaigns);

        Assert.Equal(5, unmanaged.Count);
        Assert.DoesNotContain(unmanaged, x => x.RelativePath.Contains("uedfl", StringComparison.OrdinalIgnoreCase));

        var result = GameDirectoryCleaner.CleanUnmanagedItems(
            sc2Root, unmanaged, CleanupDeleteMode.PermanentDelete, isGameRunningCheck: () => false);

        Assert.Equal(5, result.RemovedCount);
        Assert.True(File.Exists(uedflMap));
        Assert.True(File.Exists(uedflMod));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "ArchipelagoCampaign")));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Maps", "SlayZhCNRuntime")));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Mods", "ArchipelagoCore.SC2Mod")));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Mods", "SlayQCP1Runtime")));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, "Mods", "SpireArmys22QA")));
    }

    private string CreateSplit7zVolumes(string sourceDir, string baseArchivePath, int volumeSizeBytes)
    {
        var sevenZipExe = _sevenZip.EnsureToolExtracted();
        var psi = new ProcessStartInfo
        {
            FileName = sevenZipExe,
            WorkingDirectory = sourceDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("a");
        psi.ArgumentList.Add("-t7z");
        psi.ArgumentList.Add($"-v{volumeSizeBytes}b");
        psi.ArgumentList.Add(baseArchivePath);
        psi.ArgumentList.Add("*");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 7z.exe");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"创建分卷 7z 失败: {stderr}\n{stdout}");

        return baseArchivePath + ".001";
    }

    private string CreateMockSc2Root(string name)
    {
        var root = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign", "swarm"));
        Directory.CreateDirectory(Path.Combine(root, "Maps", "CustomCampaigns"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        return root;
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
}
