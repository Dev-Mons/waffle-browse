using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Waffle.Browse.App.Diagnostics;
using Waffle.Browse.App.Controls;
using Waffle.Browse.App.Settings;
using Waffle.Browse.App.Search;
using Waffle.Browse.App.Shell;
using Waffle.Browse.App.Theming;
using Waffle.Browse.Core.Docking;
using Waffle.Browse.Core.Navigation;
using Waffle.Browse.Core.Persistence;
using Waffle.Browse.Core.Search;
using Waffle.Browse.Core.Search.Indexing;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Waffle.Browse.App;

public partial class MainWindow : Window
{
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSetFocus = 0x0007;
    private const int WmKillFocus = 0x0008;
    private const int WmEraseBackground = 0x0014;
    private const int WmMouseActivate = 0x0021;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMButtonDown = 0x0207;
    private const int WmMButtonUp = 0x0208;
    private const int WmXButtonUp = 0x020C;
    private const int VkBack = 0x08;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkLeft = 0x25;
    private const int VkUp = 0x26;
    private const int VkRight = 0x27;
    private const int VkDown = 0x28;
    private const int VkMenu = 0x12;
    private const int XButton1 = 0x0001;
    private const int XButton2 = 0x0002;

    private readonly DockLayoutService layoutService = new();
    private readonly DockDropTargetResolver dropTargetResolver = new();
    private readonly DockLayoutStore layoutStore;
    private readonly UiSettingsStore settingsStore;
    private readonly WaffleFileSearchProvider waffleFileSearchProvider;
    private readonly object fileIndexStatusDispatchGate = new();
    private readonly CancellationTokenSource indexCancellation = new();
    private CancellationTokenSource? activeFolderIndexCancellation;
    private DispatcherOperation? pendingFileIndexStatusUpdate;
    private readonly DispatcherTimer searchDebounceTimer;
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly WindowNativeThemeApplier windowNativeThemeApplier = new();
    private readonly NativeFocusEventTracer nativeFocusEventTracer = new();
    private readonly NativeShellSelectionGestureTracker nativeShellSelectionGestureTracker = new();
    private readonly string fallbackPath;
    private DockLayoutState layoutState;
    private UiSettings settings = new();
    private bool isApplyingSettingsToUi;
    private bool isUpdatingSearchBox;
    private bool shouldRestoreMaximized;
    private bool isImeTypeToSelectResetPending;
    private WindowState lastNonMinimizedWindowState = WindowState.Normal;
    private readonly Dictionary<Guid, ExplorerPanelControl> panelControlsById = [];
    private HwndSource? windowSource;
    private WindowActivationWatchdog? windowActivationWatchdog;

