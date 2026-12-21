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
