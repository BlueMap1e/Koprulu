using System.Text.RegularExpressions;

namespace Koprulu.Core.Services;

internal static partial class ArchiveVolumeHelper
{
    [GeneratedRegex(@"^(?<base>.+)\.(?<container>7z|zip)\.(?<digits>\d{3,8})$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberedVolumeRegex();

    [GeneratedRegex(@"^(?<base>.+)\.part(?<digits>\d{1,8})\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPartVolumeRegex();

    public enum VolumeKind
    {
        None = 0,
        SevenZipNumbered,
        ZipNumbered,
        RarPart
    }

    public readonly record struct VolumeEntryInfo(
        VolumeKind Kind,
        string BaseName,
        int PartNumber,
        int DigitWidth,
        string ContainerExtension)
    {
        public bool IsMultiVolume => Kind != VolumeKind.None;
        public bool IsFirstVolume => PartNumber == 1;
    }

    public static bool TryParseVolumeName(string filePath, out VolumeEntryInfo info)
    {
        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            info = default;
            return false;
        }

        var numberedMatch = NumberedVolumeRegex().Match(fileName);
        if (numberedMatch.Success &&
            int.TryParse(numberedMatch.Groups["digits"].Value, out int num) &&
            num >= 1)
        {
            var container = numberedMatch.Groups["container"].Value.ToLowerInvariant();
            info = new VolumeEntryInfo(
                container == "7z" ? VolumeKind.SevenZipNumbered : VolumeKind.ZipNumbered,
                numberedMatch.Groups["base"].Value,
                num,
                numberedMatch.Groups["digits"].Value.Length,
                $".{container}");
            return true;
        }

        var rarMatch = RarPartVolumeRegex().Match(fileName);
        if (rarMatch.Success &&
            int.TryParse(rarMatch.Groups["digits"].Value, out int rarPart) &&
            rarPart >= 1)
        {
            info = new VolumeEntryInfo(
                VolumeKind.RarPart,
                rarMatch.Groups["base"].Value,
                rarPart,
                rarMatch.Groups["digits"].Value.Length,
                ".rar");
            return true;
        }

        info = default;
        return false;
    }

    public static bool IsSupportedArchivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (TryParseVolumeName(path, out var volumeInfo))
            return volumeInfo.IsFirstVolume;

        var ext = Path.GetExtension(path);
        return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".7z", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsZipFamilyArchive(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (TryParseVolumeName(path, out var info))
            return info.Kind == VolumeKind.ZipNumbered;

        return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetArchiveBaseNameWithoutExtension(string path)
    {
        if (TryParseVolumeName(path, out var info))
            return info.BaseName;

        return Path.GetFileNameWithoutExtension(path);
    }

    public static string GetArchiveSourceKindLabel(string path)
    {
        if (TryParseVolumeName(path, out var info))
        {
            return info.Kind switch
            {
                VolumeKind.SevenZipNumbered => "7Z分卷",
                VolumeKind.ZipNumbered => "ZIP分卷",
                VolumeKind.RarPart => "RAR分卷",
                _ => "分卷"
            };
        }

        var ext = Path.GetExtension(path).TrimStart('.');
        return ext.Length > 0 ? ext.ToUpperInvariant() : "压缩包";
    }

    public static List<string> EnumerateVolumeFamily(string entryArchivePath)
    {
        var fullEntry = Path.GetFullPath(entryArchivePath);
        if (!TryParseVolumeName(fullEntry, out var info) || !info.IsFirstVolume)
        {
            return File.Exists(fullEntry) ? [fullEntry] : [];
        }

        var dir = Path.GetDirectoryName(fullEntry);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return [];

        var volumes = new List<string>();
        for (int part = 1; part <= 9999; part++)
        {
            var partFileName = info.Kind switch
            {
                VolumeKind.SevenZipNumbered => $"{info.BaseName}.7z.{part.ToString().PadLeft(info.DigitWidth, '0')}",
                VolumeKind.ZipNumbered => $"{info.BaseName}.zip.{part.ToString().PadLeft(info.DigitWidth, '0')}",
                VolumeKind.RarPart => $"{info.BaseName}.part{part.ToString().PadLeft(info.DigitWidth, '0')}.rar",
                _ => string.Empty
            };

            if (string.IsNullOrEmpty(partFileName))
                break;

            var candidate = Path.Combine(dir, partFileName);
            if (!File.Exists(candidate) || PathSafety.IsReparsePoint(candidate))
                break;

            volumes.Add(candidate);
        }

        return volumes.Count > 0 ? volumes : (File.Exists(fullEntry) ? [fullEntry] : []);
    }

    public static (long TotalSizeBytes, long MaxLastWriteUtcTicks) GetArchiveVolumeStats(string archivePath)
    {
        var files = EnumerateVolumeFamily(archivePath);
        if (files.Count == 0)
        {
            var fi = new FileInfo(archivePath);
            return fi.Exists ? (fi.Length, fi.LastWriteTimeUtc.Ticks) : (0, 0);
        }

        long totalBytes = 0;
        long maxTicks = 0;
        foreach (var file in files)
        {
            var fi = new FileInfo(file);
            if (!fi.Exists)
                continue;

            totalBytes += fi.Length;
            long ticks = fi.LastWriteTimeUtc.Ticks;
            if (ticks > maxTicks)
                maxTicks = ticks;
        }

        return (totalBytes, maxTicks);
    }
}
