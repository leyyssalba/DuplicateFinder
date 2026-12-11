using System;
using System.IO;
using System.Text;
namespace DuplicateFinder;
public static class DiagnosticsLog
{
    private static readonly object Sync = new();
    private static bool _initialized;
    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DuplicateFinder", "Logs");
    public static string SessionLogPath { get; } = Path.Combine(LogDirectory,
        $"DuplicateFinder_{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}.log");
    public static string LatestLogPath { get; } = Path.Combine(LogDirectory, "DuplicateFinder_latest.log");
    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized) return;
            Directory.CreateDirectory(LogDirectory);
            File.WriteAllText(LatestLogPath, string.Empty, Encoding.UTF8);
            _initialized = true;
            WriteCore("SESSION", $"Start; version={typeof(DiagnosticsLog).Assembly.GetName().Version}; OS={Environment.OSVersion}; .NET={Environment.Version}");
        }
    }
    public static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                if (!_initialized) Initialize();
                WriteCore(level, message);
            }
        }
        catch { /* Logging must not interrupt file operations. */ }
    }
    private static void WriteCore(string level, string message)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}{Environment.NewLine}";
        File.AppendAllText(SessionLogPath, line, Encoding.UTF8);
        File.AppendAllText(LatestLogPath, line, Encoding.UTF8);
    }
    public static void Exception(string source, Exception exception) => Write("ERROR", $"{source}: {exception}");
}
