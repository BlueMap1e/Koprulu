using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class KopruluTests : IDisposable
{
    private readonly string _tempRoot;

    public KopruluTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Scanner_DetectsBothCcmAndStandardZips()
    {
        var ccmZip = CreateZip("TestWoL(CCM).zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=Wings of Test\nauthor=Tester\nversion=1.0\ncampaign=WoL\n",
            ["TestMod.SC2Mod"] = "moddata",
            ["thanson01.SC2Map"] = "mapdata"
        });

        var stdZip = CreateZip("TestHotS(非CCM).zip", new Dictionary<string, string>
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "mapdata",
            ["Maps/campaign/swarm/evolution/zevolutionzergling.SC2Map"] = "evodata",
            ["Mods/SwarmTest.SC2Mod/Base.SC2Data"] = "modfolderdata"
        });

        var scanner = new PackageScanner();
        var packages = await scanner.ScanAsync([_tempRoot]);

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
    public async Task Installer_InstallsStandardAndCcmWithoutWipingSiblingCampaigns()
    {
        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        File.WriteAllText(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        CampaignInstaller.EnsureGameDirectories(sc2Dir);
        // Place a marker in HotS to ensure WoL install does not touch swarm/
        var hotsMarker = Path.Combine(sc2Dir, @"Maps\Campaign\swarm\zchar01.SC2Map");
        File.WriteAllText(hotsMarker, "existing-hots");

        var libDir = Path.Combine(_tempRoot, "Library");
        Directory.CreateDirectory(libDir);
        var wolZip = Path.Combine(libDir, "WoLPack(非CCM).zip");
        using (var stream = new FileStream(wolZip, FileMode.Create))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var (entryName, content) in new Dictionary<string, string>
            {
                ["Maps/campaign/thanson01.SC2Map"] = "wol-map",
                ["Mods/CustomWoL.SC2Mod"] = "wol-mod"
            })
            {
                var entry = archive.CreateEntry(entryName);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }

        var scanner = new PackageScanner();
        var pkg = (await scanner.ScanAsync([libDir])).Single();

        var installer = new CampaignInstaller();
        var active = await installer.InstallAsync(pkg, sc2Dir);

        Assert.Equal(CampaignType.WoL, active.Campaign);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\CustomWoL.SC2Mod")));
        Assert.True(File.Exists(hotsMarker), "Installing WoL must not delete HotS maps.");

        // Restore WoL to default
        var restored = await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Dir);
        Assert.False(restored.IsCustom);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.True(File.Exists(hotsMarker), "Restoring WoL must not delete HotS maps.");
    }

    [Fact]
    public async Task Scanner_DeduplicatesZipAndUnpackedFolder()
    {
        var libA = Path.Combine(_tempRoot, "LibA");
        var libB = Path.Combine(_tempRoot, "LibB", "UnpackedMod");
        Directory.CreateDirectory(libA);
        Directory.CreateDirectory(libB);

        // Unpacked folder
        File.WriteAllText(Path.Combine(libB, "metadata.txt"), "title=DupTest\ncampaign=HotS\nversion=1.0\n");
        File.WriteAllText(Path.Combine(libB, "zchar01.SC2Map"), "map");

        // Identical zip
        var zipPath = Path.Combine(libA, "DupTest.zip");
        using (var stream = new FileStream(zipPath, FileMode.Create))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("metadata.txt").Open()))
                w.Write("title=DupTest\ncampaign=HotS\nversion=1.0\n");
            using (var w = new StreamWriter(archive.CreateEntry("zchar01.SC2Map").Open()))
                w.Write("map");
        }

        var scanner = new PackageScanner();
        var packages = await scanner.ScanAsync([libA, Path.Combine(_tempRoot, "LibB")]);

        Assert.Single(packages);
        Assert.False(packages[0].IsDirectory);
        Assert.Equal(zipPath, packages[0].SourcePath);
    }

    [Fact]
    public async Task Installer_CleansUpUnusedModsOnSwitchAndRestore_AndArchivesLegacyMods()
    {
        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        var libDir = Path.Combine(_tempRoot, "Library");
        Directory.CreateDirectory(sc2Dir);
        Directory.CreateDirectory(libDir);
        File.WriteAllText(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        CampaignInstaller.EnsureGameDirectories(sc2Dir);
        // Legacy untracked mod left over from old SC2CCM
        File.WriteAllText(Path.Combine(sc2Dir, @"Mods\Legacy.SC2Mod"), "legacy");

        static string MakeZip(string path, Dictionary<string, string> entries)
        {
            using var s = new FileStream(path, FileMode.Create);
            using var a = new ZipArchive(s, ZipArchiveMode.Create);
            foreach (var (k, v) in entries)
            {
                using var w = new StreamWriter(a.CreateEntry(k).Open());
                w.Write(v);
            }
            return path;
        }

        MakeZip(Path.Combine(libDir, "WoL_A.zip"), new()
        {
            ["Maps/campaign/thanson01.SC2Map"] = "m",
            ["Mods/ModA.SC2Mod"] = "a",
            ["Mods/Shared.SC2Mod"] = "shared"
        });
        MakeZip(Path.Combine(libDir, "HotS_B.zip"), new()
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "m",
            ["Mods/ModB.SC2Mod"] = "b",
            ["Mods/Shared.SC2Mod"] = "shared"
        });
        MakeZip(Path.Combine(libDir, "WoL_C.zip"), new()
        {
            ["Maps/campaign/thanson01.SC2Map"] = "m",
            ["Mods/ModC.SC2Mod"] = "c"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        var wolA = pkgs.Single(p => p.Title == "WoL_A");
        var hotsB = pkgs.Single(p => p.Title == "HotS_B");
        var wolC = pkgs.Single(p => p.Title == "WoL_C");

        var installer = new CampaignInstaller();
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();

        state[CampaignType.WoL] = await installer.InstallAsync(wolA, sc2Dir, state);
        state[CampaignType.HotS] = await installer.InstallAsync(hotsB, sc2Dir, state);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ModA.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ModB.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\Shared.SC2Mod")));

        // Switch WoL to C: ModA should be removed, Shared must stay because HotS_B still uses it
        state[CampaignType.WoL] = await installer.InstallAsync(wolC, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\ModA.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ModC.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\Shared.SC2Mod")));

        // Restore WoL to default: ModC should be removed, Shared stays for HotS_B
        state[CampaignType.WoL] = await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\ModC.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\Shared.SC2Mod")));

        // Archive legacy untracked mod
        int archived = CampaignInstaller.ArchiveUnusedMods(sc2Dir, state);
        Assert.Equal(1, archived);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\Legacy.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\.disabled\Legacy.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ModB.SC2Mod")));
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

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal("7z Wings", pkg.Title);
        Assert.Equal(CampaignType.WoL, pkg.Campaign);
        Assert.Equal("7Z", pkg.SourceKindLabel);
        Assert.Contains("TestMod7z.SC2Mod", pkg.ModDependencies);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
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
        var zipPath = Path.Combine(libDir, "【虫群之心】自定义包.zip");
        using (var s = new FileStream(zipPath, FileMode.Create))
        using (var a = new ZipArchive(s, ZipArchiveMode.Create))
        {
            var e = a.CreateEntry("custom01.SC2Map");
            using var w = new StreamWriter(e.Open());
            w.Write("map");
        }

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(CampaignType.HotS, pkg.Campaign);
        Assert.False(pkg.IsModPatch);
    }

    [Fact]
    public async Task ScannerAndInstaller_ExtraModPatchLifecycle()
    {
        var libDir = Path.Combine(_tempRoot, "LibMods");
        Directory.CreateDirectory(libDir);

        // 1. Standalone .SC2Mod file
        var standaloneMod = Path.Combine(libDir, "SkinPatch.SC2Mod");
        await File.WriteAllTextAsync(standaloneMod, "skin-data");

        // 2. .SC2Mod component directory
        var folderMod = Path.Combine(libDir, "VoicePatch.SC2Mod");
        Directory.CreateDirectory(folderMod);
        await File.WriteAllTextAsync(Path.Combine(folderMod, "Base.SC2Data"), "voice-data");

        // 3. Archive containing only .SC2Mod
        var archiveMod = Path.Combine(libDir, "BalancePatch.zip");
        using (var s = new FileStream(archiveMod, FileMode.Create))
        using (var a = new ZipArchive(s, ZipArchiveMode.Create))
        {
            var e = a.CreateEntry("Mods/Balance.SC2Mod");
            using var w = new StreamWriter(e.Open());
            w.Write("balance-data");
        }

        var scanner = new PackageScanner();
        var packages = await scanner.ScanAsync([libDir]);
        Assert.Equal(3, packages.Count);
        Assert.All(packages, p => Assert.True(p.IsModPatch));
        Assert.All(packages, p => Assert.Equal("Mod补丁", p.FormatBadge));

        // Install standalone mod + archive mod into sandbox SC2
        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var skinPkg = packages.Single(p => p.SourcePath == standaloneMod);
        var voicePkg = packages.Single(p => p.SourcePath == folderMod);
        var skinInfo = await installer.InstallExtraModAsync(skinPkg, sc2Dir);
        var voiceInfo = await installer.InstallExtraModAsync(voicePkg, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\SkinPatch.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\VoicePatch.SC2Mod\Base.SC2Data")));

        // Archiving unused mods must protect active extra mods
        int archived = CampaignInstaller.ArchiveUnusedMods(
            sc2Dir,
            new Dictionary<CampaignType, ActiveCampaignInfo>(),
            protectedMods: skinInfo.InstalledMods.Concat(voiceInfo.InstalledMods));
        Assert.Equal(0, archived);

        // Uninstall SkinPatch
        await installer.UninstallExtraModAsync(skinInfo, sc2Dir, remainingExtraMods: [voiceInfo]);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\SkinPatch.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\VoicePatch.SC2Mod\Base.SC2Data")));
    }

    [Fact]
    public async Task ScannerAndInstaller_DecodeGbkZipEntryNamesWithoutGarbling()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var gbk = System.Text.Encoding.GetEncoding(936);

        var libDir = Path.Combine(_tempRoot, "LibGbk");
        Directory.CreateDirectory(libDir);
        var zipPath = Path.Combine(libDir, "特战队的隐秘行动1.3(CCM).zip");

        using (var s = new FileStream(zipPath, FileMode.Create))
        using (var a = new ZipArchive(s, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: gbk))
        {
            foreach (var (name, content) in new Dictionary<string, string>
            {
                ["metadata.txt"] = "title=特战队的隐秘行动\nauthor=HTXL\ncampaign=NCO\nversion=1.3",
                ["nova02.SC2Map"] = "map-data",
                ["特战队的隐秘行动.SC2Mod"] = "mod-data"
            })
            {
                var entry = a.CreateEntry(name);
                using var w = new StreamWriter(entry.Open());
                w.Write(content);
            }
        }

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Contains("特战队的隐秘行动.SC2Mod", pkg.ModDependencies);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var active = await installer.InstallAsync(pkg, sc2Dir);

        Assert.Contains("特战队的隐秘行动.SC2Mod", active.InstalledMods);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\特战队的隐秘行动.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\nova\nova02.SC2Map")));
    }

    [Fact]
    public async Task ScannerAndInstaller_DecodeGbkMetadataContentAndSpacesInPath()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var gbk = System.Text.Encoding.GetEncoding(936);

        var libDir = Path.Combine(_tempRoot, "Lib With Spaces");
        Directory.CreateDirectory(libDir);
        var zipPath = Path.Combine(libDir, "中文 GBK 战役包 (CCM).zip");

        using (var s = new FileStream(zipPath, FileMode.Create))
        using (var a = new ZipArchive(s, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: gbk))
        {
            var metaEntry = a.CreateEntry("metadata.txt");
            using (var metaStream = metaEntry.Open())
            {
                var metaBytes = gbk.GetBytes("title=自由之翼测试版\nauthor=测试作者\ncampaign=WoL\nversion=2.1\n");
                metaStream.Write(metaBytes);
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

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal("自由之翼测试版", pkg.Title);
        Assert.Equal("测试作者", pkg.Author);
        Assert.Equal(CampaignType.WoL, pkg.Campaign);
        Assert.Contains("中文依赖模组.SC2Mod", pkg.ModDependencies);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var active = await installer.InstallAsync(pkg, sc2Dir);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\中文依赖模组.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Contains("中文依赖模组.SC2Mod", active.InstalledMods);
    }

    [Fact]
    public async Task ScannerAndInstaller_HandleExpandedSc2MapDirectoryTrees()
    {
        var libDir = Path.Combine(_tempRoot, "LibExpandedMaps");
        Directory.CreateDirectory(libDir);
        var zipPath = CreateZipIn(libDir, "ExpandedLotV(非CCM).zip", new Dictionary<string, string>
        {
            ["CustomWrapper/paiur01.SC2Map/Base.SC2Data/GameData/UnitData.xml"] = "<Catalog/>",
            ["CustomWrapper/paiur01.SC2Map/DocumentInfo"] = "<DocInfo/>",
            ["CustomWrapper/paiur02.SC2Map/MapScript.galaxy"] = "void Init(){}",
            ["CustomWrapper/Mods/ExpandedMod.SC2Mod/Base.SC2Data/AbilData.xml"] = "<Catalog/>"
        });

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.False(pkg.IsModPatch);
        Assert.Equal(CampaignType.LotV, pkg.Campaign);
        Assert.Equal(2, pkg.MapCount);
        Assert.Contains("ExpandedMod.SC2Mod", pkg.ModDependencies);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var active = await installer.InstallAsync(pkg, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\void\paiur01.SC2Map\Base.SC2Data\GameData\UnitData.xml")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\void\paiur01.SC2Map\DocumentInfo")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\void\paiur02.SC2Map\MapScript.galaxy")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ExpandedMod.SC2Mod\Base.SC2Data\AbilData.xml")));
        Assert.Contains("ExpandedMod.SC2Mod", active.InstalledMods);
    }

    [Fact]
    public async Task ScannerAndInstaller_IgnorePayloadMetadataAndPreservePrologueAndNestedMods()
    {
        var libDir = Path.Combine(_tempRoot, "LibNested");
        Directory.CreateDirectory(libDir);
        CreateZipIn(libDir, "NestedLotV.zip", new Dictionary<string, string>
        {
            ["Outer/Sub/metadata.txt"] = "title=虚空嵌套包\nauthor=Tester\ncampaign=LotV\nversion=1.0\n",
            ["Outer/Sub/paiur01.SC2Map/metadata.txt"] = "title=WRONG_INNER_META\ncampaign=WoL\n",
            ["Outer/Sub/paiur01.SC2Map/MapScript.galaxy"] = "map",
            ["Outer/Sub/lotvprologue/pprologue01.SC2Map"] = "prologue",
            ["Outer/Sub/Mods/Alenger/1钢铁.SC2Mod/Base.SC2Data/UnitData.xml"] = "nested-mod"
        });

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(PackageFormat.Ccm, pkg.Format);
        Assert.Equal("虚空嵌套包", pkg.Title);
        Assert.Equal(CampaignType.LotV, pkg.Campaign);
        Assert.True(pkg.HasLotvPrologue);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();
        state[CampaignType.LotV] = await installer.InstallAsync(pkg, sc2Dir, state);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\void\paiur01.SC2Map\MapScript.galaxy")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\voidprologue\pprologue01.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\Alenger\1钢铁.SC2Mod\Base.SC2Data\UnitData.xml")));
        Assert.Contains(@"Alenger\1钢铁.SC2Mod", state[CampaignType.LotV].InstalledMods);

        // Restoring LotV must clean up nested mod and prologue
        await installer.RestoreDefaultAsync(CampaignType.LotV, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\voidprologue\pprologue01.SC2Map")));
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Mods\Alenger\1钢铁.SC2Mod")));
    }

    [Fact]
    public async Task Installer_PreservesHotsEvolutionSubdirAndHandlesFileToFolderModConflict()
    {
        var libDir = Path.Combine(_tempRoot, "LibEvoAndConflict");
        Directory.CreateDirectory(libDir);

        var packA = CreateZipIn(libDir, "HotS_Evo.zip", new Dictionary<string, string>
        {
            ["evolution/zevolutionzergling.SC2Map"] = "evo",
            ["zchar01.SC2Map"] = "char01",
            ["Mods/SharedConflict.SC2Mod"] = "file-mod"
        });

        var packB = CreateZipIn(libDir, "HotS_FolderMod.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "char01-b",
            ["Mods/SharedConflict.SC2Mod/Base.SC2Data/Data.xml"] = "folder-mod"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        var pkgA = pkgs.Single(p => p.SourcePath == packA);
        var pkgB = pkgs.Single(p => p.SourcePath == packB);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();

        state[CampaignType.HotS] = await installer.InstallAsync(pkgA, sc2Dir, state);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\swarm\evolution\zevolutionzergling.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod")));

        // Switch to packB where SharedConflict.SC2Mod is a folder instead of a file
        state[CampaignType.HotS] = await installer.InstallAsync(pkgB, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod")));
        Assert.True(Directory.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod\Base.SC2Data\Data.xml")));
    }

    [Fact]
    public async Task Scanner_IgnoresCorruptedArchiveWithoutCrashing()
    {
        var libDir = Path.Combine(_tempRoot, "LibCorrupt");
        Directory.CreateDirectory(libDir);
        await File.WriteAllTextAsync(Path.Combine(libDir, "Broken.zip"), "not-a-valid-zip-archive");
        CreateZipIn(libDir, "ValidWoL.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "ok"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        var valid = Assert.Single(pkgs);
        Assert.Equal("ValidWoL", valid.Title);
    }

    [Fact]
    public async Task ScannerAndInstaller_SupportLauncherCampaignsWithSharedModProtection()
    {
        var libDir = Path.Combine(_tempRoot, "LibSynergy");
        Directory.CreateDirectory(libDir);

        var wolpeZip = CreateZipIn(libDir, "自由之翼神族版.zip", new Dictionary<string, string>
        {
            ["自由之翼神族版/Maps/wingsoflibertyprotossedition/LauncherWOLPE.SC2Map"] = "launcher-wolpe",
            ["自由之翼神族版/Maps/wingsoflibertyprotossedition/WOLPE1.SC2Map"] = "map1",
            ["自由之翼神族版/Maps/wingsoflibertyprotossedition/map_cache.json"] = "{\"version\":\"1.8\"}",
            ["自由之翼神族版/Mods/[Mod] WOLPE.SC2Mod"] = "mod-wolpe",
            ["自由之翼神族版/Mods/[Mod] Shared.SC2Mod"] = "mod-shared",
            ["必读.txt"] = "readme"
        });

        var pcoZip = CreateZipIn(libDir, "隐秘行动神族版.zip", new Dictionary<string, string>
        {
            ["隐秘行动神族版/Maps/protosscovertops/LauncherPCO.SC2Map"] = "launcher-pco",
            ["隐秘行动神族版/Maps/protosscovertops/PCO1.SC2Map"] = "pco1",
            ["隐秘行动神族版/Maps/protosscovertops/map_cache.json"] = "{\"version\":\"1.0\"}",
            ["隐秘行动神族版/Mods/[Mod] Protoss Covert Ops.SC2Mod"] = "mod-pco",
            ["隐秘行动神族版/Mods/[Mod] Shared.SC2Mod"] = "mod-shared"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        Assert.Equal(2, pkgs.Count);

        var wolpePkg = pkgs.Single(p => p.SourcePath == wolpeZip);
        Assert.Equal(PackageKind.LauncherCampaign, wolpePkg.Kind);
        Assert.True(wolpePkg.IsLauncherCampaign);
        Assert.Equal("Switcher", wolpePkg.FormatBadge);
        Assert.Equal(CampaignType.WoL, wolpePkg.Campaign);
        Assert.Equal("wingsoflibertyprotossedition", wolpePkg.MapsSubdir);
        Assert.Equal("wingsoflibertyprotossedition/LauncherWOLPE.SC2Map", wolpePkg.LauncherMapRelativePath);
        Assert.Equal(2, wolpePkg.MapCount);

        var pcoPkg = pkgs.Single(p => p.SourcePath == pcoZip);
        Assert.Equal(PackageKind.LauncherCampaign, pcoPkg.Kind);
        Assert.Equal(CampaignType.NCO, pcoPkg.Campaign);
        Assert.Equal("protosscovertops", pcoPkg.MapsSubdir);
        Assert.Equal("protosscovertops/LauncherPCO.SC2Map", pcoPkg.LauncherMapRelativePath);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");
        CampaignInstaller.EnsureGameDirectories(sc2Dir);

        // Existing standard campaign map must not be disturbed by launcher installs
        var existingWol = Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map");
        await File.WriteAllTextAsync(existingWol, "existing-wol");

        var installer = new CampaignInstaller();
        var wolpeActive = await installer.InstallLauncherCampaignAsync(wolpePkg, sc2Dir);
        var pcoActive = await installer.InstallLauncherCampaignAsync(pcoPkg, sc2Dir);

        Assert.True(File.Exists(existingWol));
        Assert.False(File.Exists(Path.Combine(sc2Dir, "必读.txt")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\wingsoflibertyprotossedition\LauncherWOLPE.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\wingsoflibertyprotossedition\WOLPE1.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\wingsoflibertyprotossedition\map_cache.json")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\protosscovertops\LauncherPCO.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] WOLPE.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Protoss Covert Ops.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Shared.SC2Mod")));

        // Archiving unused mods must protect launcher campaign mods
        int archived = CampaignInstaller.ArchiveUnusedMods(
            sc2Dir,
            new Dictionary<CampaignType, ActiveCampaignInfo>(),
            protectedMods: wolpeActive.InstalledMods.Concat(pcoActive.InstalledMods));
        Assert.Equal(0, archived);

        // Uninstall WOLPE: removes its Maps subdir and unique mod, keeps Shared.SC2Mod for PCO
        await installer.UninstallLauncherCampaignAsync(
            wolpeActive,
            sc2Dir,
            remainingLauncherCampaigns: [pcoActive]);

        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\wingsoflibertyprotossedition")));
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] WOLPE.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Shared.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\protosscovertops\LauncherPCO.SC2Map")));

        // Uninstall PCO: removes PCO maps and now-unused Shared.SC2Mod
        await installer.UninstallLauncherCampaignAsync(
            pcoActive,
            sc2Dir,
            remainingLauncherCampaigns: []);

        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\protosscovertops")));
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Protoss Covert Ops.SC2Mod")));
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Shared.SC2Mod")));
        Assert.True(File.Exists(existingWol));
    }

    [Fact]
    public void StoragePaths_SwitchesBetweenStandardAndPortableModes()
    {
        var roaming = Path.Combine(_tempRoot, "Roaming");
        var local = Path.Combine(_tempRoot, "Local");
        var appDir = Path.Combine(_tempRoot, "App");
        Directory.CreateDirectory(appDir);

        // 1. No marker -> standard %AppData% / %LocalAppData%
        var std = AppStoragePaths.Resolve(appDir, roaming, local);
        Assert.False(std.IsPortable);
        Assert.Equal(Path.Combine(roaming, "Koprulu"), std.ConfigDirectory);
        Assert.Equal(Path.Combine(local, "Koprulu", "tools", "7zip-2409"), std.ToolsDirectory);
        Assert.Equal(Path.Combine(roaming, "Koprulu", "logs"), std.LogsDirectory);

        // 2. With Koprulu.portable marker -> portable data\ next to exe
        var marker = Path.Combine(appDir, AppStoragePaths.PortableMarkerFileName);
        File.WriteAllText(marker, "portable");
        var portable = AppStoragePaths.Resolve(appDir, roaming, local);
        Assert.True(portable.IsPortable);
        Assert.Equal(Path.Combine(appDir, "data"), portable.ConfigDirectory);
        Assert.Equal(Path.Combine(appDir, "data", "tools", "7zip-2409"), portable.ToolsDirectory);
        Assert.Equal(Path.Combine(appDir, "data", "logs"), portable.LogsDirectory);

        // 3. Root settings.json without marker or data\settings.json -> portable in appDir directly
        File.Delete(marker);
        File.WriteAllText(Path.Combine(appDir, "settings.json"), "{}");
        var rootPortable = AppStoragePaths.Resolve(appDir, roaming, local);
        Assert.True(rootPortable.IsPortable);
        Assert.Equal(appDir, rootPortable.ConfigDirectory);

        // 4. AppLogger writes daily log file into resolved LogsDirectory
        AppLogger.WriteLine(portable.LogsDirectory, "测试日志写入");
        var todayLog = Path.Combine(portable.LogsDirectory, $"koprulu-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(todayLog));
        Assert.Contains("测试日志写入", File.ReadAllText(todayLog));
    }

    [Fact]
    public async Task ScannerAndInstaller_SupportUedflStyleExpandedMapsAndMods()
    {
        var libDir = Path.Combine(_tempRoot, "LibUedfl");
        Directory.CreateDirectory(libDir);

        var zipPath = CreateZipIn(libDir, "UEDFL 1.14 中文版.zip", new Dictionary<string, string>
        {
            ["maps/uedfl/UEDFL_Launcher.SC2Map"] = "launcher",
            ["maps/uedfl/UEDFL_EP01M00_Routhe.SC2Map/DocumentInfo"] = "<DocInfo/>",
            ["maps/uedfl/UEDFL_EP01M00_Routhe.SC2Map/Base.SC2Data/GameData/UnitData.xml"] = "<Catalog/>",
            ["mods/UEDFL_Assets.SC2Mod"] = "assets-mod",
            ["mods/UEDFL_Campaign.SC2Mod/Base.SC2Data/Data.xml"] = "campaign-mod-folder",
            ["安装说明 必读！！！！.docx"] = "docx"
        });

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(PackageKind.LauncherCampaign, pkg.Kind);
        Assert.Equal("Switcher", pkg.FormatBadge);
        Assert.Equal("uedfl", pkg.MapsSubdir);
        Assert.Equal("uedfl/UEDFL_Launcher.SC2Map", pkg.LauncherMapRelativePath);
        Assert.Equal(2, pkg.MapCount);
        Assert.Equal(2, pkg.ModDependencies.Count);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var active = await installer.InstallLauncherCampaignAsync(pkg, sc2Dir);

        // InstalledMaps tracks only distinct map payload roots rather than every inner file
        Assert.Equal(2, active.InstalledMaps.Count);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\uedfl\UEDFL_Launcher.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\uedfl\UEDFL_EP01M00_Routhe.SC2Map\Base.SC2Data\GameData\UnitData.xml")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\UEDFL_Assets.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\UEDFL_Campaign.SC2Mod\Base.SC2Data\Data.xml")));
        Assert.False(File.Exists(Path.Combine(sc2Dir, "安装说明 必读！！！！.docx")));
        Assert.Empty(Directory.GetDirectories(sc2Dir, ".koprulu_stage_*"));

        await installer.UninstallLauncherCampaignAsync(active, sc2Dir);
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\uedfl")));
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\UEDFL_Assets.SC2Mod")));
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Mods\UEDFL_Campaign.SC2Mod")));
    }

    [Fact]
    public async Task Scanner_KeepsDistinctArchiveVersionsWhileDeduplicatingUnpackedFolder()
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

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);

        Assert.Equal(2, pkgs.Count);
        Assert.Contains(pkgs, p => p.Version == "1.4" && !p.IsDirectory);
        Assert.Contains(pkgs, p => p.Version == "1.5" && !p.IsDirectory);
    }

    [Fact]
    public async Task ScannerAndInstaller_IsolatesLooseStandaloneMapAndCollectsMultiMapCandidates()
    {
        var libDir = Path.Combine(_tempRoot, "LibWild");
        Directory.CreateDirectory(libDir);

        // 1. Loose standalone map with no Maps/ folder and no official campaign hint
        CreateZipIn(libDir, "净化者建筑模型库.zip", new Dictionary<string, string>
        {
            ["净化者.SC2Map"] = "preview-map"
        });

        // 2. Multi-map co-op pack with nested Mods/CM/
        CreateZipIn(libDir, "CM_HTXL包.zip", new Dictionary<string, string>
        {
            ["CM_HTXL包/Maps/CM_Maps/亡者之夜.SC2Map"] = "m1",
            ["CM_HTXL包/Maps/CM_Maps/黑暗杀星.SC2Map"] = "m2",
            ["CM_HTXL包/Mods/CM/CM_Core.SC2Mod"] = "mod"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        Assert.Equal(2, pkgs.Count);

        var loose = pkgs.Single(p => p.Title == "净化者建筑模型库");
        Assert.Equal(PackageKind.LauncherCampaign, loose.Kind);
        Assert.Equal("Switcher", loose.FormatBadge);
        Assert.Equal("CustomCampaigns/净化者建筑模型库", loose.MapsSubdir);
        Assert.Equal("CustomCampaigns/净化者建筑模型库/净化者.SC2Map", loose.LauncherMapRelativePath);

        var coop = pkgs.Single(p => p.Title == "CM_HTXL包");
        Assert.Equal(PackageKind.LauncherCampaign, coop.Kind);
        Assert.Equal(2, coop.SwitcherMapCandidates.Count);
        Assert.Contains("CM_Maps/亡者之夜.SC2Map", coop.SwitcherMapCandidates);
        Assert.Contains("CM_Maps/黑暗杀星.SC2Map", coop.SwitcherMapCandidates);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var looseActive = await installer.InstallLauncherCampaignAsync(loose, sc2Dir);
        var coopActive = await installer.InstallLauncherCampaignAsync(coop, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\净化者建筑模型库\净化者.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CM_Maps\黑暗杀星.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\CM\CM_Core.SC2Mod")));
        Assert.Equal(2, coopActive.AvailableMaps.Count);

        await installer.UninstallLauncherCampaignAsync(looseActive, sc2Dir, remainingLauncherCampaigns: [coopActive]);
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\净化者建筑模型库")));
    }

    [Fact]
    public async Task ScannerAndInstaller_ScanNestedStandaloneModsAndMapsWithoutSwallowingCategoryFolders()
    {
        var libDir = Path.Combine(_tempRoot, "LibNested");
        var scoreDir = Path.Combine(libDir, "Score");
        var storiesDir = Path.Combine(libDir, "Stories");
        var mapComponentDir = Path.Combine(storiesDir, "ExpandedPreview.SC2Map");
        Directory.CreateDirectory(scoreDir);
        Directory.CreateDirectory(storiesDir);
        Directory.CreateDirectory(mapComponentDir);

        var nestedMod = Path.Combine(scoreDir, "SCORE-Test.SC2Mod");
        await File.WriteAllTextAsync(nestedMod, "mod-bytes");

        var nestedMap = Path.Combine(storiesDir, "SoloMission.SC2Map");
        await File.WriteAllTextAsync(nestedMap, "map-bytes");

        await File.WriteAllTextAsync(Path.Combine(mapComponentDir, "MapScript.galaxy"), "galaxy-code");

        CreateZipIn(storiesDir, "SideStory.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "wol-map"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);

        // Should find 4 items: SCORE-Test.SC2Mod, SoloMission.SC2Map, ExpandedPreview.SC2Map, SideStory.zip
        // Must NOT treat "Score" or "Stories" or "LibNested" as fake ModPatch directories.
        Assert.Equal(4, pkgs.Count);
        Assert.Single(pkgs, p => p.SourcePath == nestedMod && p.IsModPatch);
        Assert.Single(pkgs, p => p.SourcePath == nestedMap && p.IsLauncherCampaign);
        Assert.Single(pkgs, p => p.SourcePath == mapComponentDir && p.IsLauncherCampaign && p.IsDirectory);
        Assert.Single(pkgs, p => p.Title == "SideStory" && p.Campaign == CampaignType.WoL);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var soloPkg = pkgs.Single(p => p.SourcePath == nestedMap);
        var expandedPkg = pkgs.Single(p => p.SourcePath == mapComponentDir);

        var soloActive = await installer.InstallLauncherCampaignAsync(soloPkg, sc2Dir);
        var expandedActive = await installer.InstallLauncherCampaignAsync(expandedPkg, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\SoloMission\SoloMission.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\ExpandedPreview\ExpandedPreview.SC2Map\MapScript.galaxy")));

        await installer.UninstallLauncherCampaignAsync(soloActive, sc2Dir, remainingLauncherCampaigns: [expandedActive]);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\SoloMission\SoloMission.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\CustomCampaigns\ExpandedPreview\ExpandedPreview.SC2Map\MapScript.galaxy")));
    }

    [Fact]
    public async Task ScannerAndInstaller_DetectEncryptedArchiveAndGuessFilenamePassword()
    {
        var libDir = Path.Combine(_tempRoot, "LibEncrypted");
        var srcDir = Path.Combine(_tempRoot, "SrcEncrypted");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(Path.Combine(srcDir, "Maps", "campaign"));
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Maps", "campaign", "thanson01.SC2Map"), "secret-map");

        var sevenZipDir = Path.Combine(_tempRoot, "7zTool");
        Directory.CreateDirectory(sevenZipDir);
        var asm = typeof(PackageScanner).Assembly;
        foreach (var (res, file) in new[]
        {
            ("Koprulu.Core.Assets.7zip.7z.exe", "7z.exe"),
            ("Koprulu.Core.Assets.7zip.7z.dll", "7z.dll")
        })
        {
            using var s = asm.GetManifestResourceStream(res)!;
            using var fs = File.Create(Path.Combine(sevenZipDir, file));
            await s.CopyToAsync(fs);
        }

        var zipWithHint = Path.Combine(libDir, "加密测试_解压密码123.zip");
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Path.Combine(sevenZipDir, "7z.exe"),
            WorkingDirectory = srcDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "a", "-tzip", "-p123", zipWithHint, "Maps" })
            psi.ArgumentList.Add(arg);
        using (var proc = System.Diagnostics.Process.Start(psi)!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        var scanner = new PackageScanner();
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.True(pkg.IsEncrypted);
        Assert.Equal("123", pkg.SuggestedPassword);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        await Assert.ThrowsAsync<ArchivePasswordException>(() =>
            installer.InstallAsync(pkg, sc2Dir, null, archivePassword: "wrong"));

        var active = await installer.InstallAsync(pkg, sc2Dir, null, archivePassword: pkg.SuggestedPassword);
        Assert.Equal("secret-map", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal(CampaignType.WoL, active.Campaign);
    }

    [Fact]
    public async Task Installer_PreserveExistingMapsOverlaysPartialPatchWithoutWipingBaseCampaign()
    {
        var libDir = Path.Combine(_tempRoot, "LibPartial");
        Directory.CreateDirectory(libDir);

        CreateZipIn(libDir, "BaseWoL.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "base-1",
            ["Maps/campaign/traynor01.SC2Map"] = "base-2",
            ["Mods/BaseMod.SC2Mod"] = "base-mod"
        });

        CreateZipIn(libDir, "PatchWoL.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "patched-1",
            ["Mods/PatchMod.SC2Mod"] = "patch-mod"
        });

        var scanner = new PackageScanner();
        var pkgs = await scanner.ScanAsync([libDir]);
        var basePkg = pkgs.Single(p => p.Title == "BaseWoL");
        var patchPkg = pkgs.Single(p => p.Title == "PatchWoL");

        Assert.True(patchPkg.IsPartialCampaignWarning);

        var sc2Dir = Path.Combine(_tempRoot, "StarCraft II");
        Directory.CreateDirectory(sc2Dir);
        await File.WriteAllTextAsync(Path.Combine(sc2Dir, "StarCraft II.exe"), "fake");

        var installer = new CampaignInstaller();
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();
        state[CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Dir, state);
        state[CampaignType.WoL] = await installer.InstallAsync(
            patchPkg, sc2Dir, state, preserveExistingMaps: true);

        Assert.Equal("patched-1", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("base-2", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\traynor01.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\BaseMod.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\PatchMod.SC2Mod")));
        Assert.Contains("BaseMod.SC2Mod", state[CampaignType.WoL].InstalledMods);
        Assert.Contains("PatchMod.SC2Mod", state[CampaignType.WoL].InstalledMods);
    }

    [Fact]
    public void SettingsService_BacksUpCorruptedSettingsBeforeFallingBack()
    {
        var configDir = Path.Combine(_tempRoot, "ConfigBackupTest");
        Directory.CreateDirectory(configDir);
        var settingsPath = Path.Combine(configDir, "settings.json");
        File.WriteAllText(settingsPath, "{ invalid json");

        var service = new SettingsService(configDir);
        var loaded = service.LoadSettings();

        Assert.NotNull(loaded);
        var backups = Directory.GetFiles(configDir, "settings.json.corrupted_*.bak");
        Assert.Single(backups);
        Assert.Equal("{ invalid json", File.ReadAllText(backups[0]));
    }

    [Fact]
    public void LauncherCampaignItemViewModel_RaisesPropertyChangedOnEntryMapUpdate()
    {
        var model = new ActiveLauncherCampaignInfo { LauncherMapRelativePath = @"mod\a.SC2Map" };
        var vm = new Koprulu.App.ViewModels.LauncherCampaignItemViewModel(model);
        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.LauncherMapRelativePath = @"mod\a.SC2Map";
        Assert.Empty(changedProps);

        vm.LauncherMapRelativePath = @"mod\b.SC2Map";
        Assert.Single(changedProps, nameof(Koprulu.App.ViewModels.LauncherCampaignItemViewModel.LauncherMapRelativePath));
        Assert.Equal(@"mod\b.SC2Map", model.LauncherMapRelativePath);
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

        // 1. Cold scan writes cache
        var scanner1 = new PackageScanner(cachePath);
        var first = await scanner1.ScanAsync([libDir]);
        Assert.Equal(2, first.Count);
        Assert.NotNull(scanner1.LastScanSummary);
        Assert.Equal(0, scanner1.LastScanSummary!.CacheHits);
        Assert.Equal(2, scanner1.LastScanSummary.CacheMisses);
        Assert.True(File.Exists(cachePath));

        // 2. Second scan (new scanner instance) hits disk cache while respecting updated overrides
        var overrides = new Dictionary<string, PackageOverride>(StringComparer.OrdinalIgnoreCase)
        {
            [zipA] = new PackageOverride { Title = "Custom Overridden A", Campaign = CampaignType.HotS }
        };
        var scanner2 = new PackageScanner(cachePath);
        var second = await scanner2.ScanAsync([libDir], overrides);
        Assert.Equal(2, second.Count);
        Assert.Equal(2, scanner2.LastScanSummary!.CacheHits);
        Assert.Equal(0, scanner2.LastScanSummary.CacheMisses);

        var overriddenPkg = second.Single(p => p.SourcePath == zipA);
        Assert.Equal("Custom Overridden A", overriddenPkg.Title);
        Assert.Equal(CampaignType.HotS, overriddenPkg.Campaign);

        // 3. Modifying PackB invalidates only PackB in cache
        CreateZipIn(libDir, "PackB.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/void/paiur01.SC2Map"] = "map-b-updated",
            ["Maps/campaign/void/paiur02.SC2Map"] = "map-b-updated-2",
            ["Mods/ModB2.SC2Mod"] = "mod-b2"
        });
        File.SetLastWriteTimeUtc(zipB, DateTime.UtcNow.AddSeconds(5));

        var scanner3 = new PackageScanner(cachePath);
        var third = await scanner3.ScanAsync([libDir]);
        Assert.Equal(1, scanner3.LastScanSummary!.CacheHits);
        Assert.Equal(1, scanner3.LastScanSummary.CacheMisses);

        var updatedB = third.Single(p => p.SourcePath == zipB);
        Assert.Equal(CampaignType.LotV, updatedB.Campaign);
        Assert.Equal(2, updatedB.MapCount);
        Assert.Contains("ModB2.SC2Mod", updatedB.ModDependencies);

        // 4. Deleting PackA prunes it cleanly on next scan
        File.Delete(zipA);
        var scanner4 = new PackageScanner(cachePath);
        var fourth = await scanner4.ScanAsync([libDir]);
        Assert.Single(fourth);
        Assert.Equal(1, scanner4.LastScanSummary!.CacheHits);
        Assert.Equal(0, scanner4.LastScanSummary.CacheMisses);
    }

    [Fact]
    public async Task Scanner_HandlesConcurrentArchiveScansCorrectly()
    {
        var libDir = Path.Combine(_tempRoot, "LibParallel");
        var cachePath = Path.Combine(_tempRoot, "cache", "parallel_cache.json");
        Directory.CreateDirectory(libDir);

        for (int i = 1; i <= 6; i++)
        {
            CreateZipIn(libDir, $"Parallel_{i}.zip", new Dictionary<string, string>
            {
                ["metadata.txt"] = $"title=Parallel {i}\ncampaign=WoL\nversion=1.{i}\n",
                [$"thanson0{i}.SC2Map"] = $"map-{i}",
                [$"Mod{i}.SC2Mod"] = $"mod-{i}"
            });
        }

        var scanner = new PackageScanner(cachePath);
        var pkgs = await scanner.ScanAsync([libDir]);

        Assert.Equal(6, pkgs.Count);
        Assert.Equal(6, scanner.LastScanSummary!.CacheMisses);
        Assert.Equal(0, scanner.LastScanSummary.CacheHits);

        var scannerCached = new PackageScanner(cachePath);
        var pkgsCached = await scannerCached.ScanAsync([libDir]);
        Assert.Equal(6, pkgsCached.Count);
        Assert.Equal(6, scannerCached.LastScanSummary!.CacheHits);
        Assert.Equal(0, scannerCached.LastScanSummary.CacheMisses);
    }

    [Fact]
    public void SettingsService_ResolvesAndPersistsThemeModeWithLegacyMigration()
    {
        var configDir = Path.Combine(_tempRoot, "ThemeMigrationTest");
        Directory.CreateDirectory(configDir);

        // 1. Fresh settings default to Auto
        var fresh = new AppSettings();
        Assert.Equal(AppThemeMode.Auto, fresh.ResolveThemeMode());

        // 2. Legacy settings with DarkTheme = false migrate to Light
        var settingsPath = Path.Combine(configDir, "settings.json");
        File.WriteAllText(settingsPath, """{"DarkTheme": false}""");
        var service = new SettingsService(configDir);
        var loadedLegacyLight = service.LoadSettings();
        Assert.Equal(AppThemeMode.Light, loadedLegacyLight.ResolveThemeMode());

        // 3. Explicit ThemeMode round-trips cleanly
        loadedLegacyLight.ThemeMode = AppThemeMode.Dark;
        service.SaveSettings(loadedLegacyLight);
        var reloaded = service.LoadSettings();
        Assert.Equal(AppThemeMode.Dark, reloaded.ResolveThemeMode());
    }

    [Fact]
    public void AppLogger_WritesDedicatedCrashLogAndDailySummary()
    {
        var logsDir = Path.Combine(_tempRoot, "CrashLogs");
        var ex = new InvalidOperationException("boom-test");

        var crashPath = AppLogger.WriteCrashLog(logsDir, "TestSource", ex);

        Assert.NotNull(crashPath);
        Assert.True(File.Exists(crashPath));
        var crashText = File.ReadAllText(crashPath!);
        Assert.Contains("TestSource", crashText);
        Assert.Contains("InvalidOperationException", crashText);
        Assert.Contains("boom-test", crashText);

        var dailyLog = Path.Combine(logsDir, $"koprulu-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(dailyLog));
        Assert.Contains("[CRASH:TestSource]", File.ReadAllText(dailyLog));
    }

    [Fact]
    public void UpdateChecker_ParsesTagsAndDetectsNewerVersionsAccurately()
    {
        var current = new Version(1, 2, 1, 0);

        var newerJson = """
            {
              "tag_name": "v1.3.0",
              "name": "Release v1.3.0",
              "html_url": "https://github.com/BlueMap1e/Koprulu/releases/tag/v1.3.0"
            }
            """;
        var newer = UpdateChecker.ParseReleaseJson(newerJson, current);
        Assert.True(newer.HasUpdate);
        Assert.Equal("v1.3.0", newer.LatestTag);
        Assert.Equal(new Version(1, 3, 0, 0), newer.LatestVersion);

        var sameJson = """{"tag_name": "v1.2.1", "html_url": "https://example.com"}""";
        var same = UpdateChecker.ParseReleaseJson(sameJson, current);
        Assert.False(same.HasUpdate);

        var prereleaseSameJson = """{"tag_name": "v1.2.1-beta.1", "html_url": "https://example.com"}""";
        var preSame = UpdateChecker.ParseReleaseJson(prereleaseSameJson, current);
        Assert.False(preSame.HasUpdate);
    }

    [Fact]
    public void StarCraftLocator_ResolvesSingleAndMultiAccountSavesDirectories()
    {
        var docs = Path.Combine(_tempRoot, "Docs");
        var accounts = Path.Combine(docs, "StarCraft II", "Accounts");
        var acc1Saves = Path.Combine(accounts, "123456", "1-S2-1-100", "Saves");
        Directory.CreateDirectory(acc1Saves);

        // Single Saves folder across toon handles -> directly returns it
        Assert.Equal(acc1Saves, StarCraftLocator.ResolveSavesDirectory(docs));

        // Multiple accounts/regions -> picks the Saves folder with the newest .SC2Save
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

        // Root offline/Switcher Saves folder with newer .SC2Save -> takes precedence
        var rootSaves = Path.Combine(docs, "StarCraft II", "Saves");
        var rootMultiSaves = Path.Combine(rootSaves, "Multiplayer");
        Directory.CreateDirectory(rootMultiSaves);
        var offlineSave = Path.Combine(rootMultiSaves, "switcher_latest.SC2Save");
        File.WriteAllText(offlineSave, "offline");
        File.SetLastWriteTimeUtc(offlineSave, DateTime.UtcNow.AddMinutes(5));

        Assert.Equal(rootSaves, StarCraftLocator.ResolveSavesDirectory(docs));
    }

    [Fact]
    public void StarCraftLocator_ResolvesRootOfflineSavesWithoutAccounts()
    {
        var docs = Path.Combine(_tempRoot, "DocsOfflineOnly");
        var rootSaves = Path.Combine(docs, "StarCraft II", "Saves");
        Directory.CreateDirectory(rootSaves);

        Assert.Equal(rootSaves, StarCraftLocator.ResolveSavesDirectory(docs));
    }

    [Fact]
    public void StarCraftLocator_ResolvesOfflineHotkeyLocation()
    {
        var docs = Path.Combine(_tempRoot, "DocsHotkeys");
        var missing = StarCraftLocator.ResolveOfflineHotkeyLocation(docs);
        Assert.NotNull(missing);
        Assert.False(missing.Value.DefaultHotkeyFileExists);
        Assert.Equal(Path.Combine(docs, "StarCraft II", "Hotkeys"), missing.Value.HotkeysDirectory);

        Directory.CreateDirectory(missing.Value.HotkeysDirectory);
        File.WriteAllText(missing.Value.DefaultHotkeyFilePath, "[Hotkeys]\nTargetChoose=LeftMouseButton,R\n");

        var present = StarCraftLocator.ResolveOfflineHotkeyLocation(docs);
        Assert.NotNull(present);
        Assert.True(present.Value.DefaultHotkeyFileExists);
        Assert.Equal(missing.Value.DefaultHotkeyFilePath, present.Value.DefaultHotkeyFilePath);
    }

    [Fact]
    public void SettingsService_PersistsWindowLayoutState()
    {
        var configDir = Path.Combine(_tempRoot, "WindowLayoutConfig");
        var service = new SettingsService(configDir);
        var settings = new AppSettings
        {
            WindowWidth = 1280,
            WindowHeight = 820,
            IsWindowMaximized = true,
            SidebarWidth = 260
        };

        service.SaveSettings(settings);
        var loaded = service.LoadSettings();

        Assert.Equal(1280, loaded.WindowWidth);
        Assert.Equal(820, loaded.WindowHeight);
        Assert.True(loaded.IsWindowMaximized);
        Assert.Equal(260, loaded.SidebarWidth);
    }

    [Fact]
    public async Task PackageImporter_ClassifiesMixedDropsAndImportsSequentiallyWithProgress()
    {
        var staging = Path.Combine(_tempRoot, "DropStaging");
        var libDir = Path.Combine(_tempRoot, "TargetLibrary");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(libDir);

        // 1. Standalone archive
        var zipFile = CreateZipIn(staging, "DropCampaign.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "wol-map"
        });

        // 2. Unpacked campaign directory
        var unpackedDir = Path.Combine(staging, "UnpackedHotS");
        Directory.CreateDirectory(unpackedDir);
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "metadata.txt"), "title=Unpacked HotS\ncampaign=HotS\n");
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "zchar01.SC2Map"), "hots-map");

        // 3. Component .SC2Mod directory
        var modDir = Path.Combine(staging, "DropMod.SC2Mod");
        Directory.CreateDirectory(modDir);
        await File.WriteAllTextAsync(Path.Combine(modDir, "Base.SC2Data"), "mod-xml");

        // 4. General collection folder containing another archive + unpacked folder + ignored txt
        var collectionDir = Path.Combine(staging, "CollectionFolder");
        var nestedPkgDir = Path.Combine(collectionDir, "NestedWoL");
        Directory.CreateDirectory(nestedPkgDir);
        await File.WriteAllTextAsync(Path.Combine(nestedPkgDir, "metadata.txt"), "title=Nested WoL\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(nestedPkgDir, "thanson01.SC2Map"), "nested-map");
        var collectionZip = CreateZipIn(collectionDir, "CollectionPack.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/nova/nova01.SC2Map"] = "nco-map"
        });
        var ignoredTxt = Path.Combine(staging, "notes.txt");
        await File.WriteAllTextAsync(ignoredTxt, "ignore-me");

        // Classify mixed drop
        var classified = PackageImporter.ClassifyDroppedPaths(
            [zipFile, unpackedDir, modDir, collectionDir, ignoredTxt]);

        Assert.Single(classified.PackageFiles, Path.GetFullPath(zipFile));
        Assert.Equal(2, classified.PackageDirectories.Count);
        Assert.Contains(Path.GetFullPath(unpackedDir), classified.PackageDirectories);
        Assert.Contains(Path.GetFullPath(modDir), classified.PackageDirectories);
        Assert.Single(classified.GeneralDirectories, Path.GetFullPath(collectionDir));
        Assert.Equal(1, classified.IgnoredCount);

        // Extract importable items from collection folder
        var (colFiles, colDirs) = PackageImporter.CollectImportableItemsFromDirectory(collectionDir);
        Assert.Single(colFiles, Path.GetFullPath(collectionZip));
        Assert.Single(colDirs, Path.GetFullPath(nestedPkgDir));

        // Import combined items sequentially with progress
        var importer = new PackageImporter();
        var reportedPercentages = new List<double>();
        var progress = new Progress<InstallProgress>(p => reportedPercentages.Add(p.Percentage));

        var allFiles = classified.PackageFiles.Concat(colFiles).ToList();
        var allDirs = classified.PackageDirectories.Concat(colDirs).ToList();
        var summary = await importer.ImportAsync(allFiles, allDirs, libDir, progress);

        Assert.Equal(5, summary.ImportedItemCount);
        Assert.Equal(0, summary.SkippedSameLocationCount);
        Assert.True(File.Exists(Path.Combine(libDir, "DropCampaign.zip")));
        Assert.True(File.Exists(Path.Combine(libDir, "CollectionPack.zip")));
        Assert.True(File.Exists(Path.Combine(libDir, @"UnpackedHotS\metadata.txt")));
        Assert.True(File.Exists(Path.Combine(libDir, @"DropMod.SC2Mod\Base.SC2Data")));
        Assert.True(File.Exists(Path.Combine(libDir, @"NestedWoL\metadata.txt")));
        Assert.Empty(Directory.EnumerateFiles(libDir, "*.koprulu_import.tmp", SearchOption.AllDirectories));

        // Re-importing items already inside target library skips self-copy safely
        var selfSummary = await importer.ImportAsync(
            [Path.Combine(libDir, "DropCampaign.zip")],
            [Path.Combine(libDir, "UnpackedHotS"), libDir],
            libDir);
        Assert.Equal(0, selfSummary.ImportedItemCount);
        Assert.Equal(3, selfSummary.SkippedSameLocationCount);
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

        // UI settings reset
        Assert.Equal(AppThemeMode.Auto, reloaded.ResolveThemeMode());
        Assert.Null(reloaded.WindowWidth);
        Assert.Null(reloaded.WindowHeight);
        Assert.False(reloaded.IsWindowMaximized);
        Assert.Null(reloaded.SidebarWidth);
        Assert.Equal(0, reloaded.LastWorkspaceNavIndex);

        // Business data preserved
        Assert.Equal(@"D:\Games\StarCraft II", reloaded.StarCraft2Path);
        Assert.Single(reloaded.LibraryPaths, @"D:\Campaigns");
        Assert.Equal("Custom Name", reloaded.Overrides["pack-1"].Title);
        Assert.Single(reloaded.InstalledExtraMods);
        Assert.Single(reloaded.InstalledLauncherCampaigns);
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

    private string CreateZip(string fileName, Dictionary<string, string> files)
    {
        var path = Path.Combine(_tempRoot, fileName);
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
