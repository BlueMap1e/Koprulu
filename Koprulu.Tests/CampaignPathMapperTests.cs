using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class CampaignPathMapperTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SevenZipClient _sevenZip;

    public CampaignPathMapperTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluMapperTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public void ParseSltListing_ParsesFoldersFilesAndEncryptionFlag()
    {
        const string sample = """
            Path = Maps
            Folder = +
            Attributes = D

            Path = Maps\campaign\thanson01.SC2Map
            Folder = -
            Encrypted = +
            Attributes = A

            Path = Mods\MyMod.SC2Mod\Base.SC2Data
            Attributes = A
            """;

        var listing = SevenZipClient.ParseSltListing(sample);
        Assert.True(listing.IsEncrypted);
        Assert.Equal(["Maps/campaign/thanson01.SC2Map", "Mods/MyMod.SC2Mod/Base.SC2Data"], listing.FilePaths);

        var crlfListing = SevenZipClient.ParseSltListing(sample.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        Assert.True(crlfListing.IsEncrypted);
        Assert.Equal(["Maps/campaign/thanson01.SC2Map", "Mods/MyMod.SC2Mod/Base.SC2Data"], crlfListing.FilePaths);
    }

    [Fact]
    public void PayloadPathHelper_IgnoresMetadataInsidePayloadTree()
    {
        string[] paths =
        [
            "Outer/Sub/paiur01.SC2Map/metadata.txt",
            "Outer/Sub/Mods/A.SC2Mod/metadata.txt",
            "Outer/Sub/metadata.txt"
        ];

        var found = PayloadPathHelper.FindPackageMetadataPath(paths);
        Assert.Equal("Outer/Sub/metadata.txt", found);
    }

    [Fact]
    public void CampaignPathMapper_TryMapToIsolatedCampaignSlot_EnforcesSlotBoundaries()
    {
        Assert.True(CampaignPathMapper.TryMapToIsolatedCampaignSlot(CampaignType.HotS, "swarm/zchar01.SC2Map", out var hotsRel, out var hotsPro));
        Assert.Equal("zchar01.SC2Map", hotsRel);
        Assert.False(hotsPro);

        Assert.False(CampaignPathMapper.TryMapToIsolatedCampaignSlot(CampaignType.WoL, "swarm/zchar01.SC2Map", out _, out _));

        Assert.True(CampaignPathMapper.TryMapToIsolatedCampaignSlot(CampaignType.LotV, "voidprologue/p01.SC2Map", out var proRel, out var isPro));
        Assert.Equal("p01.SC2Map", proRel);
        Assert.True(isPro);

        Assert.False(CampaignPathMapper.TryMapToIsolatedCampaignSlot(CampaignType.NCO, "voidprologue/p01.SC2Map", out _, out _));
    }

    [Fact]
    public void MetadataParser_ParsesCcmFieldsAndPrologueFlags()
    {
        var meta = MetadataParser.ParseCcmMetadata("title=My Camp\nauthor=Dev\nversion=2.1\ndesc=Test\ncampaign=LotV\nlotvprologue=yes\n");
        Assert.Equal("My Camp", meta.Title);
        Assert.Equal("Dev", meta.Author);
        Assert.Equal("2.1", meta.Version);
        Assert.Equal("Test", meta.Description);
        Assert.Equal(CampaignType.LotV, meta.Campaign);
        Assert.True(meta.HasLotvPrologue);
    }

    [Fact]
    public async Task Installer_InstallsStandardAndCcmWithoutWipingSiblingCampaigns()
    {
        var sc2Dir = CreateMockSc2Root("StarCraft II");
        CampaignInstaller.EnsureGameDirectories(sc2Dir);
        var hotsMarker = Path.Combine(sc2Dir, @"Maps\Campaign\swarm\zchar01.SC2Map");
        File.WriteAllText(hotsMarker, "existing-hots");

        var libDir = Path.Combine(_tempRoot, "Library");
        Directory.CreateDirectory(libDir);
        CreateZipIn(libDir, "WoLPack(非CCM).zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "wol-map",
            ["Mods/CustomWoL.SC2Mod"] = "wol-mod"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = (await scanner.ScanAsync([libDir])).Single();

        var installer = new CampaignInstaller(_sevenZip);
        var active = await installer.InstallAsync(pkg, sc2Dir);

        Assert.Equal(CampaignType.WoL, active.Campaign);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\CustomWoL.SC2Mod")));
        Assert.True(File.Exists(hotsMarker));

        var restored = await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Dir);
        Assert.False(restored.IsCustom);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.True(File.Exists(hotsMarker));
    }

    [Fact]
    public async Task Installer_CleansUpUnusedModsOnSwitchAndRestore_AndArchivesLegacyMods()
    {
        var sc2Dir = CreateMockSc2Root("StarCraft II_Mods");
        var libDir = Path.Combine(_tempRoot, "LibraryMods");
        Directory.CreateDirectory(libDir);

        CampaignInstaller.EnsureGameDirectories(sc2Dir);
        File.WriteAllText(Path.Combine(sc2Dir, @"Mods\Legacy.SC2Mod"), "legacy");

        CreateZipIn(libDir, "WoL_A.zip", new()
        {
            ["Maps/campaign/thanson01.SC2Map"] = "m",
            ["Mods/ModA.SC2Mod"] = "a",
            ["Mods/Shared.SC2Mod"] = "shared"
        });
        CreateZipIn(libDir, "HotS_B.zip", new()
        {
            ["Maps/campaign/swarm/zchar01.SC2Map"] = "m",
            ["Mods/ModB.SC2Mod"] = "b",
            ["Mods/Shared.SC2Mod"] = "shared"
        });
        CreateZipIn(libDir, "WoL_C.zip", new()
        {
            ["Maps/campaign/thanson01.SC2Map"] = "m",
            ["Mods/ModC.SC2Mod"] = "c"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var wolA = pkgs.Single(p => p.Title == "WoL_A");
        var hotsB = pkgs.Single(p => p.Title == "HotS_B");
        var wolC = pkgs.Single(p => p.Title == "WoL_C");

        var installer = new CampaignInstaller(_sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();
        state[CampaignType.WoL] = await installer.InstallAsync(wolA, sc2Dir, state);
        state[CampaignType.HotS] = await installer.InstallAsync(hotsB, sc2Dir, state);

        state[CampaignType.WoL] = await installer.InstallAsync(wolC, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\ModA.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ModC.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\Shared.SC2Mod")));

        state[CampaignType.WoL] = await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\ModC.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\Shared.SC2Mod")));

        int archived = CampaignInstaller.ArchiveUnusedMods(sc2Dir, state);
        Assert.Equal(1, archived);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\Legacy.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\.disabled\Legacy.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\ModB.SC2Mod")));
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

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var pkgA = pkgs.Single(p => p.SourcePath == packA);
        var pkgB = pkgs.Single(p => p.SourcePath == packB);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Evo");
        var installer = new CampaignInstaller(_sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();

        state[CampaignType.HotS] = await installer.InstallAsync(pkgA, sc2Dir, state);
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Maps\Campaign\swarm\evolution\zevolutionzergling.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod")));

        state[CampaignType.HotS] = await installer.InstallAsync(pkgB, sc2Dir, state);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod")));
        Assert.True(Directory.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\SharedConflict.SC2Mod\Base.SC2Data\Data.xml")));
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

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var basePkg = pkgs.Single(p => p.Title == "BaseWoL");
        var patchPkg = pkgs.Single(p => p.Title == "PatchWoL");

        Assert.True(patchPkg.IsPartialCampaignWarning);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Partial");
        var installer = new CampaignInstaller(_sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();
        state[CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Dir, state);
        state[CampaignType.WoL] = await installer.InstallAsync(patchPkg, sc2Dir, state, preserveExistingMaps: true);

        Assert.Equal("patched-1", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("base-2", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\traynor01.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\BaseMod.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\PatchMod.SC2Mod")));
        Assert.Contains("BaseMod.SC2Mod", state[CampaignType.WoL].InstalledMods);
        Assert.Contains("PatchMod.SC2Mod", state[CampaignType.WoL].InstalledMods);
    }

    [Fact]
    public async Task Installer_PartialCcmPatchPreserveExistingMaps_DoesNotOverwriteMetadataAndPreservesBaseIdentity()
    {
        var libDir = Path.Combine(_tempRoot, "LibPartialCcm");
        Directory.CreateDirectory(libDir);

        CreateZipIn(libDir, "BaseCcmWoL.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=BaseCcmCamp\nauthor=BaseAuthor\nversion=1.0\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "base-1",
            ["traynor01.SC2Map"] = "base-2",
            ["Mods/BaseMod.SC2Mod"] = "base-mod"
        });

        CreateZipIn(libDir, "PatchCcmWoL.zip", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=PatchCcm\nauthor=PatchAuthor\nversion=0.1\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "patched-1",
            ["Mods/PatchMod.SC2Mod"] = "patch-mod"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var basePkg = pkgs.Single(p => p.Title == "BaseCcmCamp");
        var patchPkg = pkgs.Single(p => p.Title == "PatchCcm");

        Assert.True(patchPkg.IsPartialCampaignWarning);

        var sc2Dir = CreateMockSc2Root("StarCraft II_PartialCcm");
        var installer = new CampaignInstaller(_sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>();
        state[CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Dir, state);
        state[CampaignType.WoL] = await installer.InstallAsync(patchPkg, sc2Dir, state, preserveExistingMaps: true);

        var slotMetadata = await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\metadata.txt"));
        Assert.Contains("title=BaseCcmCamp", slotMetadata);
        Assert.DoesNotContain("title=PatchCcm", slotMetadata);
        Assert.Equal("patched-1", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("base-2", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\traynor01.SC2Map")));

        var detected = CampaignInstaller.DetectActiveCampaigns(sc2Dir, state);
        var wol = detected[CampaignType.WoL];
        Assert.Equal("BaseCcmCamp", wol.Title);
        Assert.Equal("BaseAuthor", wol.Author);
        Assert.Equal("1.0", wol.Version);
        Assert.Contains("PatchCcm", wol.AppliedPatches);
        Assert.Contains("BaseMod.SC2Mod", wol.InstalledMods);
        Assert.Contains("PatchMod.SC2Mod", wol.InstalledMods);
    }

    [Fact]
    public async Task Installer_UnpackedSc2MapWithInternalModsSubfolder_MapsInsideMapDirectoryInsteadOfBeingDropped()
    {
        var libDir = Path.Combine(_tempRoot, "LibMapInternalMods");
        var pkgDir = Path.Combine(libDir, "UnpackedMapModsPack");
        var mapDir = Path.Combine(pkgDir, "Maps", "campaign", "thanson01.SC2Map");
        Directory.CreateDirectory(Path.Combine(mapDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(mapDir, "MapInfo"), "map-info");
        await File.WriteAllTextAsync(Path.Combine(mapDir, "Mods", "LocalMapData.xml"), "internal-mod-xml");

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(CampaignType.WoL, pkg.Campaign);

        var sc2Dir = CreateMockSc2Root("StarCraft II_MapInternalMods");
        var installer = new CampaignInstaller(_sevenZip);
        await installer.InstallAsync(pkg, sc2Dir);

        var deployedInternalMod = Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map\Mods\LocalMapData.xml");
        Assert.True(File.Exists(deployedInternalMod));
        Assert.Equal("internal-mod-xml", await File.ReadAllTextAsync(deployedInternalMod));
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\LocalMapData.xml")));
    }

    [Fact]
    public async Task ScannerAndInstaller_ExtraModPatchLifecycle()
    {
        var libDir = Path.Combine(_tempRoot, "LibMods");
        Directory.CreateDirectory(libDir);

        var standaloneMod = Path.Combine(libDir, "SkinPatch.SC2Mod");
        await File.WriteAllTextAsync(standaloneMod, "skin-data");

        var folderMod = Path.Combine(libDir, "VoicePatch.SC2Mod");
        Directory.CreateDirectory(folderMod);
        await File.WriteAllTextAsync(Path.Combine(folderMod, "Base.SC2Data"), "voice-data");

        CreateZipIn(libDir, "BalancePatch.zip", new Dictionary<string, string>
        {
            ["Mods/Balance.SC2Mod"] = "balance-data"
        });

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var packages = await scanner.ScanAsync([libDir]);
        Assert.Equal(3, packages.Count);
        Assert.All(packages, p => Assert.True(p.IsModPatch));
        Assert.All(packages, p => Assert.Equal("Mod补丁", p.FormatBadge));

        var sc2Dir = CreateMockSc2Root("StarCraft II_ExtraMod");
        var installer = new CampaignInstaller(_sevenZip);
        var skinPkg = packages.Single(p => p.SourcePath == standaloneMod);
        var voicePkg = packages.Single(p => p.SourcePath == folderMod);
        var skinInfo = await installer.InstallExtraModAsync(skinPkg, sc2Dir);
        var voiceInfo = await installer.InstallExtraModAsync(voicePkg, sc2Dir);

        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\SkinPatch.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\VoicePatch.SC2Mod\Base.SC2Data")));

        int archived = CampaignInstaller.ArchiveUnusedMods(
            sc2Dir,
            new Dictionary<CampaignType, ActiveCampaignInfo>(),
            protectedMods: skinInfo.InstalledMods.Concat(voiceInfo.InstalledMods));
        Assert.Equal(0, archived);

        await installer.UninstallExtraModAsync(skinInfo, sc2Dir, remainingExtraMods: [voiceInfo]);
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\SkinPatch.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\VoicePatch.SC2Mod\Base.SC2Data")));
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

        var scanner = new PackageScanner(sevenZipService: _sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        Assert.Equal(2, pkgs.Count);

        var wolpePkg = pkgs.Single(p => p.SourcePath == wolpeZip);
        Assert.Equal(PackageKind.LauncherCampaign, wolpePkg.Kind);
        Assert.Equal(CampaignType.WoL, wolpePkg.Campaign);
        Assert.Equal("wingsoflibertyprotossedition/LauncherWOLPE.SC2Map", wolpePkg.LauncherMapRelativePath);

        var pcoPkg = pkgs.Single(p => p.SourcePath == pcoZip);
        Assert.Equal(CampaignType.NCO, pcoPkg.Campaign);

        var sc2Dir = CreateMockSc2Root("StarCraft II_Launcher");
        CampaignInstaller.EnsureGameDirectories(sc2Dir);
        var existingWol = Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map");
        await File.WriteAllTextAsync(existingWol, "existing-wol");

        var installer = new CampaignInstaller(_sevenZip);
        var wolpeActive = await installer.InstallLauncherCampaignAsync(wolpePkg, sc2Dir);
        var pcoActive = await installer.InstallLauncherCampaignAsync(pcoPkg, sc2Dir);

        Assert.True(File.Exists(existingWol));
        Assert.False(File.Exists(Path.Combine(sc2Dir, "必读.txt")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Shared.SC2Mod")));

        await installer.UninstallLauncherCampaignAsync(wolpeActive, sc2Dir, remainingLauncherCampaigns: [pcoActive]);
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\wingsoflibertyprotossedition")));
        Assert.True(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Shared.SC2Mod")));

        await installer.UninstallLauncherCampaignAsync(pcoActive, sc2Dir, remainingLauncherCampaigns: []);
        Assert.False(Directory.Exists(Path.Combine(sc2Dir, @"Maps\protosscovertops")));
        Assert.False(File.Exists(Path.Combine(sc2Dir, @"Mods\[Mod] Shared.SC2Mod")));
        Assert.True(File.Exists(existingWol));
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
