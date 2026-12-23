namespace Koprulu.Core.Services;

/// <summary>
/// Resolves configuration, log, and embedded tool directories, automatically switching to
/// portable mode when a <c>Koprulu.portable</c> marker or local config exists in a writable app directory.
/// </summary>
public sealed record AppStoragePaths(
    bool IsPortable,
    string ConfigDirectory,
    string ToolsDirectory,
    string LogsDirectory)
{
    public const string PortableMarkerFileName = "Koprulu.portable";

    public string ModeDisplayName => IsPortable
        ? "便携模式 (同目录 data)"
        : "标准模式 (%AppData%)";

    public static AppStoragePaths Resolve(
        string? appBaseDir = null,
        string? appDataRoot = null,
        string? localAppDataRoot = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(appBaseDir)
            ? AppContext.BaseDirectory
            : appBaseDir;

        if (!string.IsNullOrWhiteSpace(baseDir) && Directory.Exists(baseDir))
        {
            var markerPath = Path.Combine(baseDir, PortableMarkerFileName);
            var dataSettingsPath = Path.Combine(baseDir, "data", "settings.json");
            var rootSettingsPath = Path.Combine(baseDir, "settings.json");

            if (File.Exists(markerPath) || File.Exists(dataSettingsPath) || File.Exists(rootSettingsPath))
            {
                var portableConfigDir = File.Exists(rootSettingsPath) && !File.Exists(dataSettingsPath)
                    ? Path.GetFullPath(baseDir)
                    : Path.GetFullPath(Path.Combine(baseDir, "data"));

                if (CanWriteDirectory(portableConfigDir))
                {
                    return new AppStoragePaths(
                        IsPortable: true,
                        ConfigDirectory: portableConfigDir,
                        ToolsDirectory: Path.Combine(portableConfigDir, "tools", "7zip-2409"),
                        LogsDirectory: Path.Combine(portableConfigDir, "logs"));
                }
            }
        }

        var roaming = appDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = localAppDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var configDir = string.IsNullOrWhiteSpace(roaming)
            ? Path.Combine(Path.GetTempPath(), "Koprulu")
            : Path.Combine(roaming, "Koprulu");

        var toolsDir = string.IsNullOrWhiteSpace(local)
            ? Path.Combine(Path.GetTempPath(), "Koprulu", "tools", "7zip-2409")
            : Path.Combine(local, "Koprulu", "tools", "7zip-2409");

        return new AppStoragePaths(
            IsPortable: false,
            ConfigDirectory: configDir,
            ToolsDirectory: toolsDir,
            LogsDirectory: Path.Combine(configDir, "logs"));
    }

    private static bool CanWriteDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probePath = Path.Combine(directoryPath, $".koprulu_write_{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probePath, []);
            File.Delete(probePath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
