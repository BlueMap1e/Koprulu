using System.IO.Compression;
using Koprulu.Core.Models;
using Koprulu.Core.Services;

namespace Koprulu.Tests;

public sealed class PackageImporterTests : IDisposable
{
    private readonly string _tempRoot;

    public PackageImporterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KopruluImporterTests_" + Guid.NewGuid().ToString("N")[..8]);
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
    public async Task PackageImporter_ClassifiesMixedDropsAndImportsSequentiallyWithMonotonicProgress()
    {
        var staging = Path.Combine(_tempRoot, "DropStaging");
        var libDir = Path.Combine(_tempRoot, "TargetLibrary");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(libDir);

        var zipFile = CreateZipIn(staging, "DropCampaign.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/thanson01.SC2Map"] = "wol-map"
        });

        var unpackedDir = Path.Combine(staging, "UnpackedHotS");
        Directory.CreateDirectory(unpackedDir);
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "metadata.txt"), "title=Unpacked HotS\ncampaign=HotS\n");
        await File.WriteAllTextAsync(Path.Combine(unpackedDir, "zchar01.SC2Map"), "hots-map");

        var modDir = Path.Combine(staging, "DropMod.SC2Mod");
        Directory.CreateDirectory(modDir);
        await File.WriteAllTextAsync(Path.Combine(modDir, "Base.SC2Data"), "mod-xml");

        var collectionDir = Path.Combine(staging, "CollectionFolder");
        var nestedPkgDir = Path.Combine(collectionDir, "NestedWoL");
        Directory.CreateDirectory(nestedPkgDir);
        await File.WriteAllTextAsync(Path.Combine(nestedPkgDir, "metadata.txt"), "title=Nested WoL\ncampaign=WoL\n");
        await File.WriteAllTextAsync(Path.Combine(nestedPkgDir, "thanson01.SC2Map"), "nested-map");
        var collectionZip = CreateZipIn(collectionDir, "CollectionPack.zip", new Dictionary<string, string>
        {
            ["Maps/campaign/nova/nova01.SC2Map"] = "nco-map"
        });
        var ignoredTxt = Path.Combine(staging, "notes.txt");
        await File.WriteAllTextAsync(ignoredTxt, "ignore-me");

        var classified = PackageImporter.ClassifyDroppedPaths(
            [zipFile, unpackedDir, modDir, collectionDir, ignoredTxt]);

        Assert.Single(classified.PackageFiles, Path.GetFullPath(zipFile));
        Assert.Equal(2, classified.PackageDirectories.Count);
        Assert.Contains(Path.GetFullPath(unpackedDir), classified.PackageDirectories);
        Assert.Contains(Path.GetFullPath(modDir), classified.PackageDirectories);
        Assert.Single(classified.GeneralDirectories, Path.GetFullPath(collectionDir));
        Assert.Equal(1, classified.IgnoredCount);

        var (colFiles, colDirs) = PackageImporter.CollectImportableItemsFromDirectory(collectionDir);
        Assert.Single(colFiles, Path.GetFullPath(collectionZip));
        Assert.Single(colDirs, Path.GetFullPath(nestedPkgDir));

        var importer = new PackageImporter();
        var reportedPercentages = new List<double>();
        var progress = new DirectProgress<InstallProgress>(p => reportedPercentages.Add(p.Percentage));

        var allFiles = classified.PackageFiles.Concat(colFiles).ToList();
        var allDirs = classified.PackageDirectories.Concat(colDirs).ToList();
        var summary = await importer.ImportAsync(allFiles, allDirs, libDir, progress);

        Assert.Equal(5, summary.ImportedItemCount);
        Assert.Equal(0, summary.SkippedSameLocationCount);

        Assert.NotEmpty(reportedPercentages);
        Assert.Equal(100, reportedPercentages[^1]);
        for (int i = 1; i < reportedPercentages.Count; i++)
        {
            Assert.True(reportedPercentages[i] >= reportedPercentages[i - 1]);
        }

        Assert.True(File.Exists(Path.Combine(libDir, "DropCampaign.zip")));
        Assert.True(File.Exists(Path.Combine(libDir, "CollectionPack.zip")));
        Assert.True(File.Exists(Path.Combine(libDir, @"UnpackedHotS\metadata.txt")));
        Assert.True(File.Exists(Path.Combine(libDir, @"DropMod.SC2Mod\Base.SC2Data")));
        Assert.True(File.Exists(Path.Combine(libDir, @"NestedWoL\metadata.txt")));
        Assert.Empty(Directory.EnumerateFiles(libDir, "*.koprulu_import.tmp", SearchOption.AllDirectories));

        var selfSummary = await importer.ImportAsync(
            [Path.Combine(libDir, "DropCampaign.zip")],
            [Path.Combine(libDir, "UnpackedHotS"), libDir],
            libDir);
        Assert.Equal(0, selfSummary.ImportedItemCount);
        Assert.Equal(3, selfSummary.SkippedSameLocationCount);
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

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
