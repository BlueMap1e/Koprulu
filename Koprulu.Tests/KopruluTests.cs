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
    public async Task Scanner_InspectsRealBattleNetLibrary_WhenPresent()
    {
        const string realLib = @"E:\Battle.net\SC2 Campaign Mods";
        if (!Directory.Exists(realLib))
            return;

        var scanner = new PackageScanner();
        var packages = await scanner.ScanAsync([realLib]);

        Assert.NotEmpty(packages);
        Assert.Contains(packages, p => p.Format == PackageFormat.Ccm);
        Assert.Contains(packages, p => p.Format == PackageFormat.Standard);
        Assert.All(packages, p => Assert.NotEqual(CampaignType.Unknown, p.Campaign));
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
