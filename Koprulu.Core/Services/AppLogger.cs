using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Koprulu.Core.Services;

/// <summary>
/// Lightweight daily file logger that writes alongside the resolved configuration directory.
/// </summary>
public static class AppLogger
{
    private static readonly Lock WriteLock = new();

    public static void WriteLine(string logsDirectory, string message)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory))
            return;

        try
        {
            lock (WriteLock)
            {
                Directory.CreateDirectory(logsDirectory);
                var logFile = Path.Combine(logsDirectory, $"koprulu-{DateTime.Now:yyyyMMdd}.log");
                var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
                File.AppendAllText(logFile, entry, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never interrupt user workflows.
        }
    }

    public static string? WriteCrashLog(string logsDirectory, string source, Exception? exception, string? rawObjectText = null)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory))
            return null;

        try
        {
            var now = DateTime.Now;
            var appVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";
            var content = new StringBuilder()
                .AppendLine($"=== Koprulu Crash Report ({now:yyyy-MM-dd HH:mm:ss}) ===")
                .AppendLine($"Source: {source}")
                .AppendLine($"AppVersion: {appVersion}")
                .AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})")
                .AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription}")
                .AppendLine($"BaseDir: {AppContext.BaseDirectory}")
                .AppendLine();

            if (exception != null)
            {
                content.AppendLine(exception.ToString());
            }
            else if (!string.IsNullOrWhiteSpace(rawObjectText))
            {
                content.AppendLine(rawObjectText);
            }

            lock (WriteLock)
            {
                Directory.CreateDirectory(logsDirectory);
                var crashFile = Path.Combine(logsDirectory, $"crash-{now:yyyyMMdd-HHmmss-fff}.log");
                File.WriteAllText(crashFile, content.ToString(), Encoding.UTF8);

                var dailyLogFile = Path.Combine(logsDirectory, $"koprulu-{now:yyyyMMdd}.log");
                var summary = $"[{now:yyyy-MM-dd HH:mm:ss}] [CRASH:{source}] {exception?.GetType().Name}: {exception?.Message ?? rawObjectText} -> {Path.GetFileName(crashFile)}{Environment.NewLine}";
                File.AppendAllText(dailyLogFile, summary, Encoding.UTF8);

                return crashFile;
            }
        }
        catch
        {
            return null;
        }
    }
}
