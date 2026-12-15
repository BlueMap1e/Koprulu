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
