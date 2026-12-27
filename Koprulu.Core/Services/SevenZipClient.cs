using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Koprulu.Core.Services;

/// <summary>
/// Wraps the embedded 7-Zip CLI (7z.exe + 7z.dll) so all archive formats (.zip, .7z, .rar)
/// share native support for legacy GBK/CP936 filenames, Info-ZIP 0x7075 extra fields,
/// RAR5, and solid LZMA2 archives.
/// </summary>
internal static partial class SevenZipClient
{
    internal sealed record ArchiveListing(List<string> FilePaths, bool IsEncrypted);

    [GeneratedRegex(@"(?:解压)?(?:密码|口令)\s*[:：=]?\s*([A-Za-z0-9_.\-@!#]{1,24})", RegexOptions.IgnoreCase)]
    private static partial Regex ChinesePasswordRegex();

    [GeneratedRegex(@"(?:^|[\s_\-\[\(（])(?:pwd|pass|pw|password)\s*[:：=]?\s*([A-Za-z0-9_.\-@!#]{1,24})", RegexOptions.IgnoreCase)]
    private static partial Regex EnglishPasswordRegex();
    private static readonly Lock ToolLock = new();
    private static string? _cachedExePath;

    private static readonly (string ResourceName, string FileName)[] EmbeddedFiles =
    [
        ("Koprulu.Core.Assets.7zip.7z.exe", "7z.exe"),
        ("Koprulu.Core.Assets.7zip.7z.dll", "7z.dll"),
        ("Koprulu.Core.Assets.7zip.License.txt", "License.txt"),
        ("Koprulu.Core.Assets.7zip.readme.txt", "readme.txt")
    ];

    public static string EnsureToolExtracted()
    {
        lock (ToolLock)
        {
            if (!string.IsNullOrEmpty(_cachedExePath) && File.Exists(_cachedExePath))
                return _cachedExePath;

            var primaryDir = AppStoragePaths.Resolve().ToolsDirectory;

            try
            {
                _cachedExePath = ExtractToolsToDirectory(primaryDir);
                return _cachedExePath;
            }
            catch
            {
                var fallbackDir = Path.Combine(Path.GetTempPath(), "Koprulu", "tools", "7zip-2409");
                _cachedExePath = ExtractToolsToDirectory(fallbackDir);
                return _cachedExePath;
            }
        }
    }

    private static string ExtractToolsToDirectory(string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var assembly = Assembly.GetExecutingAssembly();

        foreach (var (resourceName, fileName) in EmbeddedFiles)
        {
            using var resStream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"未找到内嵌资源: {resourceName}");

            var destPath = Path.Combine(targetDir, fileName);
            if (File.Exists(destPath) && new FileInfo(destPath).Length == resStream.Length)
                continue;

            using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            resStream.CopyTo(fs);
        }

