using System.Diagnostics;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class EncryptedArchiveTests : IDisposable
{
    private readonly string _tempRoot;

    public EncryptedArchiveTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluEncTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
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
    public async Task ScannerAndInstaller_DetectEncryptedArchiveAndGuessFilenamePassword()
    {
        var libDir = Path.Combine(_tempRoot, "LibEncrypted");
        var srcDir = Path.Combine(_tempRoot, "SrcEncrypted");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(Path.Combine(srcDir, "Maps", "campaign"));
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Maps", "campaign", "thanson01.SC2Map"), "secret-map");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsHint"));
        var zipWithHint = Path.Combine(libDir, "加密测试_解压密码123.zip");
        CreateArchiveWith7z(sevenZip, srcDir, zipWithHint, "123", headerEncrypted: false);

        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.True(pkg.IsEncrypted);
        Assert.Equal("123", pkg.SuggestedPassword);

        var sc2Dir = CreateMockSc2Root("MockSc2Hint");
        var installer = new CampaignInstaller(sevenZip);
        await Assert.ThrowsAsync<ArchivePasswordException>(() =>
            installer.InstallAsync(pkg, sc2Dir, null, archivePassword: "wrong"));

        var active = await installer.InstallAsync(pkg, sc2Dir, null, archivePassword: pkg.SuggestedPassword);
        Assert.Equal("secret-map", await File.ReadAllTextAsync(Path.Combine(sc2Dir, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal(CampaignType.WoL, active.Campaign);
    }

    [Fact]
    public async Task ScanCache_NeverPersistsSuggestedPassword_AndWrongPasswordOutputMatchesNewPatterns()
    {
        Assert.True(SevenZipClient.IsWrongPasswordOutput("ERROR: Data Error in encrypted file : metadata.txt"));
        Assert.True(SevenZipClient.IsWrongPasswordOutput("ERROR: CRC Failed in encrypted file : map.SC2Map"));
        Assert.True(SevenZipClient.IsWrongPasswordOutput("Headers Error - encrypted archive"));
        Assert.False(SevenZipClient.IsWrongPasswordOutput("Headers Error - unexpected EOF"));

        Assert.Equal("中文密码!", SevenZipClient.GuessPasswordFromFileName(@"D:\Pack_解压密码：中文密码!.7z"));
        Assert.Null(SevenZipClient.GuessPasswordFromFileName(@"D:\CompassOfTheVoid.zip"));

        var libDir = Path.Combine(_tempRoot, "LibCache");
        Directory.CreateDirectory(libDir);
        var srcDir = Path.Combine(_tempRoot, "SrcCache");
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "metadata.txt"), "title=Secret\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "thanson01.SC2Map"), "map");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsCache"));
        var zipPath = Path.Combine(libDir, "Secret_pwd_MySecret42.zip");
        CreateArchiveWith7z(sevenZip, srcDir, zipPath, "MySecret42", headerEncrypted: false);

        var cachePath = Path.Combine(_tempRoot, "scan_cache.json");
        var scanner = new PackageScanner(cachePath, sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.True(pkg.IsEncrypted);
        Assert.Equal("MySecret42", pkg.SuggestedPassword);

        var cacheJson = await File.ReadAllTextAsync(cachePath);
        Assert.DoesNotContain("SuggestedPassword", cacheJson, StringComparison.OrdinalIgnoreCase);
        using (var doc = System.Text.Json.JsonDocument.Parse(cacheJson))
        {
            var entry = doc.RootElement.GetProperty("Entries").GetProperty(zipPath);
            Assert.False(entry.TryGetProperty("SuggestedPassword", out _));
            Assert.False(entry.TryGetProperty("suggestedPassword", out _));
        }

        var scanner2 = new PackageScanner(cachePath, sevenZip);
        var cachedPkg = Assert.Single(await scanner2.ScanAsync([libDir]));
        Assert.Equal("MySecret42", cachedPkg.SuggestedPassword);
    }

    [Fact]
    public async Task ContentEncryptedCcmZip_WithoutPasswordHint_PreservesCcmFormat_AndBackfillsMetadataOnInstall()
    {
        var libDir = Path.Combine(_tempRoot, "LibCcmEnc");
        Directory.CreateDirectory(libDir);
        var srcDir = Path.Combine(_tempRoot, "SrcCcmEnc");
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "metadata.txt"), "title=RealEncryptedCCM\nauthor=RealAuthor\nversion=3.0\ncampaign=HotS\n");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "zchar01.SC2Map"), "hots-secret-map");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsCcm"));
        var zipPath = Path.Combine(libDir, "NoHintArchive.zip");
        CreateArchiveWith7z(sevenZip, srcDir, zipPath, "SecretKey!", headerEncrypted: false);

        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(PackageFormat.Ccm, pkg.Format);
        Assert.True(pkg.IsEncrypted);
        Assert.True(pkg.IsMetadataEncrypted);

        var sc2Root = CreateMockSc2Root("MockSc2CcmEnc");
        var installer = new CampaignInstaller(sevenZip);
        var active = await installer.InstallAsync(pkg, sc2Root, null, archivePassword: "SecretKey!");

        Assert.Equal(CampaignType.HotS, active.Campaign);
        Assert.Equal("RealEncryptedCCM", active.Title);
        Assert.Equal("RealAuthor", active.Author);
        Assert.Equal("3.0", active.Version);
        Assert.Equal("CCM", active.FormatBadge);
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Maps\Campaign\swarm\zchar01.SC2Map")));
    }

    [Fact]
    public async Task HeaderEncryptedModPatch_ClassifiedAsEncryptedPending_DoesNotWipeWolSlotOnInstall()
    {
        var sc2Root = CreateMockSc2Root("MockSc2Mhe");
        var existingWolMap = Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map");
        await File.WriteAllTextAsync(existingWolMap, "existing-wol-must-survive");

        var libDir = Path.Combine(_tempRoot, "LibMhe");
        Directory.CreateDirectory(libDir);
        var srcDir = Path.Combine(_tempRoot, "SrcMhe");
        Directory.CreateDirectory(Path.Combine(srcDir, "Mods"));
        await File.WriteAllTextAsync(Path.Combine(srcDir, @"Mods\HiddenPatch.SC2Mod"), "hidden-mod-data");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsMhe"));
        var archivePath = Path.Combine(libDir, "Mystery_WoL.7z");
        CreateArchiveWith7z(sevenZip, srcDir, archivePath, "Pass77", headerEncrypted: true);

        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal(PackageKind.EncryptedPending, pkg.Kind);
        Assert.True(pkg.IsEncrypted);

        var installer = new CampaignInstaller(sevenZip);
        var result = await installer.InstallEncryptedPendingAsync(pkg, sc2Root, archivePassword: "Pass77");

        Assert.Equal(PackageKind.ModPatch, result.ResolvedPackage.Kind);
        Assert.NotNull(result.ExtraMod);
        Assert.Equal(["HiddenPatch.SC2Mod"], result.ExtraMod.InstalledMods);
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Mods\HiddenPatch.SC2Mod")));
        Assert.Equal("existing-wol-must-survive", await File.ReadAllTextAsync(existingWolMap));
    }

    [Fact]
    public async Task PackageScanner_DoesNotSwallowCategoryDirectoryNamedMapsContainingArchives()
    {
        var libDir = Path.Combine(_tempRoot, "LibCategory");
        var mapsCategoryDir = Path.Combine(libDir, "Category", "Maps");
        Directory.CreateDirectory(mapsCategoryDir);

        var tempSrc = Path.Combine(_tempRoot, "ZipSrc");
        Directory.CreateDirectory(tempSrc);
        await File.WriteAllTextAsync(Path.Combine(tempSrc, "metadata.txt"), "title=InsideMapsCat\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(tempSrc, "thanson01.SC2Map"), "map");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsCat"));
        CreateArchiveWith7z(sevenZip, tempSrc, Path.Combine(mapsCategoryDir, "InsideMapsCat.zip"), password: null, headerEncrypted: false);

        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkgs = await scanner.ScanAsync([libDir]);
        var pkg = Assert.Single(pkgs);
        Assert.False(pkg.IsDirectory);
        Assert.Equal("InsideMapsCat", pkg.Title);
    }

    [Fact]
    public async Task NestedMods_HaveUnifiedKeys_ArchiveRecursivelyWithDisabledConflictCleanup_AndPruneEmptyDirs()
    {
        var sc2Root = CreateMockSc2Root("MockSc2NestedMod");
        var libDir = Path.Combine(_tempRoot, "LibNestedMod");
        Directory.CreateDirectory(libDir);

        var pkgDir = Path.Combine(libDir, "NestedModPack");
        Directory.CreateDirectory(Path.Combine(pkgDir, "Mods", "CM"));
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "metadata.txt"), "title=NestedCamp\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "thanson01.SC2Map"), "wol");
        await File.WriteAllTextAsync(Path.Combine(pkgDir, @"Mods\CM\ModA.SC2Mod"), "mod-a");

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsNested"));
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));
        Assert.Equal([@"CM\ModA.SC2Mod"], pkg.ModDependencies);

        var installer = new CampaignInstaller(sevenZip);
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(pkg, sc2Root)
        };

        var orphanModDir = Path.Combine(sc2Root, @"Mods\LegacySub\OldNested.SC2Mod");
        Directory.CreateDirectory(orphanModDir);
        await File.WriteAllTextAsync(Path.Combine(orphanModDir, "Data.xml"), "old");

        var disabledConflictFile = Path.Combine(sc2Root, @"Mods\.disabled\LegacySub\OldNested.SC2Mod");
        Directory.CreateDirectory(Path.GetDirectoryName(disabledConflictFile)!);
        await File.WriteAllTextAsync(disabledConflictFile, "old-file-conflict");

        int archived = CampaignInstaller.ArchiveUnusedMods(sc2Root, state);
        Assert.Equal(1, archived);
        Assert.True(Directory.Exists(disabledConflictFile));
        Assert.False(Directory.Exists(Path.Combine(sc2Root, @"Mods\LegacySub")));

        await installer.RestoreDefaultAsync(CampaignType.WoL, sc2Root, state);
        Assert.False(Directory.Exists(Path.Combine(sc2Root, @"Mods\CM")));
    }

    [Fact]
    public async Task HResultClassification_OrphanCleanup_AndGameRunningToctouGuardWork()
    {
        var lockEx = new IOException("locked") { HResult = unchecked((int)0x80070020) };
        var fullEx = new IOException("full") { HResult = unchecked((int)0x80070070) };
        var longEx = new IOException("too long") { HResult = unchecked((int)0x800700CE) };
        var otherEx = new IOException("custom disk error") { HResult = unchecked((int)0x80070005) };

        Assert.Contains("占用", CampaignInstaller.ClassifyIoExceptionMessage(lockEx, "写入", "a.SC2Map"));
        Assert.Contains("空间不足", CampaignInstaller.ClassifyIoExceptionMessage(fullEx, "写入", "a.SC2Map"));
        Assert.Contains("路径过长", CampaignInstaller.ClassifyIoExceptionMessage(longEx, "写入", "a.SC2Map"));
        Assert.Contains("custom disk error", CampaignInstaller.ClassifyIoExceptionMessage(otherEx, "写入", "a.SC2Map"));
        Assert.DoesNotContain("星际争霸", CampaignInstaller.ClassifyIoExceptionMessage(otherEx, "写入", "a.SC2Map"));

        var sc2Root = CreateMockSc2Root("MockSc2Orphan");
        var staleDir = Path.Combine(sc2Root, ".koprulu_stage_stale123");
        var freshDir = Path.Combine(sc2Root, ".koprulu_stage_fresh123");
        Directory.CreateDirectory(staleDir);
        Directory.CreateDirectory(freshDir);
        Directory.SetLastWriteTimeUtc(staleDir, DateTime.UtcNow - TimeSpan.FromHours(3));
        Directory.SetLastWriteTimeUtc(freshDir, DateTime.UtcNow);

        int cleaned = CampaignInstaller.CleanupOrphanStagingDirectories(sc2Root, TimeSpan.FromHours(1), tempRootOverride: Path.Combine(_tempRoot, "EmptyTemp"));
        Assert.Equal(1, cleaned);
        Assert.False(Directory.Exists(staleDir));
        Assert.True(Directory.Exists(freshDir));

        var guardedInstaller = new CampaignInstaller(
            new SevenZipClient(Path.Combine(_tempRoot, "ToolsGuard")),
            isGameRunningCheck: () => true);
        var pkg = new CampaignPackage
        {
            Id = "test",
            Title = "Test",
            Campaign = CampaignType.WoL,
            SourcePath = _tempRoot,
            IsDirectory = true
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => guardedInstaller.InstallAsync(pkg, sc2Root));
    }

    [Fact]
    public async Task InstallEncryptedPendingAsync_PreservesOriginalArchiveTitleForLooseMap_AndHonorsPartialPatchDecider()
    {
        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "ToolsEncLooseAndPatch"));
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var installer = new CampaignInstaller(sevenZip);

        // 1. Loose .SC2Map inside header-encrypted archive preserves archive title (not .koprulu_stage_*)
        var looseLib = Path.Combine(_tempRoot, "LibEncLoose");
        var looseSrc = Path.Combine(_tempRoot, "SrcEncLoose");
        Directory.CreateDirectory(looseLib);
        Directory.CreateDirectory(looseSrc);
        await File.WriteAllTextAsync(Path.Combine(looseSrc, "Preview.SC2Map"), "loose-preview");

        var looseArchive = Path.Combine(looseLib, "MySecretLooseMap.7z");
        CreateArchiveWith7z(sevenZip, looseSrc, looseArchive, "LoosePass1", headerEncrypted: true);

        var loosePending = Assert.Single(await scanner.ScanAsync([looseLib]));
        Assert.Equal(PackageKind.EncryptedPending, loosePending.Kind);

        var sc2Root = CreateMockSc2Root("MockSc2EncLooseAndPatch");
        var looseResult = await installer.InstallEncryptedPendingAsync(loosePending, sc2Root, archivePassword: "LoosePass1");

        Assert.Equal("MySecretLooseMap", looseResult.ResolvedPackage.Title);
        Assert.DoesNotContain(".koprulu_stage_", looseResult.ResolvedPackage.Title, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(looseResult.LauncherCampaign);
        Assert.Equal("MySecretLooseMap", looseResult.LauncherCampaign.Title);
        Assert.Equal(@"CustomCampaigns\MySecretLooseMap\Preview.SC2Map", looseResult.LauncherCampaign.LauncherMapRelativePath);
        Assert.True(File.Exists(Path.Combine(sc2Root, @"Maps\CustomCampaigns\MySecretLooseMap\Preview.SC2Map")));

        // 2. Header-encrypted partial campaign honors partialPatchDecider (preserve and cancel)
        var baseSrc = Path.Combine(_tempRoot, "SrcBaseWolEnc");
        Directory.CreateDirectory(Path.Combine(baseSrc, "Maps", "campaign"));
        await File.WriteAllTextAsync(Path.Combine(baseSrc, "Maps", "campaign", "thanson01.SC2Map"), "base-1");
        await File.WriteAllTextAsync(Path.Combine(baseSrc, "Maps", "campaign", "traynor01.SC2Map"), "base-2");
        var basePkg = new CampaignPackage
        {
            Id = baseSrc,
            Title = "BaseWol",
            Campaign = CampaignType.WoL,
            Format = PackageFormat.Standard,
            Kind = PackageKind.Campaign,
            SourcePath = baseSrc,
            IsDirectory = true,
            MapCount = 2
        };
        var state = new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = await installer.InstallAsync(basePkg, sc2Root)
        };

        var patchLib = Path.Combine(_tempRoot, "LibEncPartial");
        var patchSrc = Path.Combine(_tempRoot, "SrcEncPartial");
        Directory.CreateDirectory(patchLib);
        Directory.CreateDirectory(Path.Combine(patchSrc, "Maps", "campaign"));
        await File.WriteAllTextAsync(Path.Combine(patchSrc, "Maps", "campaign", "thanson01.SC2Map"), "patched-1");

        var patchArchive = Path.Combine(patchLib, "EncryptedPatch.7z");
        CreateArchiveWith7z(sevenZip, patchSrc, patchArchive, "PatchPass1", headerEncrypted: true);
        var patchPending = Assert.Single(await scanner.ScanAsync([patchLib]));

        CampaignPackage? seenByDecider = null;
        var patchResult = await installer.InstallEncryptedPendingAsync(
            patchPending,
            sc2Root,
            state,
            archivePassword: "PatchPass1",
            partialPatchDecider: resolved =>
            {
                seenByDecider = resolved;
                return Task.FromResult<bool?>(true);
            });

        Assert.NotNull(seenByDecider);
        Assert.True(seenByDecider.IsPartialCampaignWarning);
        Assert.NotNull(patchResult.ActiveCampaign);
        Assert.Equal("patched-1", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
        Assert.Equal("base-2", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\traynor01.SC2Map")));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            installer.InstallEncryptedPendingAsync(
                patchPending,
                sc2Root,
                state,
                archivePassword: "PatchPass1",
                partialPatchDecider: _ => Task.FromResult<bool?>(null)));
        Assert.Equal("patched-1", await File.ReadAllTextAsync(Path.Combine(sc2Root, @"Maps\Campaign\thanson01.SC2Map")));
    }

    private string CreateMockSc2Root(string folderName)
    {
        var root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(root, "Maps", "Campaign"));
        Directory.CreateDirectory(Path.Combine(root, "Mods"));
        File.WriteAllText(Path.Combine(root, "StarCraft II.exe"), "mock");
        return root;
    }

    private static void CreateArchiveWith7z(
        SevenZipClient sevenZip,
        string sourceDir,
        string archivePath,
        string? password,
        bool headerEncrypted)
    {
        var exe = sevenZip.EnsureToolExtracted();
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = sourceDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("a");
        psi.ArgumentList.Add("-y");
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add("-tzip");
        if (!string.IsNullOrEmpty(password))
        {
            psi.ArgumentList.Add($"-p{password}");
            if (headerEncrypted)
                psi.ArgumentList.Add("-mhe=on");
        }
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add("*");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start 7z.exe");
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"7z a failed: {proc.StandardError.ReadToEnd()}");
    }
}
