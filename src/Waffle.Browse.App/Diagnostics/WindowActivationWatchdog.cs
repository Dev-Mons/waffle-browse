using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace Waffle.Browse.App.Diagnostics;

internal sealed class WindowActivationWatchdog : IDisposable
{
    internal const int WmActivate = 0x0006;
    internal const int WmSetFocus = 0x0007;
    internal const int WmKillFocus = 0x0008;
    internal const int WmEnable = 0x000A;
    internal const int WmShowWindow = 0x0018;
    internal const int WmActivateApp = 0x001C;
    internal const int WmCancelMode = 0x001F;
    internal const int WmMouseActivate = 0x0021;
    internal const int WmNcActivate = 0x0086;
    internal const int WmSysCommand = 0x0112;
    internal const int WmEnterIdle = 0x0121;
    internal const int WmEnterMenuLoop = 0x0211;
    internal const int WmExitMenuLoop = 0x0212;
    internal const int WmCaptureChanged = 0x0215;

    private const int WmNull = 0x0000;
    private const uint GwOwner = 4;
    private const uint GwEnabledPopup = 6;
    private const uint GaRootOwner = 3;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint GuiInMoveSize = 0x0002;
    private const uint GuiInMenuMode = 0x0004;
    private const uint GuiSystemMenuMode = 0x0008;
    private const uint GuiPopupMenuMode = 0x0010;
    private const int SmVirtualScreenX = 76;
    private const int SmVirtualScreenY = 77;
    private const int SmVirtualScreenWidth = 78;
    private const int SmVirtualScreenHeight = 79;
    private const double UiProbeStaleMilliseconds = 5000;
    private const double SuspiciousRepeatMilliseconds = 10000;

    private readonly IntPtr mainWindow;
    private readonly Dispatcher dispatcher;
    private readonly Func<string> managedStateProvider;
    private readonly uint uiThreadId;
    private Timer? timer;
    private string? lastSignature;
    private long lastUiBeatTimestamp;
    private long lastSuspiciousLogTimestamp;
    private int uiProbePending;
    private int callbackActive;
    private int started;
    private int disposed;
    private int missingWindowReported;
    private string managedWindowState = "pending";

    public WindowActivationWatchdog(
        IntPtr mainWindow,
        Dispatcher dispatcher,
        Func<string> managedStateProvider)
    {
        this.mainWindow = mainWindow;
        this.dispatcher = dispatcher;
        this.managedStateProvider = managedStateProvider;
        uiThreadId = GetWindowThreadProcessId(mainWindow, out _);
        lastUiBeatTimestamp = Stopwatch.GetTimestamp();
    }

