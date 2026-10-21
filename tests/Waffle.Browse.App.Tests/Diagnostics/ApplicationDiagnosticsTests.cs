using System.IO;
using Waffle.Browse.App.Diagnostics;

namespace Waffle.Browse.App.Tests.Diagnostics;

internal static class ApplicationDiagnosticsTests
{
    public static void DiagnosticDetailsAreBoundedSingleLineAndRedacted()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var input = string.IsNullOrWhiteSpace(userProfile)
            ? "private\r\nvalue\tend"
            : userProfile + "\\private\r\nvalue\tend";

        var normalized = ApplicationDiagnosticLogger.NormalizeDetailsForTest(input, maximumLength: 64);

        if (normalized.Contains('\r') || normalized.Contains('\n') || normalized.Contains('\t'))
        {
            throw new InvalidOperationException("Diagnostic details must stay on one log line.");
        }

        if (!string.IsNullOrWhiteSpace(userProfile)
            && (normalized.Contains(userProfile, StringComparison.OrdinalIgnoreCase)
                || !normalized.Contains("%USERPROFILE%", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Diagnostic details must redact the current user profile path.");
        }

        var truncated = ApplicationDiagnosticLogger.NormalizeDetailsForTest(new string('x', 100), maximumLength: 16);
        if (truncated.Length > 19 || !truncated.EndsWith("...", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Diagnostic details must be bounded to the requested length.");
        }
    }

    public static void WindowMessageTraceUsesNarrowAllowList()
    {
        if (!WindowActivationWatchdog.ShouldRecordMessage(WindowActivationWatchdog.WmEnable)
            || !WindowActivationWatchdog.ShouldRecordMessage(WindowActivationWatchdog.WmActivate)
            || !WindowActivationWatchdog.ShouldRecordMessage(WindowActivationWatchdog.WmEnterMenuLoop))
        {
            throw new InvalidOperationException("Activation, enable, and modal-loop messages must be diagnosed.");
        }

        const int wmPaint = 0x000F;
        const int wmKeyDown = 0x0100;
        const int wmMouseMove = 0x0200;
        if (WindowActivationWatchdog.ShouldRecordMessage(wmPaint)
            || WindowActivationWatchdog.ShouldRecordMessage(wmKeyDown)
            || WindowActivationWatchdog.ShouldRecordMessage(wmMouseMove))
        {
            throw new InvalidOperationException("High-frequency paint, key, and mouse-move messages must not be logged.");
        }
    }

    public static void SystemCommandTraceOmitsKeyAndPointerPayload()
    {
        var details = WindowActivationWatchdog.DescribeMessageParametersForTest(
            WindowActivationWatchdog.WmSysCommand,
            new IntPtr(0xF123),
            new IntPtr(unchecked((int)0x12345678)));

        if (!string.Equals(details, "command=0xF120", StringComparison.Ordinal)
            || details.Contains("12345678", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("System-command diagnostics must omit key and pointer payloads.");
        }
    }

    public static void DiagnosticsObserveLifecycleWithoutSuppressingExceptions()
    {
        var appCode = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\App.xaml.cs"));
        var mainWindowCode = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml.cs"));
        var requiredAppFragments = new[]
        {
            "ApplicationDiagnosticLogger.StartSession();",
            "DispatcherUnhandledException += OnDispatcherUnhandledException;",
            "AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;",
            "TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;",
            "ApplicationDiagnosticLogger.Shutdown();"
        };
        var requiredWindowFragments = new[]
        {
            "new WindowActivationWatchdog(",
            "windowActivationWatchdog.Start();",
            "WindowActivationWatchdog.RecordWindowMessage(window, message, wParam, lParam);",
            "windowActivationWatchdog?.Dispose();",
            "ApplicationDiagnosticLogger.BeginOperation(\"main-window.close\")"
        };

        if (requiredAppFragments.Any(fragment => !appCode.Contains(fragment, StringComparison.Ordinal))
            || requiredWindowFragments.Any(fragment => !mainWindowCode.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Application and main-window diagnostic lifecycle wiring is incomplete.");
        }

        if (appCode.Contains("e.Handled = true", StringComparison.Ordinal)
            || appCode.Contains("SetObserved()", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Diagnostics must observe exceptions without changing exception policy.");
        }
    }

    public static void NativeWindowSnapshotsDoNotRecordWindowTitles()
    {
        var watchdogCode = File.ReadAllText(
            FindRepositoryFile(@"src\Waffle.Browse.App\Diagnostics\WindowActivationWatchdog.cs"));
        var requiredFragments = new[]
        {
            "GetLastActivePopup(mainWindow)",
            "GetWindow(mainWindow, GwEnabledPopup)",
            "GetGUIThreadInfo(uiThreadId, ref guiThreadInfo)",
            "SendMessageTimeout(",
            "DescribeProcessWindows()"
        };

        if (requiredFragments.Any(fragment => !watchdogCode.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Window diagnostics must capture popup, modal-loop, and responsiveness state.");
        }

        if (watchdogCode.Contains("GetWindowText", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Window titles can contain private file names and must not be logged.");
        }
    }

    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not find repository file '{relativePath}'.");
    }
}
