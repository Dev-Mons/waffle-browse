using System.Windows;
using System.Windows.Threading;
using Waffle.Browse.App.Diagnostics;

namespace Waffle.Browse.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ApplicationDiagnosticLogger.StartSession();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        ApplicationDiagnosticLogger.Write("application.startup");
        base.OnStartup(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ApplicationDiagnosticLogger.Write("application.session-ending", $"reason={e.ReasonSessionEnding}");
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ApplicationDiagnosticLogger.Write("application.exit", $"exitCode={e.ApplicationExitCode}");
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        base.OnExit(e);
        ApplicationDiagnosticLogger.Shutdown();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ApplicationDiagnosticLogger.WriteException("exception.dispatcher-unhandled", e.Exception);
        ApplicationDiagnosticLogger.Flush(TimeSpan.FromMilliseconds(250));
    }

    private static void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            ApplicationDiagnosticLogger.WriteException(
                "exception.app-domain-unhandled",
                exception,
                $"terminating={e.IsTerminating}");
        }
        else
        {
            ApplicationDiagnosticLogger.Write(
                "exception.app-domain-unhandled",
                $"terminating={e.IsTerminating};type={e.ExceptionObject?.GetType().FullName ?? "unknown"}");
        }

        ApplicationDiagnosticLogger.Flush(TimeSpan.FromMilliseconds(250));
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        ApplicationDiagnosticLogger.WriteException("exception.task-unobserved", e.Exception);
    }
}

