using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Waffle.Browse.App.Diagnostics;
using Waffle.Browse.App.Settings;

namespace Waffle.Browse.App.Shell;

public sealed class ShellExplorerHost : HwndHost
{
    private static readonly Guid ExplorerBrowserClsid = new("71F96385-DDD6-48D3-A0C1-AE06E8B055FB");
    private static readonly Guid ShellViewIid = new("000214E3-0000-0000-C000-000000000046");
    private static readonly Guid FolderViewIid = new("CDE725B0-CCC9-4519-917E-325D72FAB4CE");
    private static readonly Guid FolderView2Iid = new("1AF3A467-214F-4298-908E-06B03E0B39F9");

    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int WmSize = 0x0005;
    private const int WmSetFocus = 0x0007;
    private const int WmEraseBackground = 0x0014;
    private const int WmControlColorStatic = 0x0138;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const int BrowserCoverFramesAfterHostShow = 4;
    private const uint SetWindowPositionNoActivate = 0x0010;
    private const uint SetWindowPositionShowWindow = 0x0040;
    private const uint SvgioSelection = 0x1;

    private IExplorerBrowser? browser;
    private ExplorerBrowserEvents? browserEvents;
    private readonly ShellNativeFocusManager nativeFocusManager = new();
    private readonly ShellViewActivationManager viewActivationManager = new();
    private readonly ShellFocusedItemSelectionManager focusedItemSelectionManager = new();
    private readonly NativeShellImeCompositionManager imeCompositionManager = new();
    private readonly NativeShellKeyboardWindowSubclass keyboardWindowSubclass;
    private uint browserEventsCookie;
    private IntPtr hostWindow;
    private IntPtr shellViewWindow;
    private IntPtr browserCoverWindow;
    private IntPtr browserCoverBrush;
    private string pendingPath;
    private UiTheme currentTheme = UiTheme.Light;
    private bool isInitialViewCreated;
    private bool isInitialNavigationComplete;
    private bool isBrowserRevealScheduled;
    private bool isBrowserVisible;
    private bool isBrowserCoverVisible;
    private bool isPresentationRequested = true;
    private bool resetTypeToSelectBeforeNextCharacter;
    private NativeImeState? lastImeState;
    private int browserRevealFramesRemaining;

    public ShellExplorerHost(string initialPath)
    {
        pendingPath = initialPath;
        keyboardWindowSubclass = new NativeShellKeyboardWindowSubclass(
            (window, message) => _ = SynchronizeNativeImeState(window, message));
    }

    public event EventHandler<string>? NavigationCompleted;

    public event EventHandler<string>? NavigationFailed;

    internal bool IsPresentationRequested => isPresentationRequested;

    public bool ContainsNativeFocus(IntPtr focusedWindow)
    {
        return ContainsNativeWindow(focusedWindow);
    }

    public bool ContainsNativeWindow(IntPtr window)
    {
        return nativeFocusManager.ContainsNativeWindow(hostWindow, window);
    }

    public bool FocusNativeWindow(IntPtr window)
    {
        return nativeFocusManager.FocusNativeWindow(hostWindow, window, shellViewWindow);
    }

    public bool ForwardNativeKeyboardInput(IntPtr window, MSG msg)
    {
        var targetWindow = ResolveNativeKeyboardTarget(window);
        if (!ContainsNativeWindow(targetWindow))
        {
            return false;
        }

        var virtualKey = unchecked((int)msg.wParam.ToInt64());
        if (TryTranslateBrowserAccelerator(targetWindow, msg))
        {
            return true;
        }

        if (virtualKey is NativeShellKeyboardInputClassifier.VkLeft
            or NativeShellKeyboardInputClassifier.VkUp
            or NativeShellKeyboardInputClassifier.VkRight
            or NativeShellKeyboardInputClassifier.VkDown
            or NativeShellKeyboardInputClassifier.VkDelete)
        {
            using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
                "shell.send-key-message",
                logTransitions: false,
                slowThresholdMilliseconds: 500);
            diagnosticOperation.Stage("send-message");
            SendMessage(targetWindow, msg.message, msg.wParam, msg.lParam);
            return true;
        }

