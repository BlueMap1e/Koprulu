using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Koprulu.Core.Services;

namespace Koprulu.App.Services;

public sealed class ShellLauncher : IShellLauncher
{
    private const int ErrorCancelled = 1223;

    public ShellLaunchResult TryLaunchGame(string sc2RootPath)
    {
        try
        {
            if (!StarCraftLocator.LaunchGame(sc2RootPath))
            {
                return new ShellLaunchResult(false, ErrorMessage: "未找到 StarCraft II.exe，请检查游戏目录设置。");
            }
            return new ShellLaunchResult(true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ShellLaunchResult(false, UserCanceled: true, ErrorMessage: "已取消管理员授权启动。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new ShellLaunchResult(false, ErrorMessage: $"启动游戏失败: {ex.Message}");
        }
    }

    public ShellLaunchResult TryLaunchMap(string sc2RootPath, string mapRelativeToMapsFolder)
    {
        try
        {
            if (!StarCraftLocator.LaunchMap(sc2RootPath, mapRelativeToMapsFolder))
            {
                return new ShellLaunchResult(
                    false,
                    ErrorMessage: $"未找到入口地图 Maps\\{mapRelativeToMapsFolder} 或 SC2Switcher，请尝试重新安装该 Switcher 战役。");
            }
            return new ShellLaunchResult(true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ShellLaunchResult(false, UserCanceled: true, ErrorMessage: "已取消管理员授权启动。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new ShellLaunchResult(false, ErrorMessage: $"通过 SC2Switcher 启动失败: {ex.Message}");
        }
    }

    public ShellLaunchResult TryRevealInExplorer(string targetPath)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{targetPath}\"",
                UseShellExecute = true
            });
            return new ShellLaunchResult(true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ShellLaunchResult(false, UserCanceled: true, ErrorMessage: "已取消打开文件位置。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new ShellLaunchResult(false, ErrorMessage: $"无法打开文件位置: {ex.Message}");
        }
    }

    public ShellLaunchResult TryOpenDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directoryPath}\"",
                UseShellExecute = true
            });
            return new ShellLaunchResult(true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ShellLaunchResult(false, UserCanceled: true, ErrorMessage: "已取消打开目录。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new ShellLaunchResult(false, ErrorMessage: $"无法打开目录: {ex.Message}");
        }
    }

    public ShellLaunchResult TryOpenUrl(string url)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
            return new ShellLaunchResult(true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ShellLaunchResult(false, UserCanceled: true, ErrorMessage: "已取消打开浏览器。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new ShellLaunchResult(false, ErrorMessage: $"无法打开网页链接: {ex.Message}");
        }
    }
}
