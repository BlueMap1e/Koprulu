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
}
