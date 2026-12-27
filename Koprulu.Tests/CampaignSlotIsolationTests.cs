using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class CampaignSlotIsolationTests : IDisposable
{
    private readonly string _tempRoot;

    public CampaignSlotIsolationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluSlotTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public async Task InstallAsync_IsolatesNonCcmCrossSlotPathsAndOverrideReclassification()
    {
        var sc2Root = CreateMockSc2Root("CrossSlot");
        var existingWolMap = Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map");
        await File.WriteAllTextAsync(existingWolMap, "existing-wol");
        var existingVoidMap = Path.Combine(sc2Root, @"Maps\Campaign\void\paiur01.SC2Map");
        await File.WriteAllTextAsync(existingVoidMap, "existing-void");

        // Multi-slot non-CCM folder classified/overridden as HotS
        var multiDir = Path.Combine(_tempRoot, "MultiNonCcm");
        Directory.CreateDirectory(Path.Combine(multiDir, "Maps", "campaign", "swarm"));
        Directory.CreateDirectory(Path.Combine(multiDir, "Maps", "campaign", "void"));
        await File.WriteAllTextAsync(Path.Combine(multiDir, @"Maps\campaign\thanson01.SC2Map"), "loose-in-campaign");
        await File.WriteAllTextAsync(Path.Combine(multiDir, @"Maps\campaign\swarm\zchar01.SC2Map"), "new-hots");
        await File.WriteAllTextAsync(Path.Combine(multiDir, @"Maps\campaign\void\paiur01.SC2Map"), "evil-overwrite-void");

        var pkg = new CampaignPackage
        {
            Id = multiDir,
            Title = "MultiNonCcm",
            Campaign = CampaignType.HotS,
            Format = PackageFormat.Standard,
            Kind = PackageKind.Campaign,
            SourcePath = multiDir,
            IsDirectory = true
        };

        var installer = new CampaignInstaller();
        await installer.InstallAsync(pkg, sc2Root);

        Assert.Equal("existing-wol", await File.ReadAllTextAsync(existingWolMap));
        Assert.Equal("existing-void", await File.ReadAllTextAsync(existingVoidMap));
        Assert.Equal("new-hots", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\swarm\zchar01.SC2Map")));
        Assert.Equal("loose-in-campaign", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\swarm\thanson01.SC2Map")));
    }

    [Fact]
    public async Task InstallAsync_BlocksCcmWolPackageFromWritingIntoProtectedCampaignSubdirs()
    {
        var sc2Root = CreateMockSc2Root("CcmWolGuard");
        var existingSwarm = Path.Combine(sc2Root, @"Maps\Campaign\swarm\zchar01.SC2Map");
        var existingVoid = Path.Combine(sc2Root, @"Maps\Campaign\void\paiur01.SC2Map");
        var existingPrologue = Path.Combine(sc2Root, @"Maps\Campaign\voidprologue\pprologue01.SC2Map");
        var existingNova = Path.Combine(sc2Root, @"Maps\Campaign\nova\nova01.SC2Map");
        await File.WriteAllTextAsync(existingSwarm, "keep-swarm");
        await File.WriteAllTextAsync(existingVoid, "keep-void");
        await File.WriteAllTextAsync(existingPrologue, "keep-prologue");
        await File.WriteAllTextAsync(existingNova, "keep-nova");

        var ccmWol = Path.Combine(_tempRoot, "EvilCcmWol");
        Directory.CreateDirectory(Path.Combine(ccmWol, "swarm"));
        Directory.CreateDirectory(Path.Combine(ccmWol, "void"));
        Directory.CreateDirectory(Path.Combine(ccmWol, "lotvprologue"));
        Directory.CreateDirectory(Path.Combine(ccmWol, "nova"));
        await File.WriteAllTextAsync(Path.Combine(ccmWol, "metadata.txt"), "title=WolEvil\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(ccmWol, "thanson01.SC2Map"), "valid-wol");
        await File.WriteAllTextAsync(Path.Combine(ccmWol, @"swarm\zchar01.SC2Map"), "hijack-swarm");
        await File.WriteAllTextAsync(Path.Combine(ccmWol, @"void\paiur01.SC2Map"), "hijack-void");
        await File.WriteAllTextAsync(Path.Combine(ccmWol, @"lotvprologue\pprologue01.SC2Map"), "hijack-prologue");
        await File.WriteAllTextAsync(Path.Combine(ccmWol, @"nova\nova01.SC2Map"), "hijack-nova");

        var pkg = new CampaignPackage
        {
            Id = ccmWol,
            Title = "WolEvil",
            Campaign = CampaignType.WoL,
            Format = PackageFormat.Ccm,
            Kind = PackageKind.Campaign,
            SourcePath = ccmWol,
            IsDirectory = true
        };

        var installer = new CampaignInstaller();
        await installer.InstallAsync(pkg, sc2Root);

        Assert.Equal("valid-wol", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("keep-swarm", await File.ReadAllTextAsync(existingSwarm));
        Assert.Equal("keep-void", await File.ReadAllTextAsync(existingVoid));
        Assert.Equal("keep-prologue", await File.ReadAllTextAsync(existingPrologue));
        Assert.Equal("keep-nova", await File.ReadAllTextAsync(existingNova));
    }

    [Fact]
    public async Task InstallAsync_LotvWithoutPrologueClearsOldPrologue_AndCleansDirEvolutionAndPrologueMaps()
    {
        var sc2Root = CreateMockSc2Root("PrologueAndEvoCleanup");

        // Seed directory-style maps in voidprologue and evolution
        var oldPrologueDirMap = Path.Combine(sc2Root, @"Maps\Campaign\voidprologue\pprologue01.SC2Map");
        Directory.CreateDirectory(oldPrologueDirMap);
        await File.WriteAllTextAsync(Path.Combine(oldPrologueDirMap, "DocumentHeader"), "old-prologue");

        var oldEvoDirMap = Path.Combine(sc2Root, @"Maps\Campaign\swarm\evolution\zevolution01.SC2Map");
        Directory.CreateDirectory(oldEvoDirMap);
        await File.WriteAllTextAsync(Path.Combine(oldEvoDirMap, "DocumentHeader"), "old-evo");

        var newLotvNoPrologue = Path.Combine(_tempRoot, "LotvNoPrologue");
        Directory.CreateDirectory(newLotvNoPrologue);
        await File.WriteAllTextAsync(Path.Combine(newLotvNoPrologue, "metadata.txt"), "title=NewLotV\ncampaign=LotV\n");
        await File.WriteAllTextAsync(Path.Combine(newLotvNoPrologue, "paiur01.SC2Map"), "new-void");

        var newHots = Path.Combine(_tempRoot, "NewHotS");
        Directory.CreateDirectory(newHots);
        await File.WriteAllTextAsync(Path.Combine(newHots, "metadata.txt"), "title=NewHotS\ncampaign=HotS\n");
        await File.WriteAllTextAsync(Path.Combine(newHots, "zchar01.SC2Map"), "new-swarm");

        var installer = new CampaignInstaller();
        await installer.InstallAsync(new CampaignPackage
        {
            Id = newLotvNoPrologue,
            Title = "NewLotV",
            Campaign = CampaignType.LotV,
            Format = PackageFormat.Ccm,
            Kind = PackageKind.Campaign,
            HasLotvPrologue = false,
            SourcePath = newLotvNoPrologue,
            IsDirectory = true
        }, sc2Root);

        await installer.InstallAsync(new CampaignPackage
        {
            Id = newHots,
            Title = "NewHotS",
            Campaign = CampaignType.HotS,
            Format = PackageFormat.Ccm,
            Kind = PackageKind.Campaign,
            SourcePath = newHots,
            IsDirectory = true
        }, sc2Root);

        Assert.False(Directory.Exists(oldPrologueDirMap));
        Assert.False(Directory.Exists(oldEvoDirMap));
    }

    [Fact]
    public async Task InstallAsync_PartialPatch_ResolvesFileVsDirectoryMapConflict_AndPreservesBaseIdentity()
    {
        var sc2Root = CreateMockSc2Root("PatchConflict");

        var baseDir = Path.Combine(_tempRoot, "BaseCamp");
        Directory.CreateDirectory(baseDir);
        await File.WriteAllTextAsync(Path.Combine(baseDir, "metadata.txt"), "title=BaseCamp\nauthor=BaseAuthor\nversion=1.0\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(baseDir, "thanson01.SC2Map"), "file-map");
        var dirMap = Path.Combine(baseDir, "thanson02.SC2Map");
        Directory.CreateDirectory(dirMap);
        await File.WriteAllTextAsync(Path.Combine(dirMap, "DocumentHeader"), "dir-map");

        var patchDir = Path.Combine(_tempRoot, "PatchCamp");
        Directory.CreateDirectory(patchDir);
        await File.WriteAllTextAsync(Path.Combine(patchDir, "metadata.txt"), "title=Hotfix1\nauthor=PatchAuthor\nversion=1.1\ncampaign=WoL\n");
        // Flip: thanson01 becomes directory map, thanson02 becomes file map!
        var patchDirMap = Path.Combine(patchDir, "thanson01.SC2Map");
        Directory.CreateDirectory(patchDirMap);
        await File.WriteAllTextAsync(Path.Combine(patchDirMap, "DocumentHeader"), "patched-dir-map");
        await File.WriteAllTextAsync(Path.Combine(patchDir, "thanson02.SC2Map"), "patched-file-map");

        var installer = new CampaignInstaller();
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(new CampaignPackage
            {
                Id = baseDir,
                Title = "BaseCamp",
                Author = "BaseAuthor",
                Version = "1.0",
                Campaign = CampaignType.WoL,
                Format = PackageFormat.Ccm,
                SourcePath = baseDir,
                IsDirectory = true
            }, sc2Root)
        };

        var updated = await installer.InstallAsync(new CampaignPackage
        {
            Id = patchDir,
            Title = "Hotfix1",
            Author = "PatchAuthor",
            Version = "1.1",
            Campaign = CampaignType.WoL,
            Format = PackageFormat.Ccm,
            SourcePath = patchDir,
            IsDirectory = true
        }, sc2Root, state, preserveExistingMaps: true);

        Assert.True(Directory.Exists(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map\DocumentHeader")));
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Maps\Campaign\thanson02.SC2Map")));
        Assert.Equal("BaseCamp", updated.Title);
        Assert.Equal("BaseAuthor", updated.Author);
        Assert.Equal(baseDir, updated.SourcePath);
        Assert.Equal(["Hotfix1"], updated.AppliedPatches);
    }

    private string CreateMockSc2Root(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign", "swarm", "evolution"));
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign", "void"));
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign", "voidprologue"));
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign", "nova"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        return root;
    }
}
