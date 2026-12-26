using System;
using System.IO;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Static, thread-safe, dependency-free file logger.
/// Writes one line per call to %LocalAppData%\SpotifyDynamicIsland\logs\app-YYYYMMDD.log.
/// Never throws: every file operation is wrapped in try/catch so logging can never
/// take the application down.
/// </summary>
public static class Log
{
    private static readonly object _sync = new();
    private static bool _initialized;

    /// <summary>Directory containing the daily log files.</summary>
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SpotifyDynamicIsland", "logs");

    /// <summary>Path of today's log file.</summary>
    public static string LogFilePath =>
        Path.Combine(LogDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>Writes an informational entry.</summary>
    public static void Info(string message) => Write("INFO", message, null);

    /// <summary>Writes a warning entry.</summary>
    public static void Warn(string message) => Write("WARN", message, null);

    /// <summary>Writes an error entry, optionally with an exception.</summary>
    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    static Log()
    {
        // Force the static field initializer to run so LogDirectory is ready early.
        _ = LogDirectory;
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (_sync)
        {
            if (_initialized)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(LogDirectory);
                DeleteOldLogs();
            }
            catch
            {
                // Logging must never fail the app; writes will simply be skipped.
            }

            _initialized = true;
        }
    }

    private static void DeleteOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-7);
            foreach (var file in Directory.GetFiles(LogDirectory, "app-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff.ToUniversalTime())
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Individual log rotation failures are ignored.
                }
            }
        }
        catch
        {
            // Log directory may be unreadable; rotation is best-effort only.
        }
    }

    private static void Write(string level, string message, Exception? ex)
    {
        EnsureInitialized();

        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            if (ex is not null)
            {
                line += $" | {ex}";
            }

            lock (_sync)
            {
                File.AppendAllText(LogFilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never throw.
        }
    }
}
