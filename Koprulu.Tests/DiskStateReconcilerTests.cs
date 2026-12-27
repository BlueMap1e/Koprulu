using System.Text;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class DiskStateReconcilerTests : IDisposable
{
    private readonly string _tempRoot;

    public DiskStateReconcilerTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluReconcileTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public void DetectActiveCampaigns_DetectsDirectoryStyleSc2MapsAcrossAllFourSlots()
    {
        var sc2Root = CreateMockSc2Root("DirMaps");
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map"));
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Campaign\swarm\zchar01.SC2Map"));
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Campaign\void\paiur01.SC2Map"));
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Campaign\nova\nova01.SC2Map"));

        var detected = CampaignInstaller.DetectActiveCampaigns(sc2Root);

        Assert.True(detected[CampaignType.WoL].IsCustom);
        Assert.True(detected[CampaignType.HotS].IsCustom);
        Assert.True(detected[CampaignType.LotV].IsCustom);
        Assert.True(detected[CampaignType.NCO].IsCustom);
    }

    [Fact]
    public void DetectActiveCampaigns_DetectsLotvWhenOnlyVoidPrologueHasMaps()
    {
        var sc2Root = CreateMockSc2Root("PrologueOnly");
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Campaign\void"));
        var prologueDir = Path.Combine(sc2Root, @"Maps\Campaign\voidprologue");
        Directory.CreateDirectory(prologueDir);
        Directory.CreateDirectory(Path.Combine(prologueDir, "pprologue01.SC2Map"));

        var detected = CampaignInstaller.DetectActiveCampaigns(sc2Root);

        Assert.False(detected[CampaignType.WoL].IsCustom);
        Assert.True(detected[CampaignType.LotV].IsCustom);
        Assert.Equal("非CCM", detected[CampaignType.LotV].FormatBadge);
    }

    [Fact]
    public void MetadataParser_AndDiskDetection_SupportGbkAndUtf16BomWithoutGarbledText()
    {
        var sc2Root = CreateMockSc2Root("Encodings");

        var wolMeta = Path.Combine(sc2Root, @"Maps\Campaign\metadata.txt");
        var gbkBytes = Encoding.GetEncoding(936).GetBytes("title=自由之翼中文战役\nauthor=测试作者\nversion=1.2\ncampaign=WoL\n");
        File.WriteAllBytes(wolMeta, gbkBytes);

        var hotsDir = Path.Combine(sc2Root, @"Maps\Campaign\swarm");
        Directory.CreateDirectory(hotsDir);
        var utf16LeBytes = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes("title=虫群之心UTF16\nauthor=作者B\ncampaign=HotS\n"))
            .ToArray();
        File.WriteAllBytes(Path.Combine(hotsDir, "metadata.txt"), utf16LeBytes);

        var voidDir = Path.Combine(sc2Root, @"Maps\Campaign\void");
        Directory.CreateDirectory(voidDir);
        var utf16BeBytes = Encoding.BigEndianUnicode.GetPreamble()
            .Concat(Encoding.BigEndianUnicode.GetBytes("title=虚空之遗BE\ncampaign=LotV\n"))
            .ToArray();
        File.WriteAllBytes(Path.Combine(voidDir, "metadata.txt"), utf16BeBytes);

        var detected = CampaignInstaller.DetectActiveCampaigns(sc2Root);

        Assert.Equal("自由之翼中文战役", detected[CampaignType.WoL].Title);
        Assert.Equal("测试作者", detected[CampaignType.WoL].Author);
        Assert.Equal("虫群之心UTF16", detected[CampaignType.HotS].Title);
        Assert.Equal("虚空之遗BE", detected[CampaignType.LotV].Title);
    }

    [Fact]
    public void DetectActiveCampaigns_DoesNotGraftOldMods_WhenExternalCcmCampaignReplacedDisk()
    {
        var sc2Root = CreateMockSc2Root("ExternalReplace");
        File.WriteAllText(
            Path.Combine(sc2Root, @"Maps\Campaign\metadata.txt"),
            "title=ExternalNewCamp\nauthor=SomeoneElse\nversion=2.0\ncampaign=WoL\n");

        var savedState = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = new()
            {
                Campaign = CampaignType.WoL,
                Title = "OldInstalledCamp",
                FormatBadge = "CCM",
                SourcePath = @"D:\Old.zip",
                ActivatedAt = new DateTime(2026, 1, 1),
                InstalledMods = ["OldOnly.SC2Mod"]
            }
        };

        var detected = CampaignInstaller.DetectActiveCampaigns(sc2Root, savedState);

        Assert.Equal("ExternalNewCamp", detected[CampaignType.WoL].Title);
        Assert.Null(detected[CampaignType.WoL].SourcePath);
        Assert.Null(detected[CampaignType.WoL].ActivatedAt);
        Assert.Empty(detected[CampaignType.WoL].InstalledMods);
    }

    [Fact]
    public void ReconcileStateWithDisk_RemovesMissingExtraModsAndSwitchers_AndUpdatesChangedEntries()
    {
        var sc2Root = CreateMockSc2Root("ReconcileDisk");
        File.WriteAllText(Path.Combine(sc2Root, @"Mods\KeepMod.SC2Mod"), "keep");
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Custom\CampA"));
        File.WriteAllText(Path.Combine(sc2Root, @"Maps\Custom\CampA\m02.SC2Map"), "map2");

        var extraMods = new List<ActiveExtraModInfo>
        {
            new()
            {
                Id = "missing-extra",
                Title = "Missing",
                InstalledMods = ["Deleted.SC2Mod"]
            },
            new()
            {
                Id = "partial-extra",
                Title = "Partial",
                InstalledMods = ["Deleted.SC2Mod", "KeepMod.SC2Mod"]
            }
        };

        var launchers = new List<ActiveLauncherCampaignInfo>
        {
            new()
            {
                Id = "missing-launcher",
                Title = "GoneSwitcher",
                InstalledMaps = [@"Custom\Gone\m01.SC2Map"]
            },
            new()
            {
                Id = "partial-launcher",
                Title = "PartialSwitcher",
                LauncherMapRelativePath = @"Custom\CampA\m01.SC2Map",
                AvailableMaps = [@"Custom\CampA\m01.SC2Map", @"Custom\CampA\m02.SC2Map"],
                InstalledMaps = [@"Custom\CampA\m01.SC2Map", @"Custom\CampA\m02.SC2Map"],
                InstalledMods = ["Deleted.SC2Mod", "KeepMod.SC2Mod"]
            }
        };

        bool changed = CampaignInstaller.ReconcileStateWithDisk(sc2Root, extraMods, launchers);

        Assert.True(changed);
        var keptExtra = Assert.Single(extraMods);
        Assert.Equal("partial-extra", keptExtra.Id);
        Assert.Equal(["KeepMod.SC2Mod"], keptExtra.InstalledMods);

        var keptLauncher = Assert.Single(launchers);
        Assert.Equal("partial-launcher", keptLauncher.Id);
        Assert.Equal([@"Custom\CampA\m02.SC2Map"], keptLauncher.InstalledMaps);
        Assert.Equal(@"Custom\CampA\m02.SC2Map", keptLauncher.LauncherMapRelativePath);
        Assert.Equal(["KeepMod.SC2Mod"], keptLauncher.InstalledMods);
    }

    [Fact]
    public void ReconcileStateWithDisk_ClearsStaleAvailableMaps_WhenAllAvailableMapsDeletedWhileInstalledMapsRemain()
    {
        var sc2Root = CreateMockSc2Root("ReconcileStaleAvailable");
        Directory.CreateDirectory(Path.Combine(sc2Root, @"Maps\Custom\CampA"));
        File.WriteAllText(Path.Combine(sc2Root, @"Maps\Custom\CampA\kept01.SC2Map"), "kept");

        var launchers = new List<ActiveLauncherCampaignInfo>
        {
            new()
            {
                Id = "stale-available-launcher",
                Title = "StaleAvailable",
                LauncherMapRelativePath = @"Custom\CampA\deleted01.SC2Map",
                AvailableMaps = [@"Custom\CampA\deleted01.SC2Map", @"Custom\CampA\deleted02.SC2Map"],
                InstalledMaps = [@"Custom\CampA\kept01.SC2Map"]
            }
        };

        bool changed = CampaignInstaller.ReconcileStateWithDisk(sc2Root, [], launchers);

        Assert.True(changed);
        var kept = Assert.Single(launchers);
        Assert.Empty(kept.AvailableMaps);
        Assert.Equal([@"Custom\CampA\kept01.SC2Map"], kept.InstalledMaps);
        Assert.Equal(@"Custom\CampA\kept01.SC2Map", kept.LauncherMapRelativePath);
    }

    private string CreateMockSc2Root(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        return root;
    }
}