    public void Start()
    {
        if (mainWindow == IntPtr.Zero
            || Interlocked.Exchange(ref started, 1) != 0
            || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        ApplicationDiagnosticLogger.Write(
            "window-watch.start",
            $"main={FormatHandle(mainWindow)};uiThread={uiThreadId}");
        timer = new Timer(
            Probe,
            null,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref timer, null)?.Dispose();
        ApplicationDiagnosticLogger.Write("window-watch.stop", $"main={FormatHandle(mainWindow)}");
    }

    public static void RecordWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam)
    {
        if (!ShouldRecordMessage(message))
        {
            return;
        }

        var foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out var foregroundProcessId);
        ApplicationDiagnosticLogger.Write(
            "window.message",
            $"message={MessageName(message)};hwnd={FormatHandle(window)};" +
            $"parameters={DescribeMessageParameters(message, wParam, lParam)};" +
            $"enabled={IsWindowEnabled(window)};visible={IsWindowVisible(window)};iconic={IsIconic(window)};" +
            $"foreground={FormatHandle(foreground)};foregroundPid={foregroundProcessId};" +
            $"lastPopup={FormatHandle(GetLastActivePopup(window))};" +
            $"enabledPopup={FormatHandle(GetWindow(window, GwEnabledPopup))};" +
            $"activeOperations={ApplicationDiagnosticLogger.DescribeActiveOperations()}");
    }

    internal static bool ShouldRecordMessage(int message) =>
        message is WmActivate
            or WmSetFocus
            or WmKillFocus
            or WmEnable
            or WmShowWindow
            or WmActivateApp
            or WmCancelMode
            or WmMouseActivate
            or WmNcActivate
            or WmSysCommand
            or WmEnterIdle
            or WmEnterMenuLoop
            or WmExitMenuLoop
            or WmCaptureChanged;

    internal static string DescribeMessageParametersForTest(int message, IntPtr wParam, IntPtr lParam) =>
        DescribeMessageParameters(message, wParam, lParam);

    private void Probe(object? state)
    {
        if (Volatile.Read(ref disposed) != 0
            || Interlocked.Exchange(ref callbackActive, 1) != 0)
        {
            return;
        }

        try
        {
            if (!IsWindow(mainWindow))
            {
                if (Interlocked.Exchange(ref missingWindowReported, 1) == 0)
                {
                    ApplicationDiagnosticLogger.Write(
                        "window-watch.main-destroyed",
                        $"main={FormatHandle(mainWindow)};activeOperations={ApplicationDiagnosticLogger.DescribeActiveOperations()}");
                }

                Interlocked.Exchange(ref timer, null)?.Dispose();
                return;
            }

            ScheduleUiProbe();
            CaptureWindowState();
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            ApplicationDiagnosticLogger.WriteException("window-watch.error", ex);
        }
        finally
        {
            Volatile.Write(ref callbackActive, 0);
        }
    }

    private void ScheduleUiProbe()
    {
        if (Interlocked.CompareExchange(ref uiProbePending, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(
                () =>
                {
                    try
                    {
                        Volatile.Write(ref managedWindowState, managedStateProvider());
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Volatile.Write(ref managedWindowState, $"unavailable({ex.GetType().Name})");
                    }

                    Volatile.Write(ref lastUiBeatTimestamp, Stopwatch.GetTimestamp());
                    Volatile.Write(ref uiProbePending, 0);
                },
                DispatcherPriority.Background);
        }
        catch (InvalidOperationException)
        {
            Volatile.Write(ref uiProbePending, 0);
        }
    }

    private void CaptureWindowState()
    {
        var now = Stopwatch.GetTimestamp();
        var uiProbeAgeMilliseconds = ElapsedMilliseconds(Volatile.Read(ref lastUiBeatTimestamp), now);
        var uiProbeStale = uiProbeAgeMilliseconds >= UiProbeStaleMilliseconds;
        var responsive = SendMessageTimeout(
                mainWindow,
                WmNull,
                IntPtr.Zero,
                IntPtr.Zero,
                SmtoBlock | SmtoAbortIfHung,
                500,
                out _) != IntPtr.Zero;
        var enabled = IsWindowEnabled(mainWindow);
        var visible = IsWindowVisible(mainWindow);
        var iconic = IsIconic(mainWindow);
        var foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out var foregroundProcessId);
        var lastPopup = GetLastActivePopup(mainWindow);
        var enabledPopup = GetWindow(mainWindow, GwEnabledPopup);

        var guiThreadInfo = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        var hasGuiThreadInfo = uiThreadId != 0 && GetGUIThreadInfo(uiThreadId, ref guiThreadInfo);
        var modalFlags = hasGuiThreadInfo
            && (guiThreadInfo.Flags & (GuiInMoveSize | GuiInMenuMode | GuiSystemMenuMode | GuiPopupMenuMode)) != 0;
        var hasCaptureOrMenu = hasGuiThreadInfo
            && (guiThreadInfo.Capture != IntPtr.Zero || guiThreadInfo.MenuOwner != IntPtr.Zero);
        var suspicious = !enabled || !responsive || uiProbeStale;

        var signature =
            $"{enabled}|{visible}|{iconic}|{responsive}|{uiProbeStale}|" +
            $"{FormatHandle(foreground)}|{FormatHandle(lastPopup)}|{FormatHandle(enabledPopup)}|" +
            $"{FormatHandle(guiThreadInfo.Active)}|{FormatHandle(guiThreadInfo.Focus)}|" +
            $"{modalFlags}|{hasCaptureOrMenu}|{Volatile.Read(ref managedWindowState)}";
        var stateChanged = !string.Equals(signature, lastSignature, StringComparison.Ordinal);
        var shouldRepeatSuspicious = suspicious
            && ElapsedMilliseconds(Volatile.Read(ref lastSuspiciousLogTimestamp), now) >= SuspiciousRepeatMilliseconds;
        if (!stateChanged && !shouldRepeatSuspicious)
        {
            return;
        }

        lastSignature = signature;
        if (suspicious)
        {
            Volatile.Write(ref lastSuspiciousLogTimestamp, now);
        }

        var details = new StringBuilder(768);
        details.Append("main=").Append(FormatHandle(mainWindow));
        details.Append(";responsive=").Append(responsive);
        details.Append(";uiProbeAgeMs=").Append(uiProbeAgeMilliseconds.ToString("F0"));
        details.Append(";enabled=").Append(enabled);
        details.Append(";visible=").Append(visible);
        details.Append(";iconic=").Append(iconic);
        details.Append(";foreground=").Append(FormatHandle(foreground));
        details.Append(";foregroundPid=").Append(foregroundProcessId);
        details.Append(";managed=").Append(Volatile.Read(ref managedWindowState));
        details.Append(";lastPopup=").Append(DescribeWindow(lastPopup));
        details.Append(";enabledPopup=").Append(DescribeWindow(enabledPopup));
        if (hasGuiThreadInfo)
        {
            details.Append(";guiFlags=0x").Append(guiThreadInfo.Flags.ToString("X"));
            details.Append(";active=").Append(FormatHandle(guiThreadInfo.Active));
            details.Append(";focus=").Append(FormatHandle(guiThreadInfo.Focus));
            details.Append(";capture=").Append(FormatHandle(guiThreadInfo.Capture));
            details.Append(";menuOwner=").Append(FormatHandle(guiThreadInfo.MenuOwner));
            details.Append(";moveSize=").Append(FormatHandle(guiThreadInfo.MoveSize));
        }

        details.Append(";activeOperations=").Append(ApplicationDiagnosticLogger.DescribeActiveOperations());
        ApplicationDiagnosticLogger.Write(suspicious ? "window-watch.suspicious" : "window-watch.state", details.ToString());

        if (suspicious)
        {
            ApplicationDiagnosticLogger.Write("window-watch.top-level-windows", DescribeProcessWindows());
        }
    }

    private static string DescribeProcessWindows()
    {
        var windows = new List<string>();
        EnumWindows((window, parameter) =>
        {
            GetWindowThreadProcessId(window, out var processId);
            if (processId == Environment.ProcessId && windows.Count < 32)
            {
                windows.Add(DescribeWindow(window));
            }

            return true;
        }, IntPtr.Zero);
        return windows.Count == 0 ? "windows=-" : "windows=" + string.Join('|', windows);
    }

    private static string DescribeWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindow(window))
        {
            return "-";
        }

        _ = GetWindowThreadProcessId(window, out var processId);
        var className = new StringBuilder(256);
        _ = GetClassName(window, className, className.Capacity);
        var hasRect = GetWindowRect(window, out var rect);
        var rectText = hasRect ? $"{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}" : "?";
        return $"{FormatHandle(window)}[{className}]" +
            $"(pid={processId},visible={IsWindowVisible(window)},enabled={IsWindowEnabled(window)}," +
            $"iconic={IsIconic(window)},owner={FormatHandle(GetWindow(window, GwOwner))}," +
            $"rootOwner={FormatHandle(GetAncestor(window, GaRootOwner))},rect={rectText}," +
            $"onScreen={hasRect && IntersectsVirtualScreen(rect)})";
    }

    private static bool IntersectsVirtualScreen(NativeRect rect)
    {
        var left = GetSystemMetrics(SmVirtualScreenX);
        var top = GetSystemMetrics(SmVirtualScreenY);
        var right = left + GetSystemMetrics(SmVirtualScreenWidth);
        var bottom = top + GetSystemMetrics(SmVirtualScreenHeight);
        return rect.Right > left && rect.Left < right && rect.Bottom > top && rect.Top < bottom;
    }

    private static string MessageName(int message) => message switch
    {
        WmActivate => "WM_ACTIVATE",
        WmSetFocus => "WM_SETFOCUS",
        WmKillFocus => "WM_KILLFOCUS",
        WmEnable => "WM_ENABLE",
        WmShowWindow => "WM_SHOWWINDOW",
        WmActivateApp => "WM_ACTIVATEAPP",
        WmCancelMode => "WM_CANCELMODE",
        WmMouseActivate => "WM_MOUSEACTIVATE",
        WmNcActivate => "WM_NCACTIVATE",
        WmSysCommand => "WM_SYSCOMMAND",
        WmEnterIdle => "WM_ENTERIDLE",
        WmEnterMenuLoop => "WM_ENTERMENULOOP",
        WmExitMenuLoop => "WM_EXITMENULOOP",
        WmCaptureChanged => "WM_CAPTURECHANGED",
        _ => "0x" + message.ToString("X4")
    };

    private static string DescribeMessageParameters(int message, IntPtr wParam, IntPtr lParam) =>
        message == WmSysCommand
            ? $"command=0x{(wParam.ToInt64() & 0xFFF0):X4}"
            : $"wParam={FormatHandle(wParam)},lParam={FormatHandle(lParam)}";

    private static string FormatHandle(IntPtr handle) => "0x" + handle.ToInt64().ToString("X");

    private static double ElapsedMilliseconds(long start, long end) =>
        start == 0 ? double.MaxValue : (end - start) * 1000d / Stopwatch.Frequency;

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maximumCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        uint flags,
        uint timeoutMilliseconds,
        out UIntPtr result);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public NativeRect CaretRect;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);
}
