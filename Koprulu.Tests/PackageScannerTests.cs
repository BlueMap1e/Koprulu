using System.IO.Compression;
using System.Text;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class PackageScannerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SevenZipClient _sevenZip;

    public PackageScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluScannerTests_" + Guid.NewGuid().ToString("N")[..8]);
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
        catch { /* Best-effort cleanup */ }
    }

    [Fact]
    public async Task Scanner_DetectsBothCcmAndStandardZips()
    {
        var libDir = Path.Combine(_tempRoot, "LibBoth");
        Directory.CreateDirectory(libDir);
        var ccmZip = CreateZipIn(libDir, "TestWoL(CCM).zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=Wings of Test\nauthor=Tester\nversion=1.0\ncampaign=WoL\n",
            ["TestMod.SC2Mod"] = "moddata",
            ["thanson01.SC2Map"] = "mapdata"
        });

        var stdZip = CreateZipIn(libDir, "TestHotS(非CCM).zip", new Dictionary<string, string>
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "mapdata",
            ["Maps/campaign/swarm/evolution/zevolutionzergling.SC2Map"] = "evodata",
            ["Mods/SwarmTest.SC2Mod/Base.SC2Data"] = "modfolderdata"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var packages = await scanner.ScanAsync([libDir]);

        Assert.Equal(2, packages.Count);
        var ccm = packages.Single(p => p.SourcePath == ccmZip);
        Assert.Equal(PackageFormat.Ccm, ccm.Format);
        Assert.Equal("Wings of Test", ccm.Title);
        Assert.Equal(CampaignType.WoL, ccm.Campaign);
        Assert.Single(ccm.ModDependencies);

        var std = packages.Single(p => p.SourcePath == stdZip);
        Assert.Equal(PackageFormat.Standard, std.Format);
        Assert.Equal("TestHotS", std.Title);
        Assert.Equal(CampaignType.HotS, std.Campaign);
        Assert.Equal(2, std.MapCount);
        Assert.Contains("SwarmTest.SC2Mod", std.ModDependencies);
    }

    [Fact]
    public async Task Scanner_DeduplicatesZipAndUnpackedFolder_WhileKeepingDistinctVersions()
    {
        var libDir = Path.Combine(_tempRoot, "LibVersions");
        Directory.CreateDirectory(libDir);

        CreateZipIn(libDir, "Pack1.4.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=特战队之翼\ncampaign=WoL\nversion=1.4\n",
            ["thanson01.SC2Map"] = "map-14"
        });
        CreateZipIn(libDir, "Pack1.5.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=特战队之翼\ncampaign=WoL\nversion=1.5\n",
            ["thanson01.SC2Map"] = "map-15"
        });

        var unpacked15 = Path.Combine(libDir, "Pack1.5_Unpacked");
        Directory.CreateDirectory(unpacked15);
        await File.WriteAllTextAsync(Path.Combine(unpacked15, "metadata.txt"), "title=特战队之翼\ncampaign=WoL\nversion=1.5\n");
        await File.WriteAllTextAsync(Path.Combine(unpacked15, "thanson01.SC2Map"), "map-15");

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);

        Assert.Equal(2, pkgs.Count);
        Assert.Contains(pkgs, p => p.Version == "1.4" && !p.IsDirectory);
        Assert.Contains(pkgs, p => p.Version == "1.5" && !p.IsDirectory);
    }

    [Fact]
    public void IsSupportedArchive_RecognizesZipSevenZipAndRar()
    {
        Assert.True(PackageScanner.IsSupportedArchive("campaign.zip"));
        Assert.True(PackageScanner.IsSupportedArchive("campaign.7Z"));
        Assert.True(PackageScanner.IsSupportedArchive("campaign.rar"));
        Assert.False(PackageScanner.IsSupportedArchive("readme.txt"));
    }

    [Fact]
    public async Task ScannerAndInstaller_SupportSevenZipArchives()
    {
        const string sample7zBase64 =
            "N3q8ryccAAScctNG1QAAAAAAAAAiAAAAAAAAAFabO88BAD90aXRsZT03eiBXaW5ncwphdXRob3I9VGVzdGVyCnZlcnNpb249MS4yCmNhbXBhaWduPVdvTAptb2Q3em1hcDd6AAAAgTMHrg/SJpj9QMCQ0v99aU2DgY+eR5z/N9HqetI9mn58QvJKFuTVHqJ75z1FTnSchCdQNPDcRSIDuMKDvd4TJIieWIv9KjOxSttlQzmfgE9d876uAi0wlwYPixW3z+JQWZ5zrW47UZK7DvA/ptPvhxe8jIdAi95B7O9gmMmArtzwDeMHMazBCvJjqPoX0O4XBkQBCYCRAAcLAQABIwMBAQVdABAAAAyA0goBm/H+IgAA";

        var libDir = Path.Combine(_tempRoot, "Lib7z");
        Directory.CreateDirectory(libDir);
        var archivePath = Path.Combine(libDir, "TestWoL.7z");
        await File.WriteAllBytesAsync(archivePath, Convert.FromBase64String(sample7zBase64));

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal("7z Wings", pkg.Title);
        Assert.Equal(CampaignType.WoL, pkg.Campaign);
        Assert.Equal("7Z", pkg.SourceKindLabel);
        Assert.Contains("TestMod7z.SC2Mod", pkg.ModDependencies);

        var sc2Dir = CreateMockSc2Root("StarCraft II_7z");
        var installer = new CampaignInstaller(_sevenZip);
        var active = await installer.InstallAsync(pkg, sc2Dir);

        Assert.Equal(CampaignType.WoL, active.Campaign);
        Assert.Equal("map7z", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("mod7z", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Mods\TestMod7z.SC2Mod")));
    }

    [Fact]
    public async Task Scanner_InfersCampaignFromArchiveNameFallback()
    {
        var libDir = Path.Combine(_tempRoot, "LibFallback");
        Directory.CreateDirectory(libDir);
        CreateZipIn(libDir, "【虫群之心】自定义包.zip", new Dictionary<string, string> { ["custom01.SC2Map"] = "map" });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(CampaignType.HotS, pkg.Campaign);
        Assert.False(pkg.IsModPatch);
    }

    [Fact]
    public async Task ScannerAndInstaller_DecodeGbkZipEntryNamesAndMetadataContent()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);

        var libDir = Path.Combine(_tempRoot, "Lib With Spaces");
        Directory.CreateDirectory(libDir);
        var zipPath = Path.Combine(libDir, "中文 GBK 战役包 (CCM).zip");

        using (var s = new FileStream(zipPath, FileMode.Create))
        using (var a = new ZipArchive(s, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: gbk))
        {
            using (var metaStream = a.CreateEntry("metadata.txt").Open())
            {
                metaStream.Write(gbk.GetBytes("title=自由之翼测试版\nauthor=测试作者\ncampaign=WoL\nversion=2.1\n"));
            }

            foreach (var (name, content) in new Dictionary<string, string>
            {
                ["thanson01.SC2Map"] = "map-gbk",
                ["中文依赖模组.SC2Mod"] = "mod-gbk"
            })
            {
                using var w = new StreamWriter(a.CreateEntry(name).Open());
                w.Write(content);
            }
        }

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal("自由之翼测试版", pkg.Title);
        Assert.Equal("测试作者", pkg.Author);
        Assert.Equal(CampaignType.WoL, pkg.Campaign);
        Assert.Contains("中文依赖模组.SC2Mod", pkg.ModDependencies);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Gbk");
        var installer = new CampaignInstaller(_sevenZip);
        var active = await installer.InstallAsync(pkg, sc2Dir);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\中文依赖模组.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Contains("中文依赖模组.SC2Mod", active.InstalledMods);
    }

    [Fact]
    public async Task ScannerAndInstaller_HandleExpandedSc2MapDirectoryTrees_AndNestedMods()
    {
        var libDir = Path.Combine(_tempRoot, "LibExpandedMaps");
        Directory.CreateDirectory(libDir);
        CreateZipIn(libDir, "ExpandedLotV(非CCM).zip", new Dictionary<string, string>
        {
            ["CustomWrapper/paiur01.SC2Map/Base.SC2Data/GameData/UnitData.xml"] = "<Catalog/>",
            ["CustomWrapper/paiur01.SC2Map/DocumentInfo"] = "<DocInfo/>",
            ["CustomWrapper/paiur02.SC2Map/MapScript.galaxy"] = "void Init(){}",
            ["CustomWrapper/Mods/ExpandedMod.SC2Mod/Base.SC2Data/AbilData.xml"] = "<Catalog/>"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(CampaignType.LotV, pkg.Campaign);
        Assert.Equal(2, pkg.MapCount);
        Assert.Contains("ExpandedMod.SC2Mod", pkg.ModDependencies);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Expanded");
        var installer = new CampaignInstaller(_sevenZip);
        var active = await installer.InstallAsync(pkg, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\void\paiur01.SC2Map\Base.SC2Data\GameData\UnitData.xml")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ExpandedMod.SC2Mod\Base.SC2Data\AbilData.xml")));
        Assert.Contains("ExpandedMod.SC2Mod", active.InstalledMods);
    }

    [Fact]
    public async Task ScannerAndInstaller_IgnorePayloadMetadataAndPreservePrologueAndNestedMods()
    {
        var libDir = Path.Combine(_tempRoot, "LibNestedMeta");
        Directory.CreateDirectory(libDir);
        CreateZipIn(libDir, "NestedLotV.zip", new Dictionary<string, string>
        {
            ["Outer/Sub/metadata.txt"] = "title=虚空嵌套包\nauthor=Tester\ncampaign=LotV\nversion=1.0\n",
            ["Outer/Sub/paiur01.SC2Map/metadata.txt"] = "title=WRONG_INNER_META\ncampaign=WoL\n",
            ["Outer/Sub/paiur01.SC2Map/MapScript.galaxy"] = "map",
            ["Outer/Sub/lotvprologue/pprologue01.SC2Map"] = "prologue",
            ["Outer/Sub/Mods/Alenger/1钢铁.SC2Mod/Base.SC2Data/UnitData.xml"] = "nested-mod"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(PackageFormat.Ccm, pkg.Format);
        Assert.Equal("虚空嵌套包", pkg.Title);
        Assert.Equal(CampaignType.LotV, pkg.Campaign);
        Assert.True(pkg.HasLotvPrologue);

        var sc2Dir = CreateMockSc2Root("StarCraft II_NestedMeta");
        var installer = new CampaignInstaller(_sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.LotV] = await installer.InstallAsync(pkg, sc2Dir)
        };

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\voidprologue\pprologue01.SC2Map")));
        Assert.Contains(@"Alenger\1钢铁.SC2Mod", state[CampaignType.LotV].InstalledMods);

        await installer.RestoreDefaultAsync(CampaignType.LotV, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\voidprologue\pprologue01.SC2Map")));
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Mods\Alenger\1钢铁.SC2Mod")));
    }

    [Fact]
    public async Task Scanner_IgnoresCorruptedArchive_AndRecoversFromCorruptedCacheFile()
    {
        var libDir = Path.Combine(_tempRoot, "LibCorrupt");
        Directory.CreateDirectory(libDir);
        await File.WriteAllTextAsync(Path.Combine(libDir, "Broken.zip"), "not-a-valid-zip-archive");
        CreateZipIn(libDir, "ValidWoL.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "ok"
        });

        var cachePath = Path.Combine(_tempRoot, "corrupt_cache.json");
        await File.WriteAllTextAsync(cachePath, "{ bad-json-cache");

        var scanner = new PackageScanner(cachePath, _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var valid = Assert.Single(pkgs);
        Assert.Equal("ValidWoL", valid.Title);
        Assert.True(File.Exists(cachePath));
    }

    [Fact]
    public async Task ScannerAndInstaller_SupportUedflLooseAndNestedStandaloneComponents()
    {
        var libDir = Path.Combine(_tempRoot, "LibMixed");
        var storiesDir = Path.Combine(libDir, "Stories");
        var mapComponentDir = Path.Combine(storiesDir, "ExpandedPreview.SC2Map");
        Directory.CreateDirectory(mapComponentDir);
        await File.WriteAllTextAsync(Path.Combine(mapComponentDir, "MapScript.galaxy"), "galaxy-code");

        var nestedMod = Path.Combine(libDir, "Score", "SCORE-Test.SC2Mod");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedMod)!);
        await File.WriteAllTextAsync(nestedMod, "mod-bytes");

        var nestedMap = Path.Combine(storiesDir, "SoloMission.SC2Map");
        await File.WriteAllTextAsync(nestedMap, "map-bytes");

        CreateZipIn(storiesDir, "SideStory.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "wol-map"
        });

        CreateZipIn(libDir, "UEDFL 1.14 中文版.zip", new Dictionary<string, string>
        {
            ["maps/uedfl/UEDFL_Launcher.SC2Map"] = "launcher",
            ["maps/uedfl/UEDFL_EP01M00_Routhe.SC2Map/DocumentInfo"] = "<DocInfo/>",
            ["mods/UEDFL_Assets.SC2Mod"] = "assets-mod",
            ["mods/UEDFL_Campaign.SC2Mod/Base.SC2Data/Data.xml"] = "campaign-mod-folder"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        Assert.Equal(5, pkgs.Count);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Mixed");
        var installer = new CampaignInstaller(_sevenZip);
        var uedfl = pkgs.Single(p => p.Title.Contains("UEDFL"));
        var soloPkg = pkgs.Single(p => p.SourcePath == nestedMap);
        var expandedPkg = pkgs.Single(p => p.SourcePath == mapComponentDir);

        var uedflActive = await installer.InstallLauncherCampaignAsync(uedfl, sc2Dir);
        var soloActive = await installer.InstallLauncherCampaignAsync(soloPkg, sc2Dir);
        var expandedActive = await installer.InstallLauncherCampaignAsync(expandedPkg, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\uedfl\UEDFL_Launcher.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\SoloMission\SoloMission.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\ExpandedPreview\ExpandedPreview.SC2Map\MapScript.galaxy")));

        await installer.UninstallLauncherCampaignAsync(soloActive, sc2Dir, remainingLauncherCampaigns: [uedflActive, expandedActive]);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\SoloMission\SoloMission.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\ExpandedPreview\ExpandedPreview.SC2Map\MapScript.galaxy")));
    }

    [Fact]
    public async Task Scanner_PersistsArchiveCacheInvalidatesOnChangeAndAppliesOverrides()
    {
        var libDir = Path.Combine(_tempRoot, "LibCache");
        var cachePath = Path.Combine(_tempRoot, "cache", "scan_cache.json");
        Directory.CreateDirectory(libDir);

        var zipA = CreateZipIn(libDir, "PackA.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=Original A\ncampaign=WoL\nversion=1.0\n",
            ["thanson01.SC2Map"] = "map-a"
        });
        var zipB = CreateZipIn(libDir, "PackB.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "map-b",
            ["Mods/ModB.SC2Mod"] = "mod-b"
        });

        var scanner1 = new PackageScanner(cachePath, _sevenZip);
        var first = await scanner1.ScanAsync([libDir]);
        Assert.Equal(2, first.Count);
        Assert.Equal(2, scanner1.LastScanSummary!.CacheMisses);

        var overrides = new Dictionary<string, PackageOverride>(StringComparer.OrdinalIgnoreCase)
        {
            [zipA] = new PackageOverride { Title = "Custom Overridden A", Campaign = CampaignType.HotS }
        };
        var scanner2 = new PackageScanner(cachePath, _sevenZip);
        var second = await scanner2.ScanAsync([libDir], overrides);
        Assert.Equal(2, scanner2.LastScanSummary!.CacheHits);
        var overriddenPkg = second.Single(p => p.SourcePath == zipA);
        Assert.Equal("Custom Overridden A", overriddenPkg.Title);
        Assert.Equal(CampaignType.HotS, overriddenPkg.Campaign);

        CreateZipIn(libDir, "PackB.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/void/paiur01.SC2Map"] = "map-b-updated",
            ["Maps/campaign/void/paiur02.SC2Map"] = "map-b-updated-2",
            ["Mods/ModB2.SC2Mod"] = "mod-b2"
        });
        File.SetLastWriteTimeUtc(zipB, DateTime.UtcNow.AddSeconds(5));

        var scanner3 = new PackageScanner(cachePath, _sevenZip);
        var third = await scanner3.ScanAsync([libDir]);
        Assert.Equal(1, scanner3.LastScanSummary!.CacheHits);
        Assert.Equal(1, scanner3.LastScanSummary.CacheMisses);

        File.Delete(zipA);
        var scanner4 = new PackageScanner(cachePath, _sevenZip);
        var fourth = await scanner4.ScanAsync([libDir]);
        Assert.Single(fourth);
        Assert.Equal(1, scanner4.LastScanSummary!.CacheHits);
    }

    [Fact]
    public async Task Scanner_HandlesConcurrentScans_AndSupportsCancellation()
    {
        var libDir = Path.Combine(_tempRoot, "LibParallel");
        var cachePath = Path.Combine(_tempRoot, "cache", "parallel_cache.json");
        Directory.CreateDirectory(libDir);

        for (int i = 1; i <= 6; i++)
        {
            CreateZipIn(libDir, $"Parallel_{i}.zip", new Dictionary<string, string>
            {
                ["metadata.txt"] = $"title=Parallel {i}\ncampaign=WoL\nversion=1.{i}\n",
                [$"thanson0{i}.SC2Map"] = $"map-{i}"
            });
        }

        var scanner = new PackageScanner(cachePath, _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        Assert.Equal(6, pkgs.Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scanner.ScanAsync([libDir], ct: cts.Token));
    }

    [Fact]
    public async Task ScannerAndInstaller_IsolatesLooseStandaloneMapAndCollectsMultiMapCandidates()
    {
        var libDir = Path.Combine(_tempRoot, "LibWild");
        Directory.CreateDirectory(libDir);

        CreateZipIn(libDir, "净化者建筑模型库.zip", new Dictionary<string, string>
        {
            ["净化者.SC2Map"] = "preview-map"
        });

        CreateZipIn(libDir, "CM_HTXL包.zip", new Dictionary<string, string>
        {
            ["CM_HTXL包/Maps/CM_Maps/亡者之夜.SC2Map"] = "m1",
            ["CM_HTXL包/Maps/CM_Maps/黑暗杀星.SC2Map"] = "m2",
            ["CM_HTXL包/Mods/CM/CM_Core.SC2Mod"] = "mod"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        Assert.Equal(2, pkgs.Count);

        var loose = pkgs.Single(p => p.Title == "净化者建筑模型库");
        Assert.Equal(PackageKind.LauncherCampaign, loose.Kind);
        Assert.Equal("CustomCampaigns/净化者建筑模型库/净化者.SC2Map", loose.LauncherMapRelativePath);

        var coop = pkgs.Single(p => p.Title == "CM_HTXL包");
        Assert.Equal(2, coop.SwitcherMapCandidates.Count);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Wild");
        var installer = new CampaignInstaller(_sevenZip);
        var looseActive = await installer.InstallLauncherCampaignAsync(loose, sc2Dir);
        var coopActive = await installer.InstallLauncherCampaignAsync(coop, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\净化者建筑模型库\净化者.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CM_Maps\黑暗杀星.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\CM\CM_Core.SC2Mod")));

        await installer.UninstallLauncherCampaignAsync(looseActive, sc2Dir, remainingLauncherCampaigns: [coopActive]);
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\净化者建筑模型库")));
    }

    [Fact]
    public void CampaignClassifier_InfersCampaignFromPathsAndNames()
    {
        Assert.Equal(CampaignType.WoL, CampaignClassifier.InferCampaignFromPaths(["thanson01.SC2Map"]));
        Assert.Equal(CampaignType.HotS, CampaignClassifier.InferCampaignFromPaths(["zchar01.SC2Map"]));
        Assert.Equal(CampaignType.LotV, CampaignClassifier.InferCampaignFromPaths(["paiur01.SC2Map"]));
        Assert.Equal(CampaignType.NCO, CampaignClassifier.InferCampaignFromPaths(["nova03.SC2Map"]));
        Assert.Equal(CampaignType.LotV, CampaignClassifier.InferCampaignFromName("Legacy of the Void Custom"));
        Assert.Equal(CampaignType.NCO, CampaignClassifier.InferCampaignFromName("诺娃隐秘行动改版"));
    }

    [Fact]
    public async Task PackageScanner_RecognizesUnpackedPackageDirectoryContainingOnlyTopLevelSc2MapFolder()
    {
        var libDir = Path.Combine(_tempRoot, "LibTopLevelDirMap");
        var pkgDir = Path.Combine(libDir, "LooseDirMapPack");
        var mapDir = Path.Combine(pkgDir, "PreviewShowcase.SC2Map");
        Directory.CreateDirectory(mapDir);
        await File.WriteAllTextAsync(Path.Combine(mapDir, "MapInfo"), "unpacked-map-info");

        Assert.True(PackageScanner.IsUnpackedPackageDirectory(pkgDir));

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.True(pkg.IsDirectory);
        Assert.Equal(pkgDir, pkg.SourcePath);
        Assert.Equal("LooseDirMapPack", pkg.Title);
        Assert.Equal(PackageKind.LauncherCampaign, pkg.Kind);
        Assert.Equal("CustomCampaigns/LooseDirMapPack/PreviewShowcase.SC2Map", pkg.LauncherMapRelativePath);
    }

    private string CreateMockSc2Root(string name)
    {
        var sc2Dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(sc2Dir);
        File.WriteAllText(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");
        return sc2Dir;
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
