namespace Koprulu.App.Services;

public readonly record struct ShellLaunchResult(
    bool Success,
    bool UserCanceled = false,
    string? ErrorMessage = null);

public interface IShellLauncher
{
    ShellLaunchResult TryLaunchGame(string sc2RootPath);
    ShellLaunchResult TryLaunchMap(string sc2RootPath, string mapRelativeToMapsFolder);
    ShellLaunchResult TryRevealInExplorer(string targetPath);
    ShellLaunchResult TryOpenDirectory(string directoryPath);
    ShellLaunchResult TryOpenUrl(string url);
}