    public MainWindow()
    {
        fallbackPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appDataPath = ApplicationDataPath.Resolve();
        layoutStore = new DockLayoutStore(Path.Combine(appDataPath, "layout.json"));
        settingsStore = new UiSettingsStore(Path.Combine(appDataPath, "settings.json"));
        settings = settingsStore.Load();
        // Apply the saved palette before WPF creates the window visual tree.
        // Otherwise App.xaml's light defaults can be composed for one frame.
        AppThemeResources.Apply(Application.Current.Resources, settings.Theme);
        // UxTheme's process preference must be set before the first HWND exists.
        // Applying it from SourceInitialized is already too late for window chrome.
        windowNativeThemeApplier.Prepare(settings.Theme);
        layoutState = layoutService.CreateDefault(fallbackPath);
        waffleFileSearchProvider = new WaffleFileSearchProvider(
            new RecursiveFileIndexSource(),
            new JsonFileIndexStore(Path.Combine(appDataPath, "search-index-v4.json")),
            [],
            buildOnInitialize: false);

        InitializeComponent();
        statusTimer.Tick += OnStatusTimeout;
        Title = AppVersion.WindowTitle(Title);
        ApplySettingsToUi();
        RestoreWindowPlacement();
        StateChanged += OnWindowStateChanged;
        waffleFileSearchProvider.IndexStatusChanged += OnFileIndexStatusChanged;
        searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        searchDebounceTimer.Tick += OnSearchDebounceTick;

        FocusTraceLogger.StartSession();
        nativeFocusEventTracer.Start((window, objectId, childId) =>
            Dispatcher.BeginInvoke(
                () => TraceFocusSnapshot(
                    "win-event-object-focus",
                    ResolveNativePanelId(window),
                    window,
                    $"objectId={objectId};childId={childId}"),
                DispatcherPriority.Background));
        ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;
        InputMethod.Current.StateChanged += OnInputMethodStateChanged;
        ApplicationDiagnosticLogger.Write("main-window.constructed");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        using var operation = ApplicationDiagnosticLogger.BeginOperation("main-window.load");
        operation.Stage("load-layout");
        layoutState = layoutStore.LoadOrDefault(fallbackPath, Directory.Exists);
        operation.Stage("render-layout");
        RenderLayout();
        operation.Stage("update-ui");
        UpdateSearchBoxFromActiveTab();
        SetStatus("레이아웃을 복원했습니다.");
        UpdateFileIndexStatus();
        operation.Complete($"panelCount={panelControlsById.Count}");
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        using var operation = ApplicationDiagnosticLogger.BeginOperation("main-window.close");
        try
        {
            operation.Stage("save-window-placement");
            SaveWindowPlacement();
            // Stop presenting the HWND before native Explorer children are torn down.
            // Their destruction can otherwise expose a light system background.
            operation.Stage("hide-window");
            Hide();
            operation.Stage("detach-window-hooks");
            windowSource?.RemoveHook(OnWindowMessage);
            windowSource = null;
            nativeFocusEventTracer.Dispose();
            statusTimer.Stop();
            searchDebounceTimer.Stop();
            operation.Stage("dispose-panels", $"panelCount={panelControlsById.Count}");
            foreach (var panelControl in panelControlsById.Values)
            {
                panelControl.Dispose();
            }
            panelControlsById.Clear();
            operation.Stage("stop-indexer");
            indexCancellation.Cancel();
            activeFolderIndexCancellation?.Cancel();
            activeFolderIndexCancellation?.Dispose();
            waffleFileSearchProvider.IndexStatusChanged -= OnFileIndexStatusChanged;
            waffleFileSearchProvider.Dispose();
            indexCancellation.Dispose();
            operation.Stage("detach-application-events");
            ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
            InputMethod.Current.StateChanged -= OnInputMethodStateChanged;
            StateChanged -= OnWindowStateChanged;
            operation.Stage("save-state");
            SaveSettings();
            SaveLayout();
            operation.Complete();
        }
        catch (Exception ex)
        {
            operation.Fail(ex);
            throw;
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        ApplicationDiagnosticLogger.Write(
            "main-window.state-changed",
            $"state={WindowState};active={IsActive};enabled={IsEnabled};visible={IsVisible}");
        UpdateChromeMargin();
        if (WindowState != WindowState.Minimized)
        {
            lastNonMinimizedWindowState = WindowState;
        }
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        ApplicationDiagnosticLogger.Write(
            "main-window.activated",
            $"state={WindowState};enabled={IsEnabled};visible={IsVisible}");
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        ApplicationDiagnosticLogger.Write(
            "main-window.deactivated",
            $"state={WindowState};enabled={IsEnabled};visible={IsVisible}");
    }

    protected override void OnClosed(EventArgs e)
    {
        ApplicationDiagnosticLogger.Write("main-window.closed");
        windowActivationWatchdog?.Dispose();
        windowActivationWatchdog = null;
        base.OnClosed(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var windowHandle = new WindowInteropHelper(this).Handle;
        windowSource = HwndSource.FromHwnd(windowHandle);
        windowSource?.AddHook(OnWindowMessage);
        windowActivationWatchdog = new WindowActivationWatchdog(
            windowHandle,
            Dispatcher,
            () => $"active={IsActive},enabled={IsEnabled},visible={IsVisible}," +
                $"state={WindowState},ownedWindows={OwnedWindows.Count}");
        windowActivationWatchdog.Start();
        ApplicationDiagnosticLogger.Write(
            "main-window.source-initialized",
            $"hwnd=0x{windowHandle.ToInt64():X}");
        ApplyNativeWindowTheme(settings.Theme);

        if (!shouldRestoreMaximized)
        {
            return;
        }

        // The native window must first be created at the restored normal bounds.
        // Maximizing before this point makes Windows choose the primary monitor.
        lastNonMinimizedWindowState = WindowState.Maximized;
        WindowState = WindowState.Maximized;
        shouldRestoreMaximized = false;
    }

    private IntPtr OnWindowMessage(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        WindowActivationWatchdog.RecordWindowMessage(window, message, wParam, lParam);
        if (message == WmEraseBackground
            && PaintNativeWindowBackground(window, wParam))
        {
            handled = true;
            return new IntPtr(1);
        }

        return IntPtr.Zero;
    }

    private static bool PaintNativeWindowBackground(IntPtr window, IntPtr deviceContext)
    {
        if (window == IntPtr.Zero
            || deviceContext == IntPtr.Zero
            || !GetClientRect(window, out var bounds)
            || Application.Current.Resources[AppThemeResources.WindowBackgroundBrushKey]
                is not System.Windows.Media.SolidColorBrush backgroundBrush)
        {
            return false;
        }

        var color = backgroundBrush.Color;
        var colorRef = color.R | (color.G << 8) | (color.B << 16);
        var nativeBrush = CreateSolidBrush(colorRef);
        if (nativeBrush == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return FillRect(deviceContext, ref bounds, nativeBrush) != 0;
        }
        finally
        {
            _ = DeleteObject(nativeBrush);
        }
    }

    private void RestoreWindowPlacement()
    {
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        if (!WindowPlacementValidator.TryNormalize(settings.WindowPlacement, virtualScreen, out var bounds))
        {
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = bounds.Left;
        Top = bounds.Top;
        Width = Math.Max(MinWidth, bounds.Width);
        Height = Math.Max(MinHeight, bounds.Height);

        if (settings.WindowPlacement!.IsMaximized)
        {
            shouldRestoreMaximized = true;
        }
    }

    private void SaveWindowPlacement()
    {
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        if (bounds.IsEmpty
            || double.IsNaN(bounds.Left)
            || double.IsNaN(bounds.Top)
            || double.IsNaN(bounds.Width)
            || double.IsNaN(bounds.Height)
            || bounds.Width <= 0
            || bounds.Height <= 0)
        {
            return;
        }

        settings = settings with
        {
            WindowPlacement = new WindowPlacementSettings
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                IsMaximized = WindowState == WindowState.Maximized
                    || (WindowState == WindowState.Minimized
                        && lastNonMinimizedWindowState == WindowState.Maximized)
            }
        };
    }

    protected override void OnDpiChanged(System.Windows.DpiScale oldDpi, System.Windows.DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateChromeMargin();
    }

    private void UpdateChromeMargin()
    {
        if (WindowState != WindowState.Maximized)
        {
            WindowContent.Margin = default;
            return;
        }

        // Windows expands the maximized frame beyond the monitor work area.
        const int smCxSizeFrame = 32;
        const int smCxPaddedBorder = 92;
        var scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
        var dpi = (uint)Math.Round(96 * scale);
        var frame = GetSystemMetricsForDpi(smCxSizeFrame, dpi) + GetSystemMetricsForDpi(smCxPaddedBorder, dpi);
        WindowContent.Margin = new Thickness(frame / scale);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void OnLayoutButtonClick(object sender, RoutedEventArgs e)
    {
        LayoutButton.ContextMenu.PlacementTarget = LayoutButton;
        LayoutButton.ContextMenu.IsOpen = true;
    }

    private void OnOnePanelClick(object sender, RoutedEventArgs e)
    {
        ApplyLayout(layoutService.SetVisiblePanelCount(layoutState, 1), "단일 패널 레이아웃입니다.");
    }

    private void OnTwoColumnClick(object sender, RoutedEventArgs e)
    {
        ApplyLayout(layoutService.SetLayout(layoutState, DockLayoutKind.OneByTwo), "두 열 레이아웃입니다.");
    }

    private void OnTwoRowClick(object sender, RoutedEventArgs e)
    {
        ApplyLayout(layoutService.SetLayout(layoutState, DockLayoutKind.TwoByOne), "두 행 레이아웃입니다.");
    }

    private void OnThreePanelClick(object sender, RoutedEventArgs e)
    {
        ApplyLayout(layoutService.SetVisiblePanelCount(layoutState, 3), "세 패널 레이아웃입니다.");
    }

    private void OnFourPanelClick(object sender, RoutedEventArgs e)
    {
        ApplyLayout(layoutService.SetVisiblePanelCount(layoutState, 4), "네 패널 레이아웃입니다.");
    }

    private void OnThemeToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || isApplyingSettingsToUi)
        {
            return;
        }

        var theme = ResolveSelectedTheme();
        settings = settings with { Theme = theme };
        ApplyTheme(theme);
        SaveSettings();
        SetStatus(theme == UiTheme.Dark ? "다크 모드를 사용합니다." : "라이트 모드를 사용합니다.");
    }

    private void OnQuickSearchClick(object sender, RoutedEventArgs e)
    {
        searchDebounceTimer.Stop();
        RunQuickSearch();
    }

    private void OnQuickSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        RunQuickSearch();
        e.Handled = true;
    }

    private void OnQuickSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (isUpdatingSearchBox)
        {
            return;
        }

        searchDebounceTimer.Stop();
        if (string.IsNullOrWhiteSpace(QuickSearchBox.Text))
        {
            ClearActiveSearch();
            return;
        }

