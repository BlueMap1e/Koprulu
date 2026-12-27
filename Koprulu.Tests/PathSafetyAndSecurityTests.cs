using System.Diagnostics;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class PathSafetyAndSecurityTests : IDisposable
{
    private readonly string _tempRoot;

    public PathSafetyAndSecurityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluSecurityTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public void PathSafety_RejectsTraversalAbsoluteAndUncPaths()
    {
        var root = Path.Combine(_tempRoot, "Root");
        Directory.CreateDirectory(root);

        Assert.Throws<InvalidOperationException>(() => PathSafety.CombineUnderRoot(root, @"..\evil.txt"));
        Assert.Throws<InvalidOperationException>(() => PathSafety.CombineUnderRoot(root, @"sub\..\..\evil.txt"));
        Assert.Throws<InvalidOperationException>(() => PathSafety.CombineUnderRoot(root, @"C:\Windows\System32\evil.txt"));
        Assert.Throws<InvalidOperationException>(() => PathSafety.CombineUnderRoot(root, @"\\server\share\evil.txt"));
        Assert.Throws<InvalidOperationException>(() => PathSafety.CombineUnderRoot(root, @"/Maps/evil.txt"));
        Assert.Throws<InvalidOperationException>(() => PathSafety.EnsureUnderRoot(root, root, allowEqual: false));

        var valid = PathSafety.CombineUnderRoot(root, @"Campaign/void/paiur01.SC2Map");
        Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, valid, StringComparison.OrdinalIgnoreCase);

        var same = PathSafety.EnsureUnderRoot(root, root, allowEqual: true);
        Assert.Equal(Path.GetFullPath(root), same);
    }

    [Fact]
    public void SevenZipClient_RejectsListfileAndWildcardArguments()
    {
        var dummyArchive = Path.Combine(_tempRoot, "dummy.zip");
        File.WriteAllText(dummyArchive, "not-invoked");
        var client = new SevenZipClient(Path.Combine(_tempRoot, "tools"));

        Assert.Throws<InvalidOperationException>(() => client.ReadEntryBytes(dummyArchive, "@listfile.txt"));
        Assert.Throws<InvalidOperationException>(() => client.ReadEntryBytes(dummyArchive, "@sub/metadata.txt"));
        Assert.Throws<InvalidOperationException>(() => client.ReadEntryBytes(dummyArchive, "*.txt"));
        Assert.Throws<InvalidOperationException>(() => client.ReadEntryBytes(dummyArchive, "meta?.txt"));
    }

    [Fact]
    public void StarCraftLocator_LaunchMap_RejectsTraversalOutsideMaps()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Launch");
        var outsideFile = Path.Combine(_tempRoot, "outside.SC2Map");
        File.WriteAllText(outsideFile, "outside");

        // Relative path escaping Maps\ into _tempRoot
        Assert.False(StarCraftLocator.LaunchMap(sc2Root, @"..\..\outside.SC2Map"));
        // Absolute path attempt
        Assert.False(StarCraftLocator.LaunchMap(sc2Root, outsideFile));
    }

    [Fact]
    public async Task CampaignInstaller_Uninstall_RejectsTraversalPathsAndPreservesExternalFiles()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Uninstall");
        var externalSecret = Path.Combine(_tempRoot, "secret.txt");
        var externalMod = Path.Combine(_tempRoot, "outside.SC2Mod");
        await File.WriteAllTextAsync(externalSecret, "do-not-delete");
        await File.WriteAllTextAsync(externalMod, "do-not-delete");

        var installer = new CampaignInstaller();

        var evilLauncher = new ActiveLauncherCampaignInfo
        {
            Id = "evil-launcher",
            Title = "Evil",
            MapsSubdir = @"..\..",
            InstalledMaps = [@"..\..\secret.txt"],
            InstalledMods = [@"..\..\outside.SC2Mod"]
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            installer.UninstallLauncherCampaignAsync(evilLauncher, sc2Root));

        var evilMod = new ActiveExtraModInfo
        {
            Id = "evil-mod",
            Title = "EvilMod",
            InstalledMods = [@"..\..\outside.SC2Mod"]
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            installer.UninstallExtraModAsync(evilMod, sc2Root));

        Assert.True(File.Exists(externalSecret));
        Assert.True(File.Exists(externalMod));
    }

    [Fact]
    public async Task ScannerAndImporter_SkipCircularJunctionsWithoutStackOverflow()
    {
        var libRoot = Path.Combine(_tempRoot, "LibWithJunction");
        var subFolder = Path.Combine(libRoot, "Nested");
        Directory.CreateDirectory(subFolder);

        var validDirPkg = Path.Combine(libRoot, "ValidCamp");
        Directory.CreateDirectory(validDirPkg);
        await File.WriteAllTextAsync(Path.Combine(validDirPkg, "metadata.txt"), "title=Valid\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(validDirPkg, "thanson01.SC2Map"), "map");

        var junctionPath = Path.Combine(subFolder, "LoopToRoot");
        CreateJunction(junctionPath, libRoot);

        var scanner = new PackageScanner();
        var packages = await scanner.ScanAsync([libRoot]);
        Assert.Single(packages);
        Assert.Equal("Valid", packages[0].Title);

        var (files, dirs) = PackageImporter.CollectImportableItemsFromDirectory(libRoot);
        Assert.Empty(files);
        Assert.Single(dirs);
        Assert.Equal(Path.GetFullPath(validDirPkg), dirs[0]);
    }

    [Fact]
    public async Task PathSafety_DetectsReparsePointsAndDeletesWithoutFollowingTarget()
    {
        var protectedTarget = Path.Combine(_tempRoot, "ProtectedTarget");
        Directory.CreateDirectory(protectedTarget);
        var protectedFile = Path.Combine(protectedTarget, "keep.txt");
        await File.WriteAllTextAsync(protectedFile, "must-survive");

        var stageDir = Path.Combine(_tempRoot, "StageWithJunction");
        Directory.CreateDirectory(stageDir);
        var junctionInsideStage = Path.Combine(stageDir, "evil_link");
        CreateJunction(junctionInsideStage, protectedTarget);

        Assert.Throws<InvalidOperationException>(() =>
            PathSafety.EnsureDirectoryTreeHasNoReparsePoints(stageDir));

        PathSafety.DeleteDirectoryNoFollow(stageDir);

        Assert.False(Directory.Exists(stageDir));
        Assert.True(File.Exists(protectedFile));
        Assert.Equal("must-survive", await File.ReadAllTextAsync(protectedFile));
    }

    private string CreateMockSc2Root(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "Maps"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        Directory.CreateDirectory(Path.Combine(root, "Support64"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        File.WriteAllText(Path.Combine(root, @"Support64\SC2Switcher_x64.exe"), "mock");
        return root;
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetPath);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch cmd.exe for mklink /J.");
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            var err = proc.StandardError.ReadToEnd();
            throw new InvalidOperationException($"mklink /J failed: {err}");
        }
    }
}
