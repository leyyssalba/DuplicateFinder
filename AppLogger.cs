using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using MusicManager.Models;


namespace MusicManager;

public static class AppLogger
{
    private static readonly object _fileLock = new();
    private static readonly object _reportLock = new();

    public static event Action<string, string>? LiveLogReceived;

    public static string WorkspaceLogsDirectory { get; } = ResolveWorkspaceLogsDirectory();

    public static string DesktopLogFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        "MusicManager.log");

    public static string WorkspaceLatestLogPath { get; } = Path.Combine(
        WorkspaceLogsDirectory,
        "MusicManager_latest.log");

    public static string LastDetectionReportPath { get; } = Path.Combine(
        WorkspaceLogsDirectory,
        "last_detection_results.txt");

    static AppLogger()
    {
        try
        {
            Directory.CreateDirectory(WorkspaceLogsDirectory);
            // Wyczyść plik latest.log przy starcie nowej sesji, aby zawierał tylko bieżące uruchomienie
            File.WriteAllText(
                WorkspaceLatestLogPath,
                $"=== SESJA URUCHOMIONA: {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // Ignorujemy błędy inicjalizacji katalogu logów
        }
    }

    private static string ResolveWorkspaceLogsDirectory()
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                // Szukamy głównego katalogu roboczego (zawierającego podfoldery MusicManager i MusicBrainzApi)
                if (Directory.Exists(Path.Combine(dir.FullName, "MusicManager")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "MusicBrainzApi")))
                {
                    return Path.Combine(dir.FullName, "Logs");
                }
                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return Path.Combine(AppContext.BaseDirectory, "Logs");
    }

    public static void Log(string level, string message, Exception? ex = null)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} | [{level.ToUpperInvariant().PadRight(5)}] | {message}");

            if (ex != null)
            {
                sb.AppendLine();
                sb.Append($"EXCEPTION: {ex.GetType().FullName}: {ex.Message}");
                sb.AppendLine();
                sb.Append(ex.StackTrace);
            }

            string line = sb.ToString() + Environment.NewLine;

            lock (_fileLock)
            {
                File.AppendAllText(WorkspaceLatestLogPath, line, Encoding.UTF8);
                File.AppendAllText(DesktopLogFilePath, line, Encoding.UTF8);
            }

            LiveLogReceived?.Invoke(level.ToUpperInvariant(), $"{DateTime.Now:HH:mm:ss} | {message}");
        }
        catch
        {
            // Ignorujemy błędy samego loggera, aby nie zatrzymać aplikacji
        }
    }

    

    public static void Debug(string msg) => Log("DEBUG", msg);
    public static void Info(string msg) => Log("INFO", msg);
    public static void Warn(string msg, Exception? ex = null) => Log("WARN", msg, ex);
    public static void Error(string msg, Exception? ex = null) => Log("ERROR", msg, ex);

    public static ILoggerFactory CreateLoggerFactory()
    {
        return LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(new CustomFileLoggerProvider());
        });
    }

    private class CustomFileLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CustomFileLogger(categoryName);
        public void Dispose() { }
    }

    private class CustomFileLogger : ILogger
    {
        private readonly string _category;
        public CustomFileLogger(string category) => _category = category;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            string msg = $"[{_category}] {formatter(state, exception)}";
            AppLogger.Log(logLevel.ToString(), msg, exception);
        }
    }
}
