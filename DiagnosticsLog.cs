using System;
using System.IO;
using System.Text;

namespace DuplicateFinder;

/// <summary>Session diagnostics for the standalone DuplicateFinder application.</summary>
public static class DiagnosticsLog
{
    private static readonly object Sync = new();
    private static bool _initialized;
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DuplicateFinder", "Logs");
    public static string SessionLogPath { get; } = Path.Combine(
        LogDirectory, $"DuplicateFinder_{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}.log");

    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized) return;
            Directory.CreateDirectory(LogDirectory);
            _initialized = true;
            AppLogger.LiveLogReceived += OnAppLog;
        }
        Write("SESSION", $"Start; version={typeof(DiagnosticsLog).Assembly.GetName().Version}; OS={Environment.OSVersion}; .NET={Environment.Version}");
    }

    private static void OnAppLog(string level, string message) => Write(level, message);

    public static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(SessionLogPath,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // Logging failures must never stop a scan or crash the application.
        }
    }

    public static void Exception(string source, Exception exception) => Write("ERROR", $"{source}: {exception}");
}
