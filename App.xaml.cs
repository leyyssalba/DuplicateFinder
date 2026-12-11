using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace DuplicateFinder;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DiagnosticsLog.Initialize();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        DiagnosticsLog.Write("APP", "Application started");
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        DiagnosticsLog.Exception("WPF UI exception", e.Exception);
        // Do not set Handled=true: preserve the application's normal error behavior.
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        DiagnosticsLog.Write("FATAL", $"Unhandled exception; terminating={e.IsTerminating}; {e.ExceptionObject}");
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DiagnosticsLog.Exception("Unobserved task exception", e.Exception);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DiagnosticsLog.Write("APP", $"Application exit; code={e.ApplicationExitCode}");
        base.OnExit(e);
    }
}
