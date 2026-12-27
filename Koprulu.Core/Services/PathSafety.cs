namespace Koprulu.Core.Services;

/// <summary>
/// Central path containment, traversal, reparse-point (symlink/junction), and 7-Zip argument guards.
/// </summary>
internal static class PathSafety
{
    public static string EnsureUnderRoot(string rootDir, string candidatePath, bool allowEqual = false)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            throw new ArgumentException("根目录路径不能为空。", nameof(rootDir));
        if (string.IsNullOrWhiteSpace(candidatePath))
            throw new InvalidOperationException("目标路径不能为空。");

        var rootFull = NormalizeFullPath(rootDir);
        var candidateFull = NormalizeFullPath(candidatePath);

        if (allowEqual && string.Equals(candidateFull, rootFull, StringComparison.OrdinalIgnoreCase))
            return candidateFull;

        var rootPrefix = rootFull + Path.DirectorySeparatorChar;
        if (!candidateFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"安全校验拦截：路径 \"{candidatePath}\" 越界于允许目录 \"{rootFull}\" 之外。");
        }

        return candidateFull;
    }

    public static string CombineUnderRoot(string rootDir, string relativePath, bool allowEqual = false)
    {
        if (!TryCombineUnderRoot(rootDir, relativePath, out var fullPath, out var error, allowEqual))
        {
            throw new InvalidOperationException(error);
        }

        return fullPath;
    }

    public static bool TryCombineUnderRoot(
        string rootDir,
        string relativePath,
        out string fullPath,
        bool allowEqual = false) =>
        TryCombineUnderRoot(rootDir, relativePath, out fullPath, out _, allowEqual);

    private static bool TryCombineUnderRoot(
        string rootDir,
        string relativePath,
        out string fullPath,
        out string error,
        bool allowEqual)
    {
        fullPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rootDir))
        {
            error = "根目录路径不能为空。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            if (allowEqual)
            {
                fullPath = NormalizeFullPath(rootDir);
                return true;
            }

            error = "相对路径不能为空。";
            return false;
        }

        if (relativePath.IndexOf('\0') >= 0)
        {
            error = "安全校验拦截：路径包含非法空字符。";
            return false;
        }

        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized) ||
            normalized.StartsWith(Path.DirectorySeparatorChar) ||
            normalized.StartsWith("\\\\", StringComparison.Ordinal) ||
            (normalized.Length >= 2 && normalized[1] == ':'))
        {
            error = $"安全校验拦截：禁止使用绝对或带盘符路径 \"{relativePath}\"。";
            return false;
        }

        var segments = normalized.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            if (segment == "..")
            {
                error = $"安全校验拦截：路径 \"{relativePath}\" 包含非法的上级目录穿越段 \"..\"。";
                return false;
            }
        }

        try
        {
            var combined = Path.Combine(rootDir, normalized);
            fullPath = EnsureUnderRoot(rootDir, combined, allowEqual);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void EnsureDirectoryTreeHasNoReparsePoints(string rootDir, CancellationToken ct = default)
    {
        if (!Directory.Exists(rootDir))
            return;

        if (IsReparsePoint(rootDir))
        {
            throw new InvalidOperationException($"安全校验拦截：目录 \"{rootDir}\" 为符号链接或目录联接，已中止操作。");
        }

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();

            foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (IsReparsePoint(file))
                {
                    throw new InvalidOperationException($"安全校验拦截：检测到不安全的符号链接文件 \"{file}\"，已中止操作。");
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (IsReparsePoint(subDir))
                {
                    throw new InvalidOperationException($"安全校验拦截：检测到不安全的符号链接或目录联接 \"{subDir}\"，已中止操作。");
                }

                stack.Push(subDir);
            }
        }
    }

    public static List<string> EnumerateFilesSkippingReparsePoints(string rootDir, CancellationToken ct = default)
    {
        var results = new List<string>();
        if (!Directory.Exists(rootDir) || IsReparsePoint(rootDir))
            return results;

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
            {
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsReparsePoint(file))
                    results.Add(file);
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException or IOException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsReparsePoint(subDir))
                    stack.Push(subDir);
            }
        }

        return results;
    }

    public static void DeleteDirectoryNoFollow(string dirPath)
    {
        if (!Directory.Exists(dirPath))
            return;

        if (IsReparsePoint(dirPath))
        {
            Directory.Delete(dirPath, recursive: false);
            return;
        }

        foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.TopDirectoryOnly))
        {
            if (!IsReparsePoint(file))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            File.Delete(file);
        }

        foreach (var subDir in Directory.EnumerateDirectories(dirPath, "*", SearchOption.TopDirectoryOnly))
        {
            DeleteDirectoryNoFollow(subDir);
        }

        var dirInfo = new DirectoryInfo(dirPath);
        if ((dirInfo.Attributes & FileAttributes.ReadOnly) != 0)
        {
            dirInfo.Attributes &= ~FileAttributes.ReadOnly;
        }

        Directory.Delete(dirPath, recursive: false);
    }

    public static void ValidateSevenZipEntryArgument(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
            throw new InvalidOperationException("7-Zip 条目路径不能为空。");

        if (entryPath.IndexOf('\0') >= 0)
            throw new InvalidOperationException("安全校验拦截：7-Zip 条目路径包含空字符。");

        if (entryPath.StartsWith('@'))
            throw new InvalidOperationException($"安全校验拦截：拒绝以 '@' 开头的 7-Zip 条目参数 \"{entryPath}\"（防止 listfile 注入）。");

        if (entryPath.IndexOfAny(['*', '?']) >= 0)
            throw new InvalidOperationException($"安全校验拦截：拒绝包含通配符的 7-Zip 条目参数 \"{entryPath}\"。");
    }

    private static string NormalizeFullPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
