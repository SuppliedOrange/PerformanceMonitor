using System;
using System.IO;

namespace PerformanceMonitorTray;

/// <summary>
/// A capped log file. The tray is a windowless process, so without this a crash
/// or a refused action leaves no trace.
/// </summary>
internal static class Log
{
    private const long Limit = 128 * 1024;

    private static readonly object Sync = new();
    private static readonly string Path = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(),
        "PerformanceMonitorTray.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                FileInfo info = new(Path);

                if (info.Exists && info.Length > Limit)
                {
                    info.Delete();
                }

                File.AppendAllText(
                    Path,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never take the tray down.
        }
    }

    public static void Error(string context, Exception exception)
        => Write(context + ": " + exception);
}
