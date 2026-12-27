using System.Diagnostics;
using Microsoft.Win32;

namespace Koprulu.Core.Services;

public readonly record struct OfflineHotkeyLocation(
    string Sc2DocumentsDirectory,
    string HotkeysDirectory,
    string DefaultHotkeyFilePath,
    bool DefaultHotkeyFileExists);

public static class StarCraftLocator
{
    private static readonly string[] CommonPaths =
    [
        @"C:\Program Files (x86)\StarCraft II",
        @"C:\Program Files\StarCraft II",
        @"D:\StarCraft II",
        @"E:\StarCraft II",
        @"E:\Battle.net\StarCraft II",
        @"D:\Battle.net\StarCraft II"
    ];

    public static bool IsValidStarCraftDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return false;

        return File.Exists(Path.Combine(path, "StarCraft II.exe"));
    }

    public static string? AutoDetectStarCraftDirectory()
    {
        // 1. Check Windows Uninstall registry entries (Battle.net / official installer)
        if (TryDetectFromUninstallRegistry() is { } uninstallDir)
            return uninstallDir;

        // 2. Check Blizzard.SC2Save registry key (same strategy as SC2CCM)
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"Software\Classes\Blizzard.SC2Save\shell\open\command");
            var raw = key?.GetValue(null)?.ToString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var cleaned = raw.Replace(" \"%1\"", "").Trim('"');
                var supportDir = Path.GetDirectoryName(cleaned);
                var rootDir = supportDir != null ? Path.GetDirectoryName(supportDir) : null;
                if (IsValidStarCraftDirectory(rootDir))
                    return rootDir;
            }
        }
        catch
        {
            // Ignore registry access failures
        }

        // 2. Check SC2CCM legacy config if present
        try
        {
            var ccmConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"SC2CCM\SC2CCM.txt");
            if (File.Exists(ccmConfig))
            {
                var exePath = File.ReadLines(ccmConfig).FirstOrDefault()?.Trim();
                var dir = !string.IsNullOrEmpty(exePath) ? Path.GetDirectoryName(exePath) : null;
                if (IsValidStarCraftDirectory(dir))
                    return dir;
            }
        }
        catch
        {
            // Ignore
        }

        // 4. Probe common installation paths
        foreach (var candidate in CommonPaths)
        {
            if (IsValidStarCraftDirectory(candidate))
                return candidate;
        }

        return null;
    }

    private static string? TryDetectFromUninstallRegistry()
    {
        (RegistryKey Root, string SubKey)[] uninstallKeys =
        [
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\StarCraft II"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\StarCraft II"),
            (Registry.CurrentUser, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\StarCraft II"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\StarCraft II")
        ];

        foreach (var (root, subKey) in uninstallKeys)
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                var location = key?.GetValue("InstallLocation")?.ToString()?.Trim().Trim('"');
                if (IsValidStarCraftDirectory(location))
                    return location;
            }
            catch
            {
                // Ignore registry access failures
            }
        }

        return null;
    }

    public static List<string> AutoDetectLibraryPaths(string? sc2RootPath)
    {
        var found = new List<string>();

        if (!string.IsNullOrWhiteSpace(sc2RootPath))
        {
            var customCampaigns = Path.Combine(sc2RootPath, @"Maps\CustomCampaigns");
            if (Directory.Exists(customCampaigns))
                found.Add(customCampaigns);
        }

        return found;
    }

    public static string? ResolveSavesDirectory(string? documentsRoot = null)
    {
        var docs = string.IsNullOrWhiteSpace(documentsRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : documentsRoot;
        if (string.IsNullOrWhiteSpace(docs))
            return null;

        var sc2Docs = Path.Combine(docs, "StarCraft II");
        if (!Directory.Exists(sc2Docs))
            return null;

        var accountsDir = Path.Combine(sc2Docs, "Accounts");
        var rootSaves = Path.Combine(sc2Docs, "Saves");

        try
        {
            var saveCandidates = new List<string>();
            if (Directory.Exists(rootSaves))
                saveCandidates.Add(rootSaves);

            if (Directory.Exists(accountsDir))
            {
                foreach (var accountDir in Directory.EnumerateDirectories(accountsDir))
                {
                    var directSaves = Path.Combine(accountDir, "Saves");
                    if (Directory.Exists(directSaves))
                        saveCandidates.Add(directSaves);

                    foreach (var toonDir in Directory.EnumerateDirectories(accountDir))
                    {
                        var toonSaves = Path.Combine(toonDir, "Saves");
                        if (Directory.Exists(toonSaves))
                            saveCandidates.Add(toonSaves);
                    }
                }
            }

            if (saveCandidates.Count == 1)
                return saveCandidates[0];

            if (saveCandidates.Count > 1)
            {
                var best = saveCandidates
                    .Select(dir => new
                    {
                        Dir = dir,
                        LatestSaveUtc = Directory.EnumerateFiles(dir, "*.SC2Save", SearchOption.AllDirectories)
                            .Select(f => File.GetLastWriteTimeUtc(f))
                            .DefaultIfEmpty(DateTime.MinValue)
                            .Max(),
                        DirMtimeUtc = Directory.GetLastWriteTimeUtc(dir)
                    })
                    .OrderByDescending(x => x.LatestSaveUtc)
                    .ThenByDescending(x => x.DirMtimeUtc)
                    .First();

                return best.Dir;
            }
        }
        catch
        {
            // Fall back to Accounts or StarCraft II documents root
        }

        return Directory.Exists(accountsDir) ? accountsDir : sc2Docs;
    }

    public static OfflineHotkeyLocation? ResolveOfflineHotkeyLocation(string? documentsRoot = null)
    {
        var docs = string.IsNullOrWhiteSpace(documentsRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : documentsRoot;
        if (string.IsNullOrWhiteSpace(docs))
            return null;

        var sc2Docs = Path.Combine(docs, "StarCraft II");
        var hotkeysDir = Path.Combine(sc2Docs, "Hotkeys");
        var defaultHotkeyFile = Path.Combine(hotkeysDir, "0_Default.SC2Hotkeys");
        return new OfflineHotkeyLocation(
            sc2Docs,
            hotkeysDir,
            defaultHotkeyFile,
            File.Exists(defaultHotkeyFile));
    }

    public static bool IsStarCraftRunning()
    {
        string[] processNames =
        [
            "SC2_x64",
            "SC2",
            "StarCraft II",
            "SC2Switcher_x64",
            "SC2Switcher",
            "SC2Editor_x64",
            "SC2Editor"
        ];
        foreach (var name in processNames)
        {
            var processes = Process.GetProcessesByName(name);
            bool any = processes.Length > 0;
            foreach (var proc in processes)
            {
                proc.Dispose();
            }
            if (any)
                return true;
        }
        return false;
    }

    public static bool LaunchGame(string sc2RootPath)
    {
        var exe = Path.Combine(sc2RootPath, "StarCraft II.exe");
        if (!File.Exists(exe))
            return false;

        using var _ = Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = sc2RootPath,
            UseShellExecute = true
        });
        return true;
    }

    public static string? ResolveSwitcherPath(string sc2RootPath)
    {
        var x64 = Path.Combine(sc2RootPath, @"Support64\SC2Switcher_x64.exe");
        if (File.Exists(x64))
            return x64;

        var x86 = Path.Combine(sc2RootPath, @"Support\SC2Switcher.exe");
        if (File.Exists(x86))
            return x86;

        return null;
    }

    public static bool LaunchMap(string sc2RootPath, string mapRelativeToMapsFolder)
    {
        if (string.IsNullOrWhiteSpace(sc2RootPath) || string.IsNullOrWhiteSpace(mapRelativeToMapsFolder))
            return false;

        var mapsRoot = Path.Combine(sc2RootPath, "Maps");
        if (!PathSafety.TryCombineUnderRoot(mapsRoot, mapRelativeToMapsFolder, out var mapPath))
            return false;

        if (PathSafety.IsReparsePoint(mapPath))
            return false;

        if (!File.Exists(mapPath) && !Directory.Exists(mapPath))
            return false;

        var switcher = ResolveSwitcherPath(sc2RootPath);
        if (switcher == null)
            return false;

        var psi = new ProcessStartInfo
        {
            FileName = switcher,
            WorkingDirectory = sc2RootPath,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(mapPath);
        using var _ = Process.Start(psi);
        return true;
    }
}