        searchDebounceTimer.Start();
    }

    private void OnSearchDebounceTick(object? sender, EventArgs e)
    {
        searchDebounceTimer.Stop();
        searchDebounceTimer.Stop();
        RunQuickSearch();
    }

    private void RunQuickSearch()
    {
        searchDebounceTimer.Stop();
        var text = QuickSearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            ClearActiveSearch();
            return;
        }

        var panelId = ActiveOrFirstVisiblePanelId();
        if (panelId is null)
        {
            SetStatus("검색할 수 있는 패널이 없습니다.");
            return;
        }

        var roots = ResolveCurrentPanelSearchRoots();
        if (roots.Count == 0)
        {
            SetStatus("검색할 수 있는 폴더가 열려 있지 않습니다.");
            return;
        }

        try
        {
            ApplyLayout(
                layoutService.NavigateToSearch(
                    layoutState,
                    panelId.Value,
                    new SearchQuery(text, SearchScope.CurrentFolder, 1000, roots[0])),
                "Search opened in current tab.");
        }
        catch (ArgumentException ex)
        {
            SetStatus(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void ClearActiveSearch()
    {
        if (ActiveOrFirstVisiblePanelId() is not { } panelId)
        {
            return;
        }

        var nextState = layoutService.ClearSearch(layoutState, panelId);
        if (ReferenceEquals(nextState, layoutState))
        {
            return;
        }

        ApplyLayout(nextState, "검색을 지웠습니다.");
    }

    private List<string> ResolveCurrentPanelSearchRoots()
    {
        var paths = ActiveOrFirstVisiblePanelId() is { } panelId
            ? new List<string?> { ResolveSearchRootPath(layoutState.FindPanel(panelId).ActiveTab) }
            : [];

        return paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ResolveSearchRootPath(TabState? tab)
    {
        return tab?.LocationKind == TabLocationKind.Search
            ? tab.SearchOriginPath
            : tab?.CurrentPath;
    }

    private void OnThreadFilterMessage(ref MSG msg, ref bool handled)
    {
        TraceFocusMessage("thread-filter", msg, handled);

        // While the native shell shows its inline rename (label-edit) box, leave the
        // keystrokes and clicks for Explorer to handle: forwarding keys to the shell view,
        // syncing selection, or restoring shell-view focus would move the caret to the
        // column headers, cancel the rename, or steal focus from the edit box. The one
        // exception is arrow keys, which WPF would otherwise consume for directional focus
        // navigation and yank focus out of the edit box; deliver those to the edit window
        // and mark them handled so they stay inside the rename.
        if (IsNativeShellRenameActive())
        {
            var renameKey = unchecked((int)msg.wParam.ToInt64());
            if (NativeShellRenameStateClassifier.ShouldRouteKeyToRenameEdit(msg.message, renameKey))
            {
                using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
                    "shell.rename-send-key-message",
                    logTransitions: false,
                    slowThresholdMilliseconds: 500);
                diagnosticOperation.Stage("send-message");
                SendMessage(GetFocus(), msg.message, msg.wParam, msg.lParam);
                handled = true;
            }

            return;
        }

        SynchronizeNativeShellImeState(msg);

        if (TryForwardNativeShellKeyboardInput(msg, ref handled))
        {
            return;
        }

        ActivatePanelFromNativeMessage(msg);
        ScheduleNativeShellSelectionSync(msg);

        if (handled || TryGetNavigationShortcut(msg) is not { } shortcut)
        {
            return;
        }

        if (shortcut == FolderNavigationShortcut.Backspace && IsTextEditingFocused())
        {
            return;
        }

        var panelId = ResolveShortcutPanelId(shortcut);
        if (panelId is null)
        {
            return;
        }

        NavigatePanel(
            panelId.Value,
            FolderNavigationShortcutMapper.ToAction(shortcut),
            "Navigation updated.");
        handled = true;
    }

    private void SynchronizeNativeShellImeState(MSG msg)
    {
        var focusedWindow = GetFocus();
        foreach (var control in panelControlsById.Values)
        {
            if (!control.ContainsNativeFocus(focusedWindow))
            {
                continue;
            }

            _ = control.SynchronizeNativeImeState(focusedWindow, msg);
            return;
        }
    }

    private void OnInputMethodStateChanged(object sender, InputMethodStateChangedEventArgs e)
    {
        if (!e.IsImeStateChanged || isImeTypeToSelectResetPending)
        {
            return;
        }

        isImeTypeToSelectResetPending = true;
        Dispatcher.BeginInvoke(ResetFocusedNativeTypeToSelectAfterImeChange, DispatcherPriority.Background);
    }

    private void ResetFocusedNativeTypeToSelectAfterImeChange()
    {
        try
        {
            if (!IsVisible || IsNativeShellRenameActive())
            {
                return;
            }

            var focusedWindow = GetFocus();
            foreach (var control in panelControlsById.Values)
            {
                if (!control.ContainsNativeFocus(focusedWindow))
                {
                    continue;
                }

                _ = control.ResetNativeTypeToSelect(focusedWindow);
                return;
            }
        }
        finally
        {
            // Keep the guard raised while the native cancellation runs because
            // cancelling composition may itself raise another IME state event.
            isImeTypeToSelectResetPending = false;
        }
    }

    private bool TryForwardNativeShellKeyboardInput(MSG msg, ref bool handled)
    {
        if (handled
            || NativeShellKeyboardInputClassifier.Resolve(msg.message, msg.wParam) != NativeShellKeyboardInputHandling.ForwardAndHandle)
        {
            return false;
        }

        var focusedWindow = GetFocus();
        foreach (var (panelId, control) in panelControlsById)
        {
            if (!control.ContainsNativeFocus(focusedWindow))
            {
                continue;
            }

            var targetWindow = control.ContainsNativeWindow(msg.hwnd) ? msg.hwnd : focusedWindow;
            if (!control.ForwardNativeKeyboardInput(targetWindow, msg))
            {
                continue;
            }

            if (!IsSelectionModifierPressed())
            {
                var selected = control.SelectFocusedShellItem(ShellFocusedItemSelectionMode.Keyboard);
                TraceFocusSnapshot(
                    "native-shell-focused-item-selected",
                    panelId,
                    targetWindow,
                    $"mode=keyboard;selected={selected}");
            }

            handled = true;
            TraceFocusSnapshot(
                "native-shell-key-forwarded",
                panelId,
                targetWindow,
                MessageName(msg.message));
            return true;
        }

        return false;
    }

    private void ScheduleNativeShellSelectionSync(MSG msg)
    {
        if (msg.message is not WmLButtonDown and not WmLButtonUp)
        {
            return;
        }

        if (IsSelectionModifierPressed())
        {
            nativeShellSelectionGestureTracker.Cancel();
            return;
        }

        foreach (var (panelId, control) in panelControlsById)
        {
            if (!control.ContainsNativeWindow(msg.hwnd))
            {
                continue;
            }

            if (!GetCursorPos(out var screenPoint))
            {
                nativeShellSelectionGestureTracker.Cancel();
                return;
            }

            if (msg.message == WmLButtonDown)
            {
                nativeShellSelectionGestureTracker.Begin(panelId, screenPoint.X, screenPoint.Y);
                return;
            }

            if (!nativeShellSelectionGestureTracker.Complete(
                    panelId,
                    screenPoint.X,
                    screenPoint.Y,
                    SystemParameters.MinimumHorizontalDragDistance,
                    SystemParameters.MinimumVerticalDragDistance))
            {
                return;
            }

            var targetWindow = msg.hwnd;
            Dispatcher.BeginInvoke(
                () => SelectFocusedShellItemAfterMessage(panelId, targetWindow, ShellFocusedItemSelectionMode.Mouse),
                DispatcherPriority.Background);
            return;
        }

        if (msg.message == WmLButtonUp)
        {
            nativeShellSelectionGestureTracker.Cancel();
        }
    }

    private void SelectFocusedShellItemAfterMessage(Guid panelId, IntPtr targetWindow, ShellFocusedItemSelectionMode mode)
    {
        if (!panelControlsById.TryGetValue(panelId, out var control)
            || !control.ContainsNativeWindow(targetWindow))
        {
            return;
        }

        var selected = control.SelectFocusedShellItem(mode);
        TraceFocusSnapshot(
            "native-shell-focused-item-selected",
            panelId,
            targetWindow,
            $"mode={mode};selected={selected}");
    }

    private void RenderLayout()
    {
        LayoutIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, layoutState.LayoutKind switch
        {
            DockLayoutKind.OneByTwo => "LayoutColumnTwoGeometry",
            DockLayoutKind.TwoByOne => "LayoutRowTwoGeometry",
            DockLayoutKind.ThreePanelPrimaryLeft => "LayoutColumnTwoSplitRightGeometry",
            DockLayoutKind.TwoByTwo => "LayoutCellFourGeometry",
            _ => "LayoutSingleGeometry"
        });


        foreach (var panelControl in panelControlsById.Values)
        {
            panelControl.Dispose();
        }
        panelControlsById.Clear();
        WorkspaceGrid.Children.Clear();
        WorkspaceGrid.RowDefinitions.Clear();
        WorkspaceGrid.ColumnDefinitions.Clear();

        if (layoutState.Grid is null || !CanRenderGrid(layoutState.Grid))
        {
            RenderPresetLayout();
            return;
        }

        WorkspaceGrid.RowDefinitions.Add(new RowDefinition());
        WorkspaceGrid.ColumnDefinitions.Add(new ColumnDefinition());
        var visiblePanels = layoutState.VisiblePanels.ToDictionary(panel => panel.Id);
        WorkspaceGrid.Children.Add(CreateGridElement(layoutState.Grid.Root, visiblePanels));
    }

    private void RenderPresetLayout()
    {
        foreach (var definition in CreateRows(layoutState.LayoutKind))
        {
            WorkspaceGrid.RowDefinitions.Add(definition);
        }

        foreach (var definition in CreateColumns(layoutState.LayoutKind))
        {
            WorkspaceGrid.ColumnDefinitions.Add(definition);
        }

        var visiblePanels = layoutState.VisiblePanels;
        for (var index = 0; index < visiblePanels.Count; index++)
        {
            var panel = visiblePanels[index];
            var control = CreatePanelControl(panel);

            var placement = GetPlacement(layoutState.LayoutKind, index);
            Grid.SetRow(control, placement.Row);
            Grid.SetColumn(control, placement.Column);
            Grid.SetRowSpan(control, placement.RowSpan);
            Grid.SetColumnSpan(control, placement.ColumnSpan);
            WorkspaceGrid.Children.Add(control);
        }
    }

    private ExplorerPanelControl CreatePanelControl(PanelState panel)
    {
        var control = new ExplorerPanelControl(panel, layoutState.ActivePanelId == panel.Id, waffleFileSearchProvider);
        panelControlsById[panel.Id] = control;
        control.NavigationRequested += OnPanelNavigationRequested;
        control.PathSubmitted += OnPanelPathSubmitted;
        control.ShellPathChanged += OnPanelShellPathChanged;
        control.ShellPathNavigationFailed += OnPanelShellPathNavigationFailed;
        control.TabAddRequested += OnTabAddRequested;
        control.TabCloseRequested += OnTabCloseRequested;
        control.TabOpenRequested += OnTabOpenRequested;
        control.TabSelected += OnTabSelected;
        control.PanelFocusRequested += OnPanelFocusRequested;
        control.TabMoveRequested += OnTabMoveRequested;
        control.TabDragCompleted += OnTabDragCompleted;
        control.SearchResultActionRequested += OnSearchResultActionRequested;
        control.SearchStatusChanged += OnSearchStatusChanged;
        control.ApplyTheme(settings.Theme);
        return control;
    }

    private FrameworkElement CreateGridElement(DockNode node, IReadOnlyDictionary<Guid, PanelState> visiblePanels)
    {
        return node switch
        {
            DockLeaf leaf when visiblePanels.TryGetValue(leaf.PanelId, out var panel) => CreatePanelControl(panel),
            DockSplit split => CreateSplitGrid(split, visiblePanels),
            _ => new Grid()
        };
    }

    private Grid CreateSplitGrid(DockSplit split, IReadOnlyDictionary<Guid, PanelState> visiblePanels)
    {
        var grid = new Grid();
        var first = CreateGridElement(split.First, visiblePanels);
        var second = CreateGridElement(split.Second, visiblePanels);
        var ratio = Math.Clamp(split.Ratio, 0.05, 0.95);

        if (split.Orientation == DockOrientation.Horizontal)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
            Grid.SetColumn(second, 1);
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ratio, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1 - ratio, GridUnitType.Star) });
            Grid.SetRow(second, 1);
        }

        grid.Children.Add(first);
        grid.Children.Add(second);
        return grid;
    }

    private bool CanRenderGrid(DockGridState grid)
    {
        var visiblePanelIds = layoutState.Panels.Where(panel => panel.IsVisible).Select(panel => panel.Id).ToHashSet();
        var gridPanelIds = new DockGridService().GetLeafPanelIds(grid);
        return gridPanelIds.Count == visiblePanelIds.Count
            && gridPanelIds.All(visiblePanelIds.Contains);
    }

    private FolderNavigationShortcut? TryGetNavigationShortcut(MSG msg)
    {
        if (msg.message == WmXButtonUp)
        {
            return HiWord(msg.wParam) switch
            {
                XButton1 => FolderNavigationShortcut.MouseBackButton,
                XButton2 => FolderNavigationShortcut.MouseForwardButton,
                _ => null
            };
        }

        if (msg.message is not WmKeyDown and not WmSysKeyDown)
        {
            return null;
        }

        var virtualKey = unchecked((int)msg.wParam.ToInt64());
        if (msg.message == WmKeyDown && virtualKey == VkBack)
        {
            return FolderNavigationShortcut.Backspace;
        }

        if (IsAltPressed())
        {
            return virtualKey switch
            {
                VkLeft => FolderNavigationShortcut.AltLeft,
                VkRight => FolderNavigationShortcut.AltRight,
                _ => null
            };
        }

        return null;
    }

    private Guid? ResolveShortcutPanelId(FolderNavigationShortcut shortcut)
    {
        return shortcut is FolderNavigationShortcut.MouseBackButton or FolderNavigationShortcut.MouseForwardButton
            ? ResolvePanelIdUnderMouse() ?? ResolveFocusedPanelId() ?? ActiveOrFirstVisiblePanelId()
            : ResolveFocusedPanelId() ?? ActiveOrFirstVisiblePanelId();
    }

    private Guid? ResolvePanelIdUnderMouse()
    {
        if (!GetCursorPos(out var screenPoint))
        {
            return null;
        }

        var workspacePoint = WorkspaceRoot.PointFromScreen(new Point(screenPoint.X, screenPoint.Y));
        var target = dropTargetResolver.Resolve(
            CreateDropTargets(),
            new DockPoint(workspacePoint.X, workspacePoint.Y));
        return target?.PanelId;
    }

    private Guid? ResolveFocusedPanelId()
    {
        foreach (var (panelId, control) in panelControlsById)
        {
            if (control.IsKeyboardFocusWithin || control.ContainsNativeFocus(GetFocus()))
            {
                return panelId;
            }
        }

        return null;
    }

    private void ActivatePanelFromNativeMessage(MSG msg)
    {
        if (NativeShellActivationClassifier.Resolve(msg.message) != NativeShellActivationTiming.ActivatePanelThenRestoreFocus)
        {
            return;
        }

        foreach (var (panelId, control) in panelControlsById)
        {
            if (control.ContainsNativeWindow(msg.hwnd))
            {
                var targetWindow = msg.hwnd;
                TraceFocusSnapshot("native-shell-activation-scheduled", panelId, targetWindow, MessageName(msg.message));
                Dispatcher.BeginInvoke(
                    () => ActivatePanelAndRestoreNativeShellFocusAfterMessage(panelId, targetWindow),
                    DispatcherPriority.Background);
                return;
            }
        }
    }

    private void ActivatePanelAndRestoreNativeShellFocusAfterMessage(Guid panelId, IntPtr targetWindow)
    {
        if (panelControlsById.TryGetValue(panelId, out var control)
            && control.ContainsNativeWindow(targetWindow))
        {
            TraceFocusSnapshot("native-shell-restore-before", panelId, targetWindow, null);
            ActivatePanel(panelId);
            var focusedNativeWindow = control.FocusNativeWindow(targetWindow);
            var activatedShellView = control.ActivateShellViewWithFocus();
            TraceFocusSnapshot(
                "native-shell-restore-after",
                panelId,
                targetWindow,
                $"focusNativeWindow={focusedNativeWindow};activateShellView={activatedShellView}");
        }
    }

    private void TraceFocusMessage(string stage, MSG msg, bool handled)
    {
        if (!FocusTraceLogger.IsEnabled)
        {
            return;
        }

        var currentFocus = GetFocus();
        var messagePanelId = ResolveNativePanelId(msg.hwnd);
        var focusPanelId = ResolveNativePanelId(currentFocus);
        if (!ShouldTraceFocusMessage(msg, messagePanelId, focusPanelId))
        {
            return;
        }

        FocusTraceLogger.Write(new FocusTraceEntry(
            DateTimeOffset.Now,
            stage,
            MessageName(msg.message),
            msg.message,
            msg.hwnd,
            WindowClassName(msg.hwnd),
            msg.wParam,
            currentFocus,
            WindowClassName(currentFocus),
            DescribeWpfFocus(),
            messagePanelId,
            focusPanelId,
            handled,
            null));
    }

    private void TraceFocusSnapshot(string stage, Guid? panelId, IntPtr relatedWindow, string? details)
    {
        if (!FocusTraceLogger.IsEnabled)
        {
            return;
        }

        var currentFocus = GetFocus();
        FocusTraceLogger.Write(new FocusTraceEntry(
            DateTimeOffset.Now,
            stage,
            "SNAPSHOT",
            0,
            relatedWindow,
            WindowClassName(relatedWindow),
            IntPtr.Zero,
            currentFocus,
            WindowClassName(currentFocus),
            DescribeWpfFocus(),
            panelId ?? ResolveNativePanelId(relatedWindow),
            ResolveNativePanelId(currentFocus),
            false,
            details));
    }

    private Guid? ResolveNativePanelId(IntPtr window)
    {
        foreach (var (panelId, control) in panelControlsById)
        {
            if (control.ContainsNativeWindow(window))
            {
                return panelId;
            }
        }

        return null;
    }

    private static bool ShouldTraceFocusMessage(MSG msg, Guid? messagePanelId, Guid? focusPanelId)
    {
        if (msg.message is WmSetFocus or WmKillFocus)
        {
            return true;
        }

        if (IsTraceKeyMessage(msg))
        {
            return true;
        }

        var isTraceMouseMessage = msg.message is WmMouseActivate
                or WmLButtonDown
                or WmLButtonUp
                or WmRButtonDown
                or WmRButtonUp
                or WmMButtonDown
                or WmMButtonUp
                or WmXButtonUp;

        return isTraceMouseMessage && (messagePanelId is not null || focusPanelId is not null);
    }

    private static bool IsTraceKeyMessage(MSG msg)
    {
        if (msg.message is not WmKeyDown and not WmSysKeyDown)
        {
            return false;
        }

        var virtualKey = unchecked((int)msg.wParam.ToInt64());
        return virtualKey is VkBack or VkLeft or VkUp or VkRight or VkDown;
    }

    private static string MessageName(int message)
    {
        return message switch
        {
            WmSetFocus => "WM_SETFOCUS",
            WmKillFocus => "WM_KILLFOCUS",
            WmMouseActivate => "WM_MOUSEACTIVATE",
            WmKeyDown => "WM_KEYDOWN",
            WmSysKeyDown => "WM_SYSKEYDOWN",
            WmLButtonDown => "WM_LBUTTONDOWN",
            WmLButtonUp => "WM_LBUTTONUP",
            WmRButtonDown => "WM_RBUTTONDOWN",
            WmRButtonUp => "WM_RBUTTONUP",
            WmMButtonDown => "WM_MBUTTONDOWN",
            WmMButtonUp => "WM_MBUTTONUP",
            WmXButtonUp => "WM_XBUTTONUP",
            _ => "0x" + message.ToString("X4")
        };
    }

    private static string DescribeWpfFocus()
    {
        return Keyboard.FocusedElement switch
        {
            null => "-",
            FrameworkElement { Name.Length: > 0 } element => $"{element.GetType().Name}#{element.Name}",
            FrameworkElement element => element.GetType().Name,
            var element => element.GetType().Name
        };
    }

    private static string WindowClassName(IntPtr window)
    {
        if (window == IntPtr.Zero)
        {
            return "-";
        }

        var builder = new StringBuilder(256);
        var length = GetClassName(window, builder, builder.Capacity);
        return length > 0 ? builder.ToString() : "?";
    }

    private Guid? ActiveOrFirstVisiblePanelId()
    {
        return layoutState.ActivePanelId ?? layoutState.VisiblePanels.FirstOrDefault()?.Id;
    }

    private static FolderNavigationAction ToFolderNavigationAction(PanelNavigation navigation)
    {
        return navigation switch
        {
            PanelNavigation.Back => FolderNavigationAction.Back,
            PanelNavigation.Forward => FolderNavigationAction.Forward,
            PanelNavigation.Up => FolderNavigationAction.Up,
            _ => FolderNavigationAction.Back
        };
    }

    private static bool IsTextEditingFocused()
    {
        return Keyboard.FocusedElement is TextBoxBase or PasswordBox;
    }

    private bool IsNativeShellRenameActive()
    {
        var focused = GetFocus();
        if (focused == IntPtr.Zero)
        {
            return false;
        }

        var belongsToShellPanel = panelControlsById.Values.Any(control => control.ContainsNativeWindow(focused));
        return NativeShellRenameStateClassifier.IsInlineRenameActive(WindowClassName(focused), belongsToShellPanel);
    }

    private static bool IsAltPressed()
    {
        return (GetKeyState(VkMenu) & 0x8000) != 0;
    }

    private static bool IsSelectionModifierPressed()
    {
        return (GetKeyState(VkShift) & 0x8000) != 0
            || (GetKeyState(VkControl) & 0x8000) != 0;
    }

    private static int HiWord(IntPtr value)
    {
        return (int)((value.ToInt64() >> 16) & 0xFFFF);
    }

    private void OnPanelNavigationRequested(object? sender, PanelNavigationRequestedEventArgs e)
    {
        NavigatePanel(e.PanelId, ToFolderNavigationAction(e.Navigation), "Navigation updated.");
    }

    private void NavigatePanel(Guid panelId, FolderNavigationAction action, string status)
    {
        var next = action switch
        {
            FolderNavigationAction.Back => layoutService.NavigateBack(layoutState, panelId),
            FolderNavigationAction.Forward => layoutService.NavigateForward(layoutState, panelId),
            FolderNavigationAction.Up => layoutService.NavigateUp(layoutState, panelId),
            _ => layoutState
        };

        ApplyLayout(next, status);
    }

    private void OnPanelPathSubmitted(object? sender, PanelPathSubmittedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Path))
        {
            SetStatus("경로가 비어 있습니다.");
            return;
        }

        ApplyLayout(layoutService.NavigateTo(layoutState, e.PanelId, e.Path), "경로를 변경했습니다.");
    }

    private void OnPanelShellPathChanged(object? sender, PanelPathSubmittedEventArgs e)
    {
        var currentPath = layoutState.FindPanel(e.PanelId).ActiveTab?.CurrentPath;
        if (string.Equals(currentPath, e.Path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ApplyState(layoutService.NavigateTo(layoutState, e.PanelId, e.Path), "Shell path updated.");
    }

    private void OnPanelShellPathNavigationFailed(object? sender, PanelPathSubmittedEventArgs e)
    {
        var tab = layoutState.FindPanel(e.PanelId).ActiveTab;
        if (tab is null)
        {
            SetStatus("폴더로 이동하지 못했습니다.");
            return;
        }

        if (!string.Equals(tab.CurrentPath, e.Path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SetStatus("폴더로 이동하지 못했습니다.");
    }

    private void OnTabAddRequested(object? sender, PanelTabRequestedEventArgs e)
    {
        var panel = layoutState.FindPanel(e.PanelId);
        var path = panel.ActiveTab is { LocationKind: TabLocationKind.Search } searchTab
            ? searchTab.SearchOriginPath ?? fallbackPath
            : panel.ActiveTab?.CurrentPath ?? fallbackPath;
        ApplyLayout(layoutService.AddTab(layoutState, e.PanelId, path), "새 탭을 추가했습니다.");
    }

    private void OnTabCloseRequested(object? sender, PanelTabRequestedEventArgs e)
    {
        ApplyLayout(layoutService.CloseTab(layoutState, e.PanelId, e.TabId), "탭을 닫았습니다.");
    }

    private void OnTabOpenRequested(object? sender, PanelTabRequestedEventArgs e)
    {
        var panel = layoutState.FindPanel(e.PanelId);
        var tab = panel.Tabs.FirstOrDefault(item => item.Id == e.TabId);
        if (tab is null || string.IsNullOrWhiteSpace(tab.CurrentPath))
        {
            SetStatus("탭 경로가 비어 있습니다.");
            return;
        }

        var openPath = tab.LocationKind == TabLocationKind.Search
            ? tab.SearchOriginPath
            : tab.CurrentPath;
        if (string.IsNullOrWhiteSpace(openPath))
        {
            SetStatus("탭 경로가 비어 있습니다.");
            return;
        }

        try
        {
            OpenFolderInExplorer(openPath);
            SetStatus("탭 폴더를 열었습니다.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            SetStatus($"폴더를 열 수 없습니다: {ex.Message}");
        }
    }

    private void OnTabSelected(object? sender, PanelTabRequestedEventArgs e)
    {
        TraceFocusSnapshot("tab-selected", e.PanelId, IntPtr.Zero, $"tabId={e.TabId:N}");
        var panel = layoutState.FindPanel(e.PanelId);
        var updatedPanel = panel with { ActiveTabId = e.TabId };
        var nextState = layoutState with
        {
            ActivePanelId = e.PanelId,
            Panels = layoutState.Panels.Select(item => item.Id == e.PanelId ? updatedPanel : item).ToList()
        };
        ApplyState(nextState, null);
    }

    private void OnSearchResultActionRequested(object? sender, SearchResultActionRequestedEventArgs e)
    {
        if (sender is not ExplorerPanelControl control)
        {
            return;
        }

        var item = e.Item;
        if (e.Action == SearchResultAction.OpenLocation)
        {
            if (!Directory.Exists(item.ParentPath))
            {
                SetStatus("결과의 위치가 더 이상 존재하지 않습니다.");
                return;
            }

            ApplyLayout(layoutService.NavigateTo(layoutState, control.Panel.Id, item.ParentPath), "결과 위치를 열었습니다.");
            return;
        }

        if (item.Kind == SearchItemKind.Folder)
        {
            if (!Directory.Exists(item.FullPath))
            {
                SetStatus("폴더가 더 이상 존재하지 않습니다.");
                return;
            }

            ApplyLayout(layoutService.NavigateTo(layoutState, control.Panel.Id, item.FullPath), "폴더를 열었습니다.");
            return;
        }

        if (!File.Exists(item.FullPath))
        {
            SetStatus("파일이 더 이상 존재하지 않습니다.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            SetStatus("파일을 열었습니다.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetStatus($"파일을 열 수 없습니다: {ex.Message}");
        }
    }

    private void OnSearchStatusChanged(object? sender, string e) => SetStatus(e);

    private void OnPanelFocusRequested(object? sender, PanelFocusRequestedEventArgs e)
    {
        TraceFocusSnapshot("panel-focus-requested", e.PanelId, IntPtr.Zero, null);
        ActivatePanel(e.PanelId);
    }

    private void ActivatePanel(Guid panelId)
    {
        TraceFocusSnapshot("activate-panel", panelId, IntPtr.Zero, null);
        var nextState = layoutService.ActivatePanel(layoutState, panelId);
        if (ReferenceEquals(nextState, layoutState))
        {
            return;
        }

        ApplyState(nextState, null);
    }

    private void OnTabMoveRequested(object? sender, TabMoveRequestedEventArgs e)
    {
        var result = layoutService.MoveTab(
            layoutState,
            e.Payload.SourcePanelId,
            e.Payload.TabId,
            e.TargetPanelId,
            e.TargetIndex);
        if (!result.Accepted)
        {
            SetStatus(result.Reason ?? "탭 위치를 이동할 수 없습니다.");
            return;
        }

        ApplyLayout(result.State, "탭 위치를 이동했습니다.");
    }

    private void OnTabDragCompleted(object? sender, EventArgs e)
    {
        foreach (var panel in panelControlsById.Values)
        {
            panel.ClearTabDragFeedback();
        }
    }

    private IEnumerable<DockDropTarget> CreateDropTargets()
    {
        foreach (var (panelId, control) in panelControlsById)
        {
            if (control.ActualWidth <= 0 || control.ActualHeight <= 0)
            {
                continue;
            }

            var topLeft = control.TranslatePoint(new Point(0, 0), WorkspaceRoot);
            yield return new DockDropTarget(
                panelId,
                new DockRect(topLeft.X, topLeft.Y, control.ActualWidth, control.ActualHeight));
        }
    }

    private void ApplySettingsToUi()
    {
        isApplyingSettingsToUi = true;
        try
        {
            ApplyTheme(settings.Theme);
            DarkModeToggle.IsChecked = settings.Theme == UiTheme.Dark;
        }
        finally
        {
            isApplyingSettingsToUi = false;
        }
    }

    private void SaveSettings()
    {
        settings = settings with
        {
            Theme = ResolveSelectedTheme()
        };

        try
        {
            settingsStore.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"설정을 저장할 수 없습니다: {ex.Message}");
        }
    }

    private void ApplyLayout(DockLayoutState nextState, string status)
    {
        ApplyState(nextState, status);
    }

    private void ApplyState(DockLayoutState nextState, string? status)
    {
        var previousState = layoutState;
        var shouldStopFolderIndexing = HasVisibleSearch(previousState) && !HasVisibleSearch(nextState);
        layoutState = nextState;
        SaveLayout();

        if (DockLayoutRenderInvalidation.RequiresLayoutRender(previousState, nextState))
        {
            RenderLayout();
        }
        else
        {
            RefreshVisiblePanelControls();
        }

        UpdateSearchBoxFromActiveTab();
        if (shouldStopFolderIndexing)
        {
            StopActiveFolderIndexing();
        }
        else if (ResolveVisibleSearchRoot(nextState) is { } searchRoot)
        {
            _ = EnsureFolderIndexedAsync(searchRoot);
        }

        if (status is not null)
        {
            SetStatus(status);
        }
    }

    private void UpdateSearchBoxFromActiveTab()
    {
        var activeTab = ActiveOrFirstVisiblePanelId() is { } panelId
            ? layoutState.FindPanel(panelId).ActiveTab
            : null;
        var text = activeTab is { LocationKind: TabLocationKind.Search }
            ? activeTab.SearchQuery ?? string.Empty
            : string.Empty;

        // The query is stored trimmed, so "abc " in the box and "abc" in the tab are the
        // same search. Overwriting here would drop the trailing space the user just typed
        // and reset the caret to 0 mid-typing.
        if (string.Equals(QuickSearchBox.Text.Trim(), text, StringComparison.Ordinal))
        {
            return;
        }

        isUpdatingSearchBox = true;
        try
        {
            QuickSearchBox.Text = text;
            // Assigning Text resets the caret to the start; keep it at the end.
            QuickSearchBox.CaretIndex = text.Length;
        }
        finally
        {
            isUpdatingSearchBox = false;
        }
    }

    private void RefreshVisiblePanelControls()
    {
        foreach (var panel in layoutState.VisiblePanels)
        {
            if (panelControlsById.TryGetValue(panel.Id, out var control))
            {
                control.UpdatePanel(panel, layoutState.ActivePanelId == panel.Id);
            }
        }
    }

    private void SaveLayout()
    {
        try
        {
            layoutStore.Save(layoutState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"레이아웃을 저장할 수 없습니다: {ex.Message}");
        }
    }

    private void SetStatus(string message)
    {
        statusTimer.Stop();
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
        statusTimer.Start();
    }

    private void OnStatusTimeout(object? sender, EventArgs e)
    {
        statusTimer.Stop();
        StatusText.Visibility = Visibility.Collapsed;
    }

    private async void OnQuickSearchGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var root = ResolveCurrentPanelSearchRoots().FirstOrDefault();
        if (root is null)
        {
            SetStatus("색인할 수 있는 폴더가 현재 탭에 열려 있지 않습니다.");
            return;
        }

        await EnsureFolderIndexedAsync(root);
    }

    private async Task EnsureFolderIndexedAsync(string root)
    {
        if (waffleFileSearchProvider.IndexRoots.Count == 1
            && string.Equals(waffleFileSearchProvider.IndexRoots[0], root, StringComparison.OrdinalIgnoreCase)
            && waffleFileSearchProvider.State.BuildState is FileIndexBuildState.Ready or FileIndexBuildState.Rebuilding)
        {
            return;
        }

        activeFolderIndexCancellation?.Cancel();
        activeFolderIndexCancellation?.Dispose();
        activeFolderIndexCancellation = CancellationTokenSource.CreateLinkedTokenSource(indexCancellation.Token);
        var cancellationToken = activeFolderIndexCancellation.Token;

        try
        {
            SetStatus($"현재 탭 폴더를 색인합니다: {root}");
            await waffleFileSearchProvider.IndexFolderAsync(root, cancellationToken);
            var status = await waffleFileSearchProvider.CheckStatusAsync(cancellationToken);
            SetStatus(status.Message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            SetStatus($"현재 폴더 색인을 준비하지 못했습니다: {ex.Message}");
        }
    }

    private void StopActiveFolderIndexing()
    {
        var cancellation = activeFolderIndexCancellation;
        activeFolderIndexCancellation = null;
        cancellation?.Cancel();
        waffleFileSearchProvider.StopIndexing();
        cancellation?.Dispose();
    }

    private static bool HasVisibleSearch(DockLayoutState state) =>
        state.VisiblePanels.Any(panel => panel.ActiveTab?.LocationKind == TabLocationKind.Search);

    private static string? ResolveVisibleSearchRoot(DockLayoutState state) =>
        state.VisiblePanels
            .Select(panel => panel.ActiveTab)
            .Where(tab => tab?.LocationKind == TabLocationKind.Search)
            .Select(tab => tab!.SearchRoots.FirstOrDefault() ?? tab.SearchOriginPath)
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path));

    private void OnFileIndexStatusChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            lock (fileIndexStatusDispatchGate)
            {
                if (pendingFileIndexStatusUpdate?.Status == DispatcherOperationStatus.Pending)
                {
                    return;
                }

                pendingFileIndexStatusUpdate = Dispatcher.BeginInvoke(
                    () =>
                    {
                        lock (fileIndexStatusDispatchGate)
                        {
                            pendingFileIndexStatusUpdate = null;
                        }

                        UpdateFileIndexStatus();
                    },
                    DispatcherPriority.Background);
            }

            return;
        }

        UpdateFileIndexStatus();
    }

    private void UpdateFileIndexStatus()
    {
        var state = waffleFileSearchProvider.State;
        var progress = waffleFileSearchProvider.Progress;
        var isBusy = state.BuildState is FileIndexBuildState.Loading
            or FileIndexBuildState.Rebuilding;

        IndexStatusBar.Visibility = isBusy
            ? Visibility.Visible
            : Visibility.Collapsed;

        IndexProgressBar.IsIndeterminate = isBusy;
        IndexProgressBar.Maximum = 1;
        IndexProgressBar.Value = state.BuildState == FileIndexBuildState.Ready ? 1 : 0;
        IndexCountText.Text = isBusy
            ? $"{progress.DiscoveredItemCount:N0}개 발견"
            : $"{state.ItemCount:N0}개 항목";

        IndexStatusText.Text = state.BuildState switch
        {
            FileIndexBuildState.Loading => "캐시 읽는 중",
            FileIndexBuildState.Rebuilding => "색인 중",
            FileIndexBuildState.Ready => "색인 완료",
            FileIndexBuildState.NeedsRebuild => "재색인 필요",
            FileIndexBuildState.Failed => "색인 실패",
            _ => "색인 대기"
        };

        if (isBusy)
        {
            IndexProgressText.Text = progress.TotalRootCount > 0
                ? $"경로 {progress.CompletedRootCount:N0}/{progress.TotalRootCount:N0}"
                : "대상 확인 중";
            IndexDetailText.Text = progress.CurrentRoot is { Length: > 0 }
                ? $"현재 색인: {progress.CurrentRoot}"
                : $"색인 대상: {string.Join(" · ", waffleFileSearchProvider.IndexRoots)}";
        }
        else
        {
            IndexProgressText.Text = state.LastCompletedAt is { } completedAt
                ? $"완료 {completedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                : string.Empty;
            var roots = waffleFileSearchProvider.IndexRoots.Count == 0
                ? "검색창을 선택하면 현재 탭 폴더를 색인합니다."
                : $"색인 대상: {string.Join(" · ", waffleFileSearchProvider.IndexRoots)}";
            IndexDetailText.Text = string.IsNullOrWhiteSpace(state.ErrorMessage)
                ? roots
                : $"{roots} · 알림: {state.ErrorMessage}";
        }

        IndexDetailText.ToolTip = IndexDetailText.Text;
    }

    private UiTheme ResolveSelectedTheme()
    {
        return DarkModeToggle.IsChecked == true ? UiTheme.Dark : UiTheme.Light;
    }

    private static IReadOnlyList<string> ResolveIndexRoots(
        string fallback,
        IReadOnlyList<string>? indexedLocalRoots,
        IReadOnlyList<string>? indexedNetworkRoots)
    {
        var roots = new List<string> { Path.GetFullPath(fallback) };
        foreach (var configuredRoot in indexedLocalRoots ?? [])
        {
            try
            {
                var root = Path.GetFullPath(configuredRoot);
                if (!root.StartsWith(@"\\", StringComparison.Ordinal)
                    && Directory.Exists(root))
                {
                    roots.Add(root);
                }
            }
            catch (Exception ex) when (ex is ArgumentException
                                       or NotSupportedException
                                       or PathTooLongException
                                       or UnauthorizedAccessException)
            {
            }
        }

        foreach (var configuredRoot in indexedNetworkRoots ?? [])
        {
            try
            {
                var root = Path.GetFullPath(configuredRoot);
                if (root.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    roots.Add(root);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void ApplyTheme(UiTheme theme)
    {
        AppThemeResources.Apply(Application.Current.Resources, theme);
        ApplyNativeWindowTheme(theme);
        foreach (var panelControl in panelControlsById.Values)
        {
            panelControl.ApplyTheme(theme);
        }
    }

    private void ApplyNativeWindowTheme(UiTheme theme)
    {
        var windowHandle = new WindowInteropHelper(this).Handle;
        if (windowHandle == IntPtr.Zero)
        {
            return;
        }

        if (HwndSource.FromHwnd(windowHandle)?.CompositionTarget is { } compositionTarget
            && Application.Current.Resources[AppThemeResources.WindowBackgroundBrushKey]
                is System.Windows.Media.SolidColorBrush backgroundBrush)
        {
            // This is the color DWM sees before (and between) WPF-rendered frames.
            compositionTarget.BackgroundColor = backgroundBrush.Color;
        }

        windowNativeThemeApplier.Apply(windowHandle, theme);
    }

    private static void OpenFolderInExplorer(string path)
    {
        var target = FolderOpenTarget.ForPath(path);
        var startInfo = new ProcessStartInfo
        {
            FileName = target.FileName,
            UseShellExecute = false
        };

        foreach (var argument in target.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process.Start(startInfo);
    }

    private static IReadOnlyList<RowDefinition> CreateRows(DockLayoutKind layoutKind)
    {
        return layoutKind switch
        {
            DockLayoutKind.TwoByOne or DockLayoutKind.ThreePanelPrimaryLeft or DockLayoutKind.TwoByTwo =>
            [
                new RowDefinition(),
                new RowDefinition()
            ],
            _ =>
            [
                new RowDefinition()
            ]
        };
    }

    private static IReadOnlyList<ColumnDefinition> CreateColumns(DockLayoutKind layoutKind)
    {
        return layoutKind switch
        {
            DockLayoutKind.OneByTwo or DockLayoutKind.ThreePanelPrimaryLeft or DockLayoutKind.TwoByTwo =>
            [
                new ColumnDefinition(),
                new ColumnDefinition()
            ],
            _ =>
            [
                new ColumnDefinition()
            ]
        };
    }

    private static GridPlacement GetPlacement(DockLayoutKind layoutKind, int index)
    {
        return layoutKind switch
        {
            DockLayoutKind.OneByTwo => new GridPlacement(0, index, 1, 1),
            DockLayoutKind.TwoByOne => new GridPlacement(index, 0, 1, 1),
            DockLayoutKind.ThreePanelPrimaryLeft when index == 0 => new GridPlacement(0, 0, 2, 1),
            DockLayoutKind.ThreePanelPrimaryLeft when index == 1 => new GridPlacement(0, 1, 1, 1),
            DockLayoutKind.ThreePanelPrimaryLeft => new GridPlacement(1, 1, 1, 1),
            DockLayoutKind.TwoByTwo => new GridPlacement(index / 2, index % 2, 1, 1),
            _ => new GridPlacement(0, 0, 1, 1)
        };
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr objectHandle);

    private sealed record GridPlacement(int Row, int Column, int RowSpan, int ColumnSpan);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
