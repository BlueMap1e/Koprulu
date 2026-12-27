using System.Diagnostics;
using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class RollbackAndModSafetyTests : IDisposable
{
    private readonly string _tempRoot;

    public RollbackAndModSafetyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluRollbackTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public async Task InstallAsync_PreservesExistingCampaign_WhenPasswordIsWrongOrArchiveCorrupt()
    {
        var sc2Root = CreateMockSc2Root("MockSc2ArchiveFail");
        var libDir = Path.Combine(_tempRoot, "LibArchiveFail");
        Directory.CreateDirectory(libDir);

        var baseZip = CreateZip(Path.Combine(libDir, "BaseWoL.zip"), new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=Base WoL\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "original-wol-map",
            ["Mods/BaseMod.SC2Mod"] = "original-wol-mod"
        });

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsArchiveFail"));
        var installer = new CampaignInstaller(sevenZip);
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var basePkg = Assert.Single(await scanner.ScanAsync([libDir]));
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Root)
        };

        // 1. Wrong password on encrypted archive
        var secretZip = CreateEncryptedArchive("SecretWoL.7z", "CorrectPass99", new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=Secret WoL\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "new-secret-map"
        });
        var secretPkg = new CampaignPackage
        {
            Id = secretZip,
            Title = "Secret WoL",
            Campaign = CampaignType.WoL,
            Format = PackageFormat.Ccm,
            Kind = PackageKind.Campaign,
            SourcePath = secretZip,
            IsDirectory = false,
            IsEncrypted = true
        };

        await Assert.ThrowsAsync<ArchivePasswordException>(() =>
            installer.InstallAsync(secretPkg, sc2Root, state, archivePassword: "WrongPassword"));

        var mapPath = Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map");
        var modPath = Path.Combine(sc2Root, @"Mods\BaseMod.SC2Mod");
        Assert.Equal("original-wol-map", await File.ReadAllTextAsync(mapPath));
        Assert.Equal("original-wol-mod", await File.ReadAllTextAsync(modPath));
        Assert.Empty(Directory.EnumerateDirectories(sc2Root, ".koprulu_*"));

        // 2. Corrupted archive
        var corruptZip = Path.Combine(libDir, "CorruptWoL.zip");
        await File.WriteAllBytesAsync(corruptZip, "not-a-valid-zip-archive"u8.ToArray());
        var corruptPkg = new CampaignPackage
        {
            Id = corruptZip,
            Title = "Corrupt WoL",
            Campaign = CampaignType.WoL,
            Format = PackageFormat.Standard,
            Kind = PackageKind.Campaign,
            SourcePath = corruptZip,
            IsDirectory = false
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            installer.InstallAsync(corruptPkg, sc2Root, state));

        Assert.Equal("original-wol-map", await File.ReadAllTextAsync(mapPath));
        Assert.Equal("original-wol-mod", await File.ReadAllTextAsync(modPath));
        Assert.Empty(Directory.EnumerateDirectories(sc2Root, ".koprulu_*"));
    }

    [Fact]
    public async Task InstallAsync_RollsBackExistingCampaign_WhenCancelledMidDeployment()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Rollback");
        var baseDir = Path.Combine(_tempRoot, "BaseDirPkg");
        Directory.CreateDirectory(baseDir);
        await File.WriteAllTextAsync(Path.Combine(baseDir, "metadata.txt"), "title=Base\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(baseDir, "thanson01.SC2Map"), "old-map-1");
        Directory.CreateDirectory(Path.Combine(baseDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(baseDir, @"Mods\OldMod.SC2Mod"), "old-mod");

        var newDir = Path.Combine(_tempRoot, "NewDirPkg");
        Directory.CreateDirectory(newDir);
        await File.WriteAllTextAsync(Path.Combine(newDir, "metadata.txt"), "title=New\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(newDir, "thanson01.SC2Map"), "new-map-1");
        await File.WriteAllTextAsync(Path.Combine(newDir, "thanson02.SC2Map"), "new-map-2");
        Directory.CreateDirectory(Path.Combine(newDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(newDir, @"Mods\NewMod.SC2Mod"), "new-mod");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsRollback"));
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkgs = await scanner.ScanAsync([_tempRoot]);
        var basePkg = pkgs.Single(p => p.Title == "Base");
        var newPkg = pkgs.Single(p => p.Title == "New");

        var installer = new CampaignInstaller(sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Root)
        };

        using var cts = new CancellationTokenSource();
        var progress = new SynchronousTestProgress<InstallProgress>(p =>
        {
            if (p.Message.StartsWith("正在部署:", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.InstallAsync(newPkg, sc2Root, state, progress, cts.Token));

        Assert.Equal("old-map-1", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Maps\Campaign\thanson02.SC2Map")));
        Assert.Equal("old-mod", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Mods\OldMod.SC2Mod")));
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Mods\NewMod.SC2Mod")));
        Assert.Empty(Directory.EnumerateDirectories(sc2Root, ".koprulu_*"));
    }

    [Fact]
    public async Task PackageImporter_RollsBackOverwrittenAndNewFiles_WhenCancelledMidway()
    {
        var srcDir = Path.Combine(_tempRoot, "DropSrc");
        var srcPkg = Path.Combine(srcDir, "MyPack");
        Directory.CreateDirectory(srcPkg);
        await File.WriteAllTextAsync(Path.Combine(srcPkg, "metadata.txt"), "title=MyPack\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(srcPkg, "a.SC2Map"), new string('A', 64 * 1024));
        await File.WriteAllTextAsync(Path.Combine(srcPkg, "b.SC2Map"), new string('B', 64 * 1024));

        var targetLib = Path.Combine(_tempRoot, "TargetLib");
        var existingPkg = Path.Combine(targetLib, "MyPack");
        Directory.CreateDirectory(existingPkg);
        await File.WriteAllTextAsync(Path.Combine(existingPkg, "a.SC2Map"), "old-a-content");

        using var cts = new CancellationTokenSource();
        int reports = 0;
        var progress = new SynchronousTestProgress<InstallProgress>(_ =>
        {
            reports++;
            if (reports >= 2)
                cts.Cancel();
        });

        var importer = new PackageImporter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            importer.ImportAsync([], [srcPkg], targetLib, progress, cts.Token));

        Assert.Equal("old-a-content", await File.ReadAllTextAsync(Path.Combine(existingPkg, "a.SC2Map")));
        Assert.False(File.Exists(Path.Combine(existingPkg, "b.SC2Map")));
        Assert.Empty(Directory.EnumerateDirectories(targetLib, ".koprulu_import_backup_*"));
        Assert.Empty(Directory.EnumerateFiles(targetLib, "*.koprulu_import.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CampaignInstaller_DoesNotTrackOrDeleteSharedModFolder_WhenNonModHelperFilePresent()
    {
        var sc2Root = CreateMockSc2Root("MockSc2SharedMod");
        var libDir = Path.Combine(_tempRoot, "LibSharedMod");
        Directory.CreateDirectory(libDir);

        CreateZip(Path.Combine(libDir, "CampA(CCM).zip"), new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=CampA\ncampaign=WoL\n",
            ["thanson01.SC2Map"] = "map-a",
            ["Mods/CM/readme.txt"] = "helper-doc-should-not-own-CM-dir",
            ["Mods/CM/ModA.SC2Mod"] = "mod-a"
        });

        CreateZip(Path.Combine(libDir, "CampB(CCM).zip"), new Dictionary<string, string>
        {
            ["metadata.txt"] = "title=CampB\ncampaign=HotS\n",
            ["zchar01.SC2Map"] = "map-b",
            ["Mods/CM/OtherMod.SC2Mod"] = "mod-b"
        });

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsSharedMod"));
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var campA = pkgs.Single(p => p.Title == "CampA");
        var campB = pkgs.Single(p => p.Title == "CampB");

        var installer = new CampaignInstaller(sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(campA, sc2Root),
            [CampaignType.HotS] = await installer.InstallAsync(campB, sc2Root)
        };

        Assert.Equal([@"CM\ModA.SC2Mod"], state[CampaignType.WoL].InstalledMods);
        Assert.False(File.Exists(Path.Combine(sc2Root, @"Mods\CM\readme.txt")));
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Mods\CM\ModA.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Mods\CM\OtherMod.SC2Mod")));

        // Restore WoL: only ModA.SC2Mod is removed; Mods\CM\OtherMod.SC2Mod used by HotS MUST remain intact
        await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Root, state);

        Assert.False(File.Exists(Path.Combine(sc2Root, @"Mods\CM\ModA.SC2Mod")));
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Mods\CM\OtherMod.SC2Mod")));
        Assert.Equal("mod-b", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Mods\CM\OtherMod.SC2Mod")));
    }

    [Fact]
    public async Task InstallExtraModAsync_EmptySc2ModDirectory_ThrowsWithoutWipingExistingModOrRecordingZeroEntryManifest()
    {
        var sc2Root = CreateMockSc2Root("MockSc2EmptyMod");
        var existingModPath = Path.Combine(sc2Root, @"Mods\TargetPatch.SC2Mod");
        await File.WriteAllTextAsync(existingModPath, "existing-installed-mod");

        var configDir = Path.Combine(_tempRoot, "EmptyModConfig");
        var settingsService = new SettingsService(configDir);
        var manifestStore = settingsService.ManifestStore;
        var installer = new CampaignInstaller(new SevenZipClient(Path.Combine(_tempRoot, "ToolsEmptyMod")), manifestStore);

        var emptyModDir = Path.Combine(_tempRoot, "LibEmptyMod", "TargetPatch.SC2Mod");
        Directory.CreateDirectory(emptyModDir);

        var emptyPkg = new CampaignPackage
        {
            Id = emptyModDir,
            Title = "TargetPatch",
            Kind = PackageKind.ModPatch,
            SourcePath = emptyModDir,
            IsDirectory = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallExtraModAsync(emptyPkg, sc2Root));

        Assert.True(File.Exists(existingModPath));
        Assert.Equal("existing-installed-mod", await File.ReadAllTextAsync(existingModPath));
        Assert.Null(manifestStore.GetOwner(InstalledManifestOwnerIds.ForExtraMod(emptyPkg.Id)));
    }

    private string CreateMockSc2Root(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "Maps"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        Directory.CreateDirectory(Path.Combine(root, "Support64"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        return root;
    }

    private static string CreateZip(string path, Dictionary<string, string> entries)
    {
        using var stream = new FileStream(path, FileMode.Create);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (key, value) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(key).Open());
            writer.Write(value);
        }
        return path;
    }

    private string CreateEncryptedArchive(string fileName, string password, Dictionary<string, string> entries)
    {
        var srcDir = Path.Combine(_tempRoot, "EncSrc_" + Guid.NewGuid().ToString("N")[..6]);
        foreach (var (rel, content) in entries)
        {
            var full = Path.Combine(srcDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        var archivePath = Path.Combine(_tempRoot, fileName);
        var client = new SevenZipClient(Path.Combine(_tempRoot, "tools"));
        var sevenZip = client.EnsureToolExtracted();
        var psi = new ProcessStartInfo
        {
            FileName = sevenZip,
            WorkingDirectory = srcDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("a");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add($"-p{password}");
        psi.ArgumentList.Add("-mhe=on");
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add("*");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start 7z.exe");
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"7z a failed: {proc.StandardError.ReadToEnd()}");

        return archivePath;
    }

    private sealed class SynchronousTestProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
