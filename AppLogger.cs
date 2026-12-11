using System;
using Microsoft.Extensions.Logging;
namespace DuplicateFinder;
public static class AppLogger
{
    public static event Action<string, string>? LiveLogReceived;
    public static string WorkspaceLogsDirectory => DiagnosticsLog.LogDirectory;
    public static string WorkspaceLatestLogPath => DiagnosticsLog.LatestLogPath;
    public static void Log(string level, string message, Exception? ex = null)
    {
        DiagnosticsLog.Write(level, ex is null ? message : $"{message}{Environment.NewLine}{ex}");
        try { LiveLogReceived?.Invoke(level.ToUpperInvariant(), $"{DateTime.Now:HH:mm:ss} | {message}"); }
        catch { }
    }
    public static void Debug(string msg) => Log("DEBUG", msg);
    public static void Info(string msg) => Log("INFO", msg);
    public static void Warn(string msg, Exception? ex = null) => Log("WARN", msg, ex);
    public static void Error(string msg, Exception? ex = null) => Log("ERROR", msg, ex);
    public static ILoggerFactory CreateLoggerFactory() => LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(LogLevel.Debug);
        builder.AddProvider(new FileLoggerProvider());
    });
    private sealed class FileLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName);
        public void Dispose() { }
    }
    private sealed class FileLogger : ILogger
    {
        private readonly string _category;
        public FileLogger(string category) => _category = category;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId id, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) AppLogger.Log(level.ToString(), $"[{_category}] {formatter(state, exception)}", exception);
        }
    }
}
