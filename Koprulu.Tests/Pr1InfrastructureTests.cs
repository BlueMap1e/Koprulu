using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class Pr1InfrastructureTests : IDisposable
{
    private readonly string _tempRoot;

    public Pr1InfrastructureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluPr1Tests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public void SettingsService_SaveAtomic_LeavesNoTempFiles()
    {
        var configDir = Path.Combine(_tempRoot, "Config");
        var service = new SettingsService(configDir);

        var settings = new AppSettings
        {
            StarCraft2Path = @"D:\SC2",
            LibraryPaths = [@"D:\Lib"]
        };
        service.SaveSettings(settings);
        service.SaveActiveState(new Dictionary<CampaignType, ActiveCampaignInfo>
        {
            [CampaignType.WoL] = new() { Campaign = CampaignType.WoL, Title = "AtomicTest" }
        });

        Assert.Empty(Directory.EnumerateFiles(configDir, "*.tmp"));
        Assert.Equal(@"D:\SC2", service.LoadSettings().StarCraft2Path);
        Assert.Equal("AtomicTest", service.LoadActiveState()[CampaignType.WoL].Title);
    }

    [Fact]
    public void SevenZipClient_ExtractsToInjectedToolsDirectory_AndRepairsCorruptedBinary()
    {
        var isolatedToolsDir = Path.Combine(_tempRoot, "CustomTools", "Nested");
        var client = new SevenZipClient(isolatedToolsDir);

        var exePath = client.EnsureToolExtracted();
        Assert.StartsWith(Path.GetFullPath(isolatedToolsDir), exePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(exePath));
        Assert.True(File.Exists(Path.Combine(isolatedToolsDir, "7z.dll")));

        // Corrupt 7z.exe on disk and verify a fresh client detects SHA-256 mismatch and repairs it atomically
        File.WriteAllText(exePath, "corrupted-binary");
        var client2 = new SevenZipClient(isolatedToolsDir);
        var repairedPath = client2.EnsureToolExtracted();
        Assert.Equal(exePath, repairedPath);
        Assert.True(new FileInfo(repairedPath).Length > 1024);
        Assert.Empty(Directory.EnumerateFiles(isolatedToolsDir, "*.tmp"));
    }

    [Fact]
    public async Task CampaignInstaller_ArchiveInstall_ReportsMonotonicProgress()
    {
        var sc2Root = Path.Combine(_tempRoot, "MockSc2");
        Directory.CreateDirectory(Path.Combine(sc2Root, "Maps"));
        Directory.CreateDirectory(Path.Combine(sc2Root, "Mods"));
        File.WriteAllText(Path.Combine(sc2Root, "StarCraft II.exe"), "mock");

        var libDir = Path.Combine(_tempRoot, "Lib");
        Directory.CreateDirectory(libDir);
        var zipPath = Path.Combine(libDir, "TestCamp.zip");
        using (var fs = new FileStream(zipPath, FileMode.Create))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("metadata.txt").Open()))
                w.Write("title=Monotonic\ncampaign=WoL\n");
            for (int i = 1; i <= 10; i++)
            {
                using var w = new StreamWriter(zip.CreateEntry($"thanson{i:00}.SC2Map").Open());
                w.Write(new string('M', 4096));
            }
        }

        var sevenZip = new SevenZipClient(Path.Combine(_tempRoot, "Tools"));
        var scanner = new PackageScanner(sevenZipService: sevenZip);
        var pkg = Assert.Single(await scanner.ScanAsync([libDir]));

        var installer = new CampaignInstaller(sevenZip);
        var reported = new List<double>();
        var progress = new DirectProgress<InstallProgress>(p => reported.Add(p.Percentage));

        await installer.InstallAsync(pkg, sc2Root, progress);

        Assert.NotEmpty(reported);
        Assert.Equal(100, reported[^1]);
        for (int i = 1; i < reported.Count; i++)
        {
            Assert.True(reported[i] >= reported[i - 1], $"Progress regressed from {reported[i - 1]} to {reported[i]}");
        }
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