        return Path.Combine(targetDir, "7z.exe");
    }

    public static ArchiveListing ListArchive(string archivePath, string? password = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var exe = EnsureToolExtracted();
        var args = BuildBaseArgs(["l", "-slt", "-sccUTF-8", "-ba", FormatPasswordSwitch(password)], archivePath);
        var psi = CreateStartInfo(exe, args);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 7z.exe 进程。");
        using var reg = RegisterKillOnCancel(proc, ct);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        ct.ThrowIfCancellationRequested();

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
        {
            if (IsWrongPasswordOutput(stderr) || IsWrongPasswordOutput(stdout))
            {
                throw new ArchivePasswordException("该压缩包已加密，需要正确的解压密码。");
            }
            throw new InvalidOperationException(
                $"7z 读取压缩包清单失败 (ExitCode={proc.ExitCode}): {stderr.Trim()}");
        }

        return ParseSltListing(stdout);
    }

    public static byte[]? ReadEntryBytes(string archivePath, string entryPath, string? password = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        PathSafety.ValidateSevenZipEntryArgument(entryPath);
        var exe = EnsureToolExtracted();
        var args = BuildBaseArgs(["x", "-so", "-sccUTF-8", FormatPasswordSwitch(password)], archivePath, entryPath);
        var psi = CreateStartInfo(exe, args);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 7z.exe 进程。");
        using var reg = RegisterKillOnCancel(proc, ct);

        using var ms = new MemoryStream();
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        ct.ThrowIfCancellationRequested();
        copyTask.GetAwaiter().GetResult();
        _ = stderrTask.GetAwaiter().GetResult();

        return proc.ExitCode == 0 ? ms.ToArray() : null;
    }

    public static void ExtractAll(
        string archivePath,
        string destinationDir,
        CancellationToken ct = default,
        IProgress<int>? extractPercentageProgress = null,
        string? password = null)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destinationDir);
        var exe = EnsureToolExtracted();
        var args = BuildBaseArgs(["x", "-y", "-bsp1", "-sccUTF-8", FormatPasswordSwitch(password), $"-o{destinationDir}"], archivePath);
        var psi = CreateStartInfo(exe, args);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 7z.exe 进程。");
        using var reg = RegisterKillOnCancel(proc, ct);

        var stdoutTask = ReadStdoutWithProgressAsync(proc.StandardOutput, extractPercentageProgress);
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        ct.ThrowIfCancellationRequested();

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            if (IsWrongPasswordOutput(detail))
            {
                throw new ArchivePasswordException("解压密码错误或压缩包已加密，请输入正确的解压密码。");
            }
            throw new InvalidOperationException(
                $"7z 解压失败 (ExitCode={proc.ExitCode}): {detail.Trim()}");
        }

        PathSafety.EnsureDirectoryTreeHasNoReparsePoints(destinationDir, ct);
    }

    public static string? GuessPasswordFromFileName(string archivePath)
    {
        var name = Path.GetFileNameWithoutExtension(archivePath);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var cn = ChinesePasswordRegex().Match(name);
        if (cn.Success && cn.Groups[1].Success)
            return cn.Groups[1].Value;

        var en = EnglishPasswordRegex().Match(name);
        if (en.Success && en.Groups[1].Success)
            return en.Groups[1].Value;

        return null;
    }

    private static CancellationTokenRegistration RegisterKillOnCancel(Process proc, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
            return default;

        return ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill race
            }
        });
    }

    private static string FormatPasswordSwitch(string? password) =>
        string.IsNullOrEmpty(password) ? "-p" : $"-p{password}";

    private static bool IsWrongPasswordOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return false;

        return output.Contains("Wrong password", StringComparison.OrdinalIgnoreCase)
               || output.Contains("Cannot open encrypted archive", StringComparison.OrdinalIgnoreCase)
               || output.Contains("Can not open encrypted archive", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ReadStdoutWithProgressAsync(StreamReader reader, IProgress<int>? progress)
    {
        var allOutput = new StringBuilder();
        var tokenBuffer = new StringBuilder();
        var charBuf = new char[256];
        int lastReportedPct = -1;

        while (true)
        {
            int read = await reader.ReadAsync(charBuf, 0, charBuf.Length).ConfigureAwait(false);
            if (read == 0)
                break;

            allOutput.Append(charBuf, 0, read);
            if (progress == null)
                continue;

            for (int i = 0; i < read; i++)
            {
                char ch = charBuf[i];
                if (ch == '\r' || ch == '\n')
                {
                    ReportPercentageFromLine(tokenBuffer.ToString(), progress, ref lastReportedPct);
                    tokenBuffer.Clear();
                }
                else if (tokenBuffer.Length < 128)
                {
                    tokenBuffer.Append(ch);
                }
            }
        }

        if (progress != null && tokenBuffer.Length > 0)
        {
            ReportPercentageFromLine(tokenBuffer.ToString(), progress, ref lastReportedPct);
        }

        return allOutput.ToString();
    }

    private static void ReportPercentageFromLine(string line, IProgress<int> progress, ref int lastReportedPct)
    {
        int pctIndex = line.IndexOf('%');
        if (pctIndex <= 0)
            return;

        int start = pctIndex - 1;
        while (start >= 0 && char.IsAsciiDigit(line[start]))
        {
            start--;
        }

        var digits = line[(start + 1)..pctIndex];
        if (int.TryParse(digits, out int pct) && pct >= 0 && pct <= 100 && pct != lastReportedPct)
        {
            lastReportedPct = pct;
            progress.Report(pct);
        }
    }

    private static List<string> BuildBaseArgs(IEnumerable<string> prefixArgs, string archivePath, params string[] trailingArgs)
    {
        var args = new List<string>(prefixArgs);
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-mcp=936");
        }
        args.Add("--");
        args.Add(archivePath);
        foreach (var trailing in trailingArgs)
        {
            PathSafety.ValidateSevenZipEntryArgument(trailing);
            args.Add(trailing);
        }
        return args;
    }

    private static ProcessStartInfo CreateStartInfo(string exePath, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        return psi;
    }

    internal static ArchiveListing ParseSltListing(string sltOutput)
    {
        var results = new List<string>();
        bool archiveEncrypted = false;
        string? currentPath = null;
        bool isFolder = false;

        foreach (var rawLine in sltOutput.Split(['\r', '\n']))
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                if (!string.IsNullOrEmpty(currentPath) && !isFolder)
                {
                    results.Add(currentPath.Replace('\\', '/').TrimStart('/'));
                }
                currentPath = null;
                isFolder = false;
                continue;
            }

            if (rawLine.StartsWith("Path = ", StringComparison.Ordinal))
            {
                currentPath = rawLine["Path = ".Length..];
            }
            else if (rawLine.StartsWith("Folder = +", StringComparison.Ordinal))
            {
                isFolder = true;
            }
            else if (rawLine.StartsWith("Encrypted = +", StringComparison.Ordinal))
            {
                archiveEncrypted = true;
            }
            else if (rawLine.StartsWith("Attributes = ", StringComparison.Ordinal))
            {
                var attr = rawLine["Attributes = ".Length..];
                if (attr.StartsWith('D'))
                    isFolder = true;
            }
        }

        if (!string.IsNullOrEmpty(currentPath) && !isFolder)
        {
            results.Add(currentPath.Replace('\\', '/').TrimStart('/'));
        }

        return new ArchiveListing(results, archiveEncrypted);
    }
}

public sealed class ArchivePasswordException(string message) : InvalidOperationException(message);