        return false;
    }

    public bool SynchronizeNativeImeState(IntPtr window, MSG msg)
    {
        var targetWindow = ResolveNativeKeyboardTarget(window);
        if (!ContainsNativeWindow(targetWindow)
            || msg.message is not NativeShellKeyboardInputClassifier.WmKeyDown
                and not NativeShellKeyboardInputClassifier.WmSysKeyDown)
        {
            return false;
        }

        if (NativeShellKeyboardInputClassifier.IsImeModeTransition(msg.message, msg.wParam, msg.lParam))
        {
            resetTypeToSelectBeforeNextCharacter = true;
            return false;
        }

        var virtualKey = unchecked((int)msg.wParam.ToInt64());
        if (resetTypeToSelectBeforeNextCharacter
            && NativeShellKeyboardInputClassifier.IsTypeToSelectCharacter(virtualKey))
        {
            resetTypeToSelectBeforeNextCharacter = false;
            _ = imeCompositionManager.CancelActiveComposition(targetWindow);
            ResetNativeTypeToSelect(targetWindow, msg);
            return true;
        }

        if (!imeCompositionManager.TryGetState(targetWindow, out var imeState))
        {
            return false;
        }

        var stateChanged = lastImeState is { } previousState && previousState != imeState;
        lastImeState = imeState;
        ApplicationDiagnosticLogger.Write(
            "shell.ime-state",
            $"open={imeState.IsOpen};conversionMode={imeState.ConversionMode};changed={stateChanged}");
        if (!stateChanged)
        {
            return false;
        }

        _ = imeCompositionManager.CancelActiveComposition(targetWindow);
        ResetNativeTypeToSelect(targetWindow, msg);
        return true;
    }

    public bool ResetNativeTypeToSelect(IntPtr window)
    {
        var targetWindow = ResolveNativeKeyboardTarget(window);
        if (!ContainsNativeWindow(targetWindow))
        {
            return false;
        }

        _ = imeCompositionManager.CancelActiveComposition(targetWindow);
        ApplicationDiagnosticLogger.Write("shell.type-to-select-reset");
        ResetNativeTypeToSelect(targetWindow, new MSG());
        return true;
    }

    private void ResetNativeTypeToSelect(IntPtr targetWindow, MSG sourceMessage)
    {
        var cancelMessage = sourceMessage;
        cancelMessage.hwnd = targetWindow;
        cancelMessage.message = NativeShellKeyboardInputClassifier.WmKeyDown;
        cancelMessage.wParam = new IntPtr(NativeShellKeyboardInputClassifier.VkEscape);
        cancelMessage.lParam = IntPtr.Zero;
        if (!TryTranslateBrowserAccelerator(targetWindow, cancelMessage))
        {
            SendMessage(targetWindow, cancelMessage.message, cancelMessage.wParam, cancelMessage.lParam);
        }

    }

    private bool TryTranslateBrowserAccelerator(IntPtr targetWindow, MSG msg)
    {
        if (browser is null)
        {
            return false;
        }

        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.translate-accelerator",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        try
        {
            diagnosticOperation.Stage("query-input-object");
            if (browser is not IInputObject inputObject)
            {
                return false;
            }

            var translated = msg;
            translated.hwnd = targetWindow;
            diagnosticOperation.Stage("translate-accelerator");
            var result = inputObject.TranslateAcceleratorIO(ref translated);
            if (result < 0)
            {
                ApplicationDiagnosticLogger.Write(
                    "shell.com-failure",
                    $"operation=translate-accelerator;hresult=0x{result:X8}");
            }

            return result == 0;
        }
        catch (COMException ex)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
        catch (InvalidCastException ex)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
    }

    public bool SelectFocusedShellItem(ShellFocusedItemSelectionMode mode)
    {
        if (browser is null)
        {
            return false;
        }

        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.select-focused-item",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        object? viewObject = null;
        try
        {
            diagnosticOperation.Stage("get-current-view");
            var folderViewIid = FolderViewIid;
            browser.GetCurrentView(ref folderViewIid, out viewObject);
            if (viewObject is not IFolderView folderView)
            {
                return false;
            }

            diagnosticOperation.Stage("select-item");
            var selected = focusedItemSelectionManager.SelectFocusedItem(
                () => (folderView.GetFocusedItem(out var item), item),
                folderView.SelectItem,
                mode,
                () => (folderView.ItemCount(SvgioSelection, out var count), count));
            TraceSelectionState(folderView, mode, selected);
            return selected;
        }
        catch (COMException ex)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
        catch (InvalidCastException ex)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
        finally
        {
            diagnosticOperation.Stage("release-current-view");
            ReleaseComObject(viewObject);
        }
    }

    public bool ActivateShellViewWithFocus()
    {
        if (browser is null)
        {
            return false;
        }

        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.resolve-view-for-activation",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        object? viewObject = null;
        try
        {
            diagnosticOperation.Stage("get-current-view");
            var shellViewIid = ShellViewIid;
            browser.GetCurrentView(ref shellViewIid, out viewObject);
            diagnosticOperation.Stage("activate-view");
            return viewObject is IShellView shellView && ActivateShellViewWithFocus(shellView);
        }
        catch (COMException ex)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
        catch (InvalidCastException ex)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
        finally
        {
            diagnosticOperation.Stage("release-current-view");
            ReleaseComObject(viewObject);
        }
    }

    public void ApplyTheme(UiTheme nextTheme)
    {
        currentTheme = nextTheme;
        if (hostWindow != IntPtr.Zero)
        {
            _ = InvalidateRect(hostWindow, IntPtr.Zero, erase: true);
        }

        // ExplorerBrowser owns its native theme. Forcing DarkMode_Explorer on
        // DirectUIHWND hides the selected item highlight on current Windows.
    }

    internal void SetPresentationVisible(bool visible)
    {
        isPresentationRequested = visible;
        if (hostWindow == IntPtr.Zero)
        {
            return;
        }

        if (!visible)
        {
            _ = ShowWindow(hostWindow, SwHide);
            return;
        }

        SynchronizeBrowserBounds();
        if (isBrowserVisible)
        {
            _ = ShowWindow(hostWindow, SwShowNoActivate);
            return;
        }

        ScheduleBrowserReveal();
    }

    public void Navigate(string path)
    {
        pendingPath = path;
        if (browser is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!BrowseToPath(path))
        {
            NavigationFailed?.Invoke(this, path);
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation("explorer-browser.create");
        var initialBounds = GetInitialBrowserBounds();
        diagnosticOperation.Stage("create-host-window");
        hostWindow = CreateWindowEx(
            0,
            "static",
            string.Empty,
            // Keep the native browser hidden until its shell view has inherited
            // the process theme and completed its first navigation.
            WsChild | WsClipSiblings | WsClipChildren,
            0,
            0,
            initialBounds.Right,
            initialBounds.Bottom,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (hostWindow == IntPtr.Zero)
        {
            throw new InvalidOperationException("Could not create the Explorer host window.");
        }

        diagnosticOperation.Stage("create-browser-com-object");
        var createdBrowser = CreateExplorerBrowser();
        var bounds = GetHostClientBounds(initialBounds);
        var settings = new FolderSettings
        {
            ViewMode = (FolderViewMode)ShellFolderViewSettings.DetailsViewMode,
            Flags = (FolderFlags)ShellFolderViewSettings.InitialFlags
        };
        diagnosticOperation.Stage("initialize-browser");
        createdBrowser.Initialize(hostWindow, ref bounds, ref settings);
        browser = createdBrowser;
        diagnosticOperation.Stage("create-browser-cover");
        CreateBrowserCover(bounds);
        SynchronizeBrowserBounds();
        ApplyCurrentFolderViewFlags();
        browserEvents = new ExplorerBrowserEvents(OnBrowserNavigationCompleted, OnBrowserViewCreated);
        diagnosticOperation.Stage("advise-browser-events");
        browser.Advise(browserEvents, out browserEventsCookie);

        Dispatcher.BeginInvoke(() =>
        {
            // HwndHost can receive its first WPF layout before ExplorerBrowser is
            // initialized. Re-read the native client rectangle after layout so an
            // undersized initial view cannot expose the host's white background.
            SynchronizeBrowserBounds();
            if (browser is not null && !string.IsNullOrWhiteSpace(pendingPath))
            {
                var navigated = BrowseToPath(pendingPath);
                if (!navigated)
                {
                    NavigationFailed?.Invoke(this, pendingPath);
                }
            }
        }, DispatcherPriority.Loaded);

        diagnosticOperation.Complete();
        return new HandleRef(this, hostWindow);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation("explorer-browser.destroy");
        diagnosticOperation.Stage("stop-rendering");
        keyboardWindowSubclass.Dispose();
        System.Windows.Media.CompositionTarget.Rendering -= OnBrowserRevealFrame;
        isBrowserRevealScheduled = false;
        isBrowserVisible = false;
        isBrowserCoverVisible = false;
        shellViewWindow = IntPtr.Zero;
        if (browser is not null)
        {
            if (browserEventsCookie != 0)
            {
                diagnosticOperation.Stage("unadvise-browser-events");
                browser.Unadvise(browserEventsCookie);
                browserEventsCookie = 0;
            }

            diagnosticOperation.Stage("destroy-browser");
            browser.Destroy();
            diagnosticOperation.Stage("release-browser-com-object");
            Marshal.FinalReleaseComObject(browser);
            browser = null;
            browserEvents = null;
        }

        diagnosticOperation.Stage("destroy-native-windows");
        if (browserCoverWindow != IntPtr.Zero)
        {
            DestroyWindow(browserCoverWindow);
            browserCoverWindow = IntPtr.Zero;
        }

        if (browserCoverBrush != IntPtr.Zero)
        {
            _ = DeleteObject(browserCoverBrush);
            browserCoverBrush = IntPtr.Zero;
        }

        if (hostWindow != IntPtr.Zero)
        {
            DestroyWindow(hostWindow);
            hostWindow = IntPtr.Zero;
        }

        diagnosticOperation.Complete();
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (hwnd == hostWindow
            && msg == WmControlColorStatic
            && lParam == browserCoverWindow
            && browserCoverBrush != IntPtr.Zero)
        {
            _ = SetBackgroundColor(wParam, ResolveHostBackgroundColorRef());
            handled = true;
            return browserCoverBrush;
        }

        if (hwnd == hostWindow
            && msg == WmEraseBackground
            && PaintHostBackground(wParam))
        {
            handled = true;
            return new IntPtr(1);
        }

        if (hwnd == hostWindow && msg == WmSize)
        {
            SynchronizeBrowserBounds();
        }

        if (hwnd == hostWindow && msg == WmSetFocus && FocusShellViewWindow())
        {
            handled = true;
            return IntPtr.Zero;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private bool PaintHostBackground(IntPtr deviceContext)
    {
        if (deviceContext == IntPtr.Zero
            || hostWindow == IntPtr.Zero
            || !GetClientRect(hostWindow, out var bounds))
        {
            return false;
        }

        var color = ResolveHostBackgroundColorRef();
        var brush = CreateSolidBrush(color);
        if (brush == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return FillRect(deviceContext, ref bounds, brush) != 0;
        }
        finally
        {
            _ = DeleteObject(brush);
        }
    }

    private int ResolveHostBackgroundColorRef()
    {
        return currentTheme == UiTheme.Dark
            ? 0x00121617 // COLORREF for #171612
            : 0x00FFFFFF; // COLORREF for #FFFFFF
    }

    private void CreateBrowserCover(NativeRect bounds)
    {
        browserCoverBrush = CreateSolidBrush(ResolveHostBackgroundColorRef());
        browserCoverWindow = CreateWindowEx(
            0,
            "static",
            string.Empty,
            WsChild | WsVisible | WsClipSiblings,
            0,
            0,
            Math.Max(bounds.Right - bounds.Left, 1),
            Math.Max(bounds.Bottom - bounds.Top, 1),
            hostWindow,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (browserCoverWindow == IntPtr.Zero)
        {
            if (browserCoverBrush != IntPtr.Zero)
            {
                _ = DeleteObject(browserCoverBrush);
                browserCoverBrush = IntPtr.Zero;
            }

            throw new InvalidOperationException("Could not create the Explorer startup cover window.");
        }

        isBrowserCoverVisible = true;
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        return FocusShellViewWindow();
    }

    protected override bool HasFocusWithinCore()
    {
        return ContainsNativeFocus(GetFocus());
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        SynchronizeBrowserBounds();
    }

    private void SynchronizeBrowserBounds()
    {
        if (browser is null || hostWindow == IntPtr.Zero)
        {
            return;
        }

        var bounds = GetHostClientBounds(new NativeRect(0, 0, 1, 1));
        browser.SetRect(IntPtr.Zero, ref bounds);
        if (browserCoverWindow != IntPtr.Zero && isBrowserCoverVisible)
        {
            _ = SetWindowPos(
                browserCoverWindow,
                IntPtr.Zero,
                0,
                0,
                Math.Max(bounds.Right - bounds.Left, 1),
                Math.Max(bounds.Bottom - bounds.Top, 1),
                SetWindowPositionNoActivate | SetWindowPositionShowWindow);
        }
    }

    private NativeRect GetInitialBrowserBounds()
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        return new NativeRect(
            0,
            0,
            Math.Max((int)Math.Ceiling(ActualWidth * dpi.DpiScaleX), 1),
            Math.Max((int)Math.Ceiling(ActualHeight * dpi.DpiScaleY), 1));
    }

    private NativeRect GetHostClientBounds(NativeRect fallback)
    {
        if (hostWindow == IntPtr.Zero || !GetClientRect(hostWindow, out var bounds))
        {
            return fallback;
        }

        return new NativeRect(
            0,
            0,
            Math.Max(bounds.Right - bounds.Left, 1),
            Math.Max(bounds.Bottom - bounds.Top, 1));
    }

    private bool BrowseToPath(string path)
    {
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation("explorer-browser.browse");
        IntPtr pidl = IntPtr.Zero;
        try
        {
            diagnosticOperation.Stage("parse-display-name");
            SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out _);
            diagnosticOperation.Stage("browse-to-id-list");
            browser?.BrowseToIDList(pidl, 0);
            return true;
        }
        catch (Exception ex) when (IsRecoverableNavigationException(ex))
        {
            // Invalid, deleted, or inaccessible paths are normalized at restore time.
            diagnosticOperation.Fail(ex);
            return false;
        }
        finally
        {
            diagnosticOperation.Stage("free-pidl");
            if (pidl != IntPtr.Zero)
            {
                ILFree(pidl);
            }
        }
    }

    // PreserveSig = false maps well-known HRESULTs to specific exceptions, so a
    // missing folder (0x80070002/0x80070003) arrives as an IOException, not a COMException.
    internal static bool IsRecoverableNavigationException(Exception exception) =>
        exception is COMException or IOException or UnauthorizedAccessException;

    private static void ReleaseComObject(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance))
        {
            Marshal.FinalReleaseComObject(instance);
        }
    }

    private void OnBrowserNavigationCompleted(IntPtr pidl)
    {
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.navigation-completed");
        diagnosticOperation.Stage("apply-folder-settings");
        ApplyFolderSettings();
        diagnosticOperation.Stage("apply-folder-flags");
        ApplyCurrentFolderViewFlags();
        diagnosticOperation.Stage("activate-view");
        ActivateShellViewWithFocus();
        diagnosticOperation.Stage("schedule-reveal");
        isInitialNavigationComplete = true;
        ScheduleBrowserReveal();
        diagnosticOperation.Stage("resolve-path");
        var path = PathFromPidl(pidl);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        pendingPath = path;
        NavigationCompleted?.Invoke(this, path);
    }

    private void OnBrowserViewCreated(object view)
    {
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.view-created");
        diagnosticOperation.Stage("apply-folder-settings");
        ApplyFolderSettings();
        diagnosticOperation.Stage("apply-folder-flags");
        ApplyCurrentFolderViewFlags();
        diagnosticOperation.Stage("schedule-reveal");
        isInitialViewCreated = true;
        ScheduleBrowserReveal();
        if (view is IShellView shellView)
        {
            diagnosticOperation.Stage("capture-and-activate-view");
            CaptureShellViewWindow(shellView);
            ActivateShellViewWithFocus(shellView);
        }
    }

    private void ScheduleBrowserReveal()
    {
        if (!isPresentationRequested
            || isBrowserVisible
            || isBrowserRevealScheduled
            || !isInitialViewCreated
            || !isInitialNavigationComplete
            || hostWindow == IntPtr.Zero)
        {
            return;
        }

        // Let Explorer paint its light initialization frame behind a native
        // theme-colored cover, then remove only the cover after DWM has had
        // enough frames to compose the real themed view.
        _ = InvalidateRect(browserCoverWindow, IntPtr.Zero, erase: true);
        _ = UpdateWindow(browserCoverWindow);
        _ = ShowWindow(hostWindow, SwShowNoActivate);
        isBrowserVisible = true;
        browserRevealFramesRemaining = BrowserCoverFramesAfterHostShow;
        isBrowserRevealScheduled = true;
        System.Windows.Media.CompositionTarget.Rendering += OnBrowserRevealFrame;
    }

    private void OnBrowserRevealFrame(object? sender, EventArgs e)
    {
        browserRevealFramesRemaining--;
        if (browserRevealFramesRemaining > 0)
        {
            return;
        }

        System.Windows.Media.CompositionTarget.Rendering -= OnBrowserRevealFrame;
        isBrowserRevealScheduled = false;
        if (hostWindow == IntPtr.Zero || browserCoverWindow == IntPtr.Zero)
        {
            return;
        }

        _ = ShowWindow(browserCoverWindow, SwHide);
        isBrowserCoverVisible = false;
    }

    private bool ActivateShellViewWithFocus(IShellView shellView)
    {
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.activate-view",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        diagnosticOperation.Stage("capture-view-window");
        CaptureShellViewWindow(shellView);
        return viewActivationManager.ActivateWithFocus(state =>
        {
            diagnosticOperation.Stage($"ui-activate-{state}");
            try
            {
                var result = shellView.UIActivate(state);
                if (result < 0)
                {
                    ApplicationDiagnosticLogger.Write(
                        "shell.com-failure",
                        $"operation=ui-activate;state={state};hresult=0x{result:X8}");
                }

                return result;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                diagnosticOperation.Fail(ex, $"state={state}");
                throw;
            }
        });
    }

    private bool FocusShellViewWindow()
    {
        if (shellViewWindow == IntPtr.Zero && !ActivateShellViewWithFocus())
        {
            return false;
        }

        if (shellViewWindow == IntPtr.Zero)
        {
            return false;
        }

        var focused = nativeFocusManager.FocusNativeWindow(hostWindow, shellViewWindow);
        var activated = ActivateShellViewWithFocus();
        return focused || activated;
    }

    private IntPtr ResolveNativeKeyboardTarget(IntPtr window)
    {
        return window == hostWindow && shellViewWindow != IntPtr.Zero
            ? shellViewWindow
            : window;
    }

    private void CaptureShellViewWindow(IShellView shellView)
    {
        if (shellView.GetWindow(out var viewWindow) < 0
            || viewWindow == IntPtr.Zero
            || !ContainsNativeWindow(viewWindow))
        {
            return;
        }

        shellViewWindow = viewWindow;
        var subclassedWindowCount = keyboardWindowSubclass.AttachTree(viewWindow);
        ApplicationDiagnosticLogger.Write(
            "shell.ime-subclass-attached",
            $"windowCount={subclassedWindowCount}");
    }

    private void ApplyFolderSettings()
    {
        if (browser is null)
        {
            return;
        }

        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.apply-folder-settings",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        var settings = new FolderSettings
        {
            ViewMode = (FolderViewMode)ShellFolderViewSettings.DetailsViewMode,
            Flags = (FolderFlags)ShellFolderViewSettings.InitialFlags
        };
        try
        {
            diagnosticOperation.Stage("set-folder-settings");
            browser.SetFolderSettings(ref settings);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            diagnosticOperation.Fail(ex);
        }
    }

    private bool ApplyCurrentFolderViewFlags()
    {
        if (browser is null)
        {
            return false;
        }

        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "explorer-browser.apply-folder-flags",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        object? viewObject = null;
        try
        {
            diagnosticOperation.Stage("get-current-view");
            var folderView2Iid = FolderView2Iid;
            browser.GetCurrentView(ref folderView2Iid, out viewObject);
            if (viewObject is not IFolderView2 folderView)
            {
                return false;
            }

            diagnosticOperation.Stage("set-folder-flags");
            var result = folderView.SetCurrentFolderFlags(
                ShellFolderViewSettings.CurrentFolderFlagMask,
                ShellFolderViewSettings.CurrentFolderFlags);
            if (result < 0)
            {
                ApplicationDiagnosticLogger.Write(
                    "shell.com-failure",
                    $"operation=set-folder-flags;hresult=0x{result:X8}");
            }

            return result >= 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
        {
            diagnosticOperation.Fail(ex);
            return false;
        }
        finally
        {
            diagnosticOperation.Stage("release-current-view");
            ReleaseComObject(viewObject);
        }
    }

    private static void TraceSelectionState(IFolderView folderView, ShellFocusedItemSelectionMode mode, bool selected)
    {
        if (!FocusTraceLogger.IsEnabled)
        {
            return;
        }

        var selectionCountResult = folderView.ItemCount(SvgioSelection, out var selectionCount);
        var selectionMarkResult = folderView.GetSelectionMarkedItem(out var selectionMark);
        FocusTraceLogger.WriteLine(
            $"{DateTimeOffset.Now:O} stage=native-shell-selection-state mode={mode};selected={selected};" +
            $"selectionCountResult=0x{selectionCountResult:X8};selectionCount={selectionCount};" +
            $"selectionMarkResult=0x{selectionMarkResult:X8};selectionMark={selectionMark}");
    }

    private static string? PathFromPidl(IntPtr pidl)
    {
        var builder = new StringBuilder(260);
        return SHGetPathFromIDList(pidl, builder) ? builder.ToString() : null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr objectHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(
        IntPtr hwnd,
        IntPtr rect,
        [MarshalAs(UnmanagedType.Bool)] bool erase);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("gdi32.dll", EntryPoint = "SetBkColor")]
    private static extern int SetBackgroundColor(IntPtr hdc, int color);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDList(IntPtr pidl, StringBuilder pszPath);

    private static IExplorerBrowser CreateExplorerBrowser()
    {
        var explorerBrowserType = Type.GetTypeFromCLSID(ExplorerBrowserClsid, throwOnError: true)
            ?? throw new InvalidOperationException("ExplorerBrowser COM type was not found.");
        return (IExplorerBrowser)(Activator.CreateInstance(explorerBrowserType)
            ?? throw new InvalidOperationException("ExplorerBrowser COM object could not be created."));
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("DFD3B6B5-C10C-4BE9-85F6-A66969F402F6")]
    private interface IExplorerBrowser
    {
        void Initialize(IntPtr hwndParent, ref NativeRect prc, ref FolderSettings pfs);

        void Destroy();

        void SetRect(IntPtr phdwp, ref NativeRect rcBrowser);

        void SetPropertyBag([MarshalAs(UnmanagedType.LPWStr)] string pszPropertyBag);

        void SetEmptyText([MarshalAs(UnmanagedType.LPWStr)] string pszEmptyText);

        void SetFolderSettings(ref FolderSettings pfs);

        void Advise([MarshalAs(UnmanagedType.Interface)] IExplorerBrowserEvents psbe, out uint pdwCookie);

        void Unadvise(uint dwCookie);

        void SetOptions(ExplorerBrowserOptions dwFlag);

        void GetOptions(out ExplorerBrowserOptions pdwFlag);

        void BrowseToIDList(IntPtr pidl, uint uFlags);

        void BrowseToObject([MarshalAs(UnmanagedType.IUnknown)] object punk, uint uFlags);

        void FillFromObject([MarshalAs(UnmanagedType.IUnknown)] object punk, int dwFlags);

        void RemoveAll();

        void GetCurrentView(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("361BBDC7-E6EE-4E13-BE58-58E2240C810F")]
    private interface IExplorerBrowserEvents
    {
        [PreserveSig]
        int OnNavigationPending(IntPtr pidlFolder);

        [PreserveSig]
        int OnViewCreated([MarshalAs(UnmanagedType.IUnknown)] object psv);

        [PreserveSig]
        int OnNavigationComplete(IntPtr pidlFolder);

        [PreserveSig]
        int OnNavigationFailed(IntPtr pidlFolder);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ExplorerBrowserEvents : IExplorerBrowserEvents
    {
        private readonly Action<IntPtr> navigationCompleted;
        private readonly Action<object> viewCreated;

        public ExplorerBrowserEvents(Action<IntPtr> navigationCompleted, Action<object> viewCreated)
        {
            this.navigationCompleted = navigationCompleted;
            this.viewCreated = viewCreated;
        }

        public int OnNavigationPending(IntPtr pidlFolder)
        {
            return 0;
        }

        public int OnViewCreated(object psv)
        {
            viewCreated(psv);
            return 0;
        }

        public int OnNavigationComplete(IntPtr pidlFolder)
        {
            navigationCompleted(pidlFolder);
            return 0;
        }

        public int OnNavigationFailed(IntPtr pidlFolder)
        {
            return 0;
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("68284FAA-6A48-11D0-8C78-00C04FD918B4")]
    private interface IInputObject
    {
        [PreserveSig]
        int UIActivateIO([MarshalAs(UnmanagedType.Bool)] bool fActivate, ref MSG lpMsg);

        [PreserveSig]
        int HasFocusIO();

        [PreserveSig]
        int TranslateAcceleratorIO(ref MSG lpMsg);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    private interface IShellView
    {
        [PreserveSig]
        int GetWindow(out IntPtr phwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);

        [PreserveSig]
        int TranslateAccelerator(ref MSG pmsg);

        [PreserveSig]
        int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool fEnable);

        [PreserveSig]
        int UIActivate(ShellViewActivationState uState);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
    private interface IFolderView
    {
        [PreserveSig]
        int GetCurrentViewMode(out uint pViewMode);

        [PreserveSig]
        int SetCurrentViewMode(uint viewMode);

        [PreserveSig]
        int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

        [PreserveSig]
        int Item(int itemIndex, out IntPtr pidl);

        [PreserveSig]
        int ItemCount(uint flags, out int count);

        [PreserveSig]
        int Items(uint flags, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

        [PreserveSig]
        int GetSelectionMarkedItem(out int item);

        [PreserveSig]
        int GetFocusedItem(out int item);

        [PreserveSig]
        int GetItemPosition(IntPtr pidl, out NativePoint point);

        [PreserveSig]
        int GetSpacing(out NativePoint point);

        [PreserveSig]
        int GetDefaultSpacing(out NativePoint point);

        [PreserveSig]
        int GetAutoArrange();

        [PreserveSig]
        int SelectItem(int item, ShellViewSelectionFlags flags);

        [PreserveSig]
        int SelectAndPositionItems(uint count, IntPtr pidls, IntPtr points, ShellViewSelectionFlags flags);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("1AF3A467-214F-4298-908E-06B03E0B39F9")]
    private interface IFolderView2
    {
        [PreserveSig]
        int GetCurrentViewMode(out uint pViewMode);

        [PreserveSig]
        int SetCurrentViewMode(uint viewMode);

        [PreserveSig]
        int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

        [PreserveSig]
        int Item(int itemIndex, out IntPtr pidl);

        [PreserveSig]
        int ItemCount(uint flags, out int count);

        [PreserveSig]
        int Items(uint flags, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

        [PreserveSig]
        int GetSelectionMarkedItem(out int item);

        [PreserveSig]
        int GetFocusedItem(out int item);

        [PreserveSig]
        int GetItemPosition(IntPtr pidl, out NativePoint point);

        [PreserveSig]
        int GetSpacing(out NativePoint point);

        [PreserveSig]
        int GetDefaultSpacing(out NativePoint point);

        [PreserveSig]
        int GetAutoArrange();

        [PreserveSig]
        int SelectItem(int item, ShellViewSelectionFlags flags);

        [PreserveSig]
        int SelectAndPositionItems(uint count, IntPtr pidls, IntPtr points, ShellViewSelectionFlags flags);

        [PreserveSig]
        int SetGroupBy(ref PropertyKey key, [MarshalAs(UnmanagedType.Bool)] bool ascending);

        [PreserveSig]
        int GetGroupBy(out PropertyKey key, [MarshalAs(UnmanagedType.Bool)] out bool ascending);

        [PreserveSig]
        int SetViewProperty(IntPtr pidl, ref PropertyKey key, ref PropVariant propVariant);

        [PreserveSig]
        int GetViewProperty(IntPtr pidl, ref PropertyKey key, out PropVariant propVariant);

        [PreserveSig]
        int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string propertyList);

        [PreserveSig]
        int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string propertyList);

        [PreserveSig]
        int SetText(uint textType, [MarshalAs(UnmanagedType.LPWStr)] string text);

        [PreserveSig]
        int SetCurrentFolderFlags(uint mask, uint flags);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public NativeRect(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FolderSettings
    {
        public FolderViewMode ViewMode;
        public FolderFlags Flags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant : IDisposable
    {
        private ushort vt;
        private ushort reserved1;
        private ushort reserved2;
        private ushort reserved3;
        private IntPtr value;
        private IntPtr value2;

        public void Dispose()
        {
            if (value != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(value);
                value = IntPtr.Zero;
            }
        }
    }

    private enum FolderViewMode : uint
    {
        Details = ShellFolderViewSettings.DetailsViewMode
    }

    [Flags]
    private enum FolderFlags : uint
    {
        None = 0,
        FullRowSelect = ShellFolderViewSettings.FullRowSelect
    }

    [Flags]
    private enum ExplorerBrowserOptions : uint
    {
        None = 0,
    }

}
