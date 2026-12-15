using Waffle.Browse.App.Tests.Controls;
using Waffle.Browse.App.Tests.Converters;
using Waffle.Browse.App.Tests.Diagnostics;
using Waffle.Browse.App.Tests;
using Waffle.Browse.App.Tests.Settings;
using Waffle.Browse.App.Tests.Search;
using Waffle.Browse.App.Tests.Shell;
using Waffle.Browse.App.Tests.Theming;

var tests = new (string Name, Action Run)[]
{
    ("App version formats as Major.Minor.Patch", AppVersionTests.FormatUsesThreePartVersion),
    ("Window title shows the app version", AppVersionTests.WindowTitleShowsAssemblyVersion),
    ("Search result sizes use Explorer-style kilobytes", ExplorerFileSizeConverterTests.BytesAreRoundedUpToExplorerKilobytes),
    ("Zero-byte search results show zero kilobytes", ExplorerFileSizeConverterTests.ZeroByteFilesShowZeroKilobytes),
    ("Search result folders keep size blank", ExplorerFileSizeConverterTests.MissingSizesStayBlank),
    ("Diagnostic details are bounded, single-line, and redacted", ApplicationDiagnosticsTests.DiagnosticDetailsAreBoundedSingleLineAndRedacted),
    ("Window diagnostic messages use a narrow allow-list", ApplicationDiagnosticsTests.WindowMessageTraceUsesNarrowAllowList),
    ("System-command diagnostics omit key and pointer payloads", ApplicationDiagnosticsTests.SystemCommandTraceOmitsKeyAndPointerPayload),
    ("Application diagnostics observe lifecycle without suppressing exceptions", ApplicationDiagnosticsTests.DiagnosticsObserveLifecycleWithoutSuppressingExceptions),
    ("Native window diagnostics omit window titles", ApplicationDiagnosticsTests.NativeWindowSnapshotsDoNotRecordWindowTitles),
    ("Search result empty area clears selection", SearchResultsViewPointerTests.EmptyAreaClickClearsSelection),
    ("Search result empty area double-click does not open selection", SearchResultsViewPointerTests.EmptyAreaDoubleClickDoesNotOpenSelection),
    ("Search result row double-click still opens selection", SearchResultsViewPointerTests.ResultRowDoubleClickStillOpensSelection),
    ("Search result drag uses Windows file-drop data", SearchResultsViewPointerTests.ResultDragUsesStandardFileDropData),
    ("Search results support extended marquee selection", SearchResultsViewPointerTests.SearchResultsEnableExtendedSelectionAndMarquee),
    ("Search result marquee supports reverse dragging", SearchResultsViewPointerTests.SelectionMarqueeSupportsReverseAndClampedDragging),
    ("Search result marquee stops below column headers", SearchResultsViewPointerTests.SelectionMarqueeStopsBelowColumnHeaders),
    ("Selected search row preserves multi-selection for dragging", SearchResultsViewPointerTests.SelectedRowMouseDownPreservesMultipleSelectionForDragging),
    ("Search result context menu includes selections across folders", SearchResultsViewPointerTests.ContextMenuIncludesSelectionAcrossFolders),
    ("Selected search row preserves multi-selection for right-click", SearchResultsViewPointerTests.SelectedRowRightClickPreservesMultipleSelection),
    ("Search toolbar uses current folder only", MainWindowSearchToolbarTests.SearchToolbarUsesCurrentFolderOnly),
    ("Search box keeps full vertical text area", MainWindowSearchToolbarTests.SearchBoxKeepsFullVerticalTextArea),
    ("Main window uses Waffle toolbar hierarchy", MainWindowSearchToolbarTests.MainWindowUsesWaffleToolbarHierarchy),
    ("Main window exposes file index progress", MainWindowSearchToolbarTests.MainWindowExposesFileIndexProgress),
    ("File index status bar only shows while busy", MainWindowSearchToolbarTests.FileIndexStatusBarOnlyShowsWhileBusy),
    ("Search query starts current folder indexing", MainWindowSearchToolbarTests.SearchQueryStartsCurrentFolderIndexing),
    ("IME state changes reset native type-to-select", MainWindowSearchToolbarTests.ImeStateChangesResetNativeTypeToSelect),
    ("Late search response cannot replace latest search", LatestSearchRequestCoordinatorTests.LateResponseCannotReplaceLatestSearch),
    ("Shell native theme applies dark theme to root and descendants", ShellNativeThemeApplierTests.ApplyDarkThemeThemesRootAndDescendants),
    ("Shell native theme prepares dark mode before window creation", ShellNativeThemeApplierTests.PrepareDarkThemeBeforeWindowCreation),
    ("Shell native theme restores Explorer theme for light mode", ShellNativeThemeApplierTests.ApplyLightThemeRestoresExplorerTheme),
    ("Shell native light theme forces shell windows to refresh theme", ShellNativeThemeApplierTests.ApplyLightThemeForcesShellWindowsToRefreshTheme),
    ("Shell native theme can skip descendant shell windows", ShellNativeThemeApplierTests.ApplyCanSkipDescendantShellWindows),
    ("Shell native focus applies to host window", ShellNativeFocusManagerTests.FocusNativeWindowFocusesHostWindow),
    ("Shell native focus redirects host window to preferred shell view", ShellNativeFocusManagerTests.FocusNativeWindowRedirectsHostWindowToPreferredFocusWindow),
    ("Shell native focus ignores preferred focus outside host", ShellNativeFocusManagerTests.FocusNativeWindowSkipsPreferredFocusOutsideHost),
    ("Shell native focus applies to child window", ShellNativeFocusManagerTests.FocusNativeWindowFocusesChildWindow),
    ("Shell native focus skips outside window", ShellNativeFocusManagerTests.FocusNativeWindowSkipsOutsideWindow),
    ("Shell native focus resolves Win32 entry points", ShellNativeFocusManagerTests.DefaultNativeApiResolvesWin32EntryPoints),
    ("Native shell mouse focus activates panel then restores focus", NativeShellActivationClassifierTests.NativeShellMouseFocusActivatesPanelThenRestoresFocus),
    ("Native shell focus activates panel then restores focus", NativeShellActivationClassifierTests.NativeShellFocusActivatesPanelThenRestoresFocus),
    ("Non-shell messages do not activate panels", NativeShellActivationClassifierTests.OtherMessagesDoNotActivatePanel),
    ("Native shell directional key down is forwarded", NativeShellKeyboardInputClassifierTests.DirectionalKeyDownIsForwardedToNativeShell),
    ("Native shell directional syskey down is forwarded", NativeShellKeyboardInputClassifierTests.DirectionalSysKeyDownIsForwardedToNativeShell),
    ("Native shell Delete key down is forwarded", NativeShellKeyboardInputClassifierTests.DeleteKeyDownIsForwardedToNativeShell),
    ("Native shell letter key down is forwarded", NativeShellKeyboardInputClassifierTests.LetterKeyDownIsForwardedToNativeShell),
    ("Native shell function key down is forwarded", NativeShellKeyboardInputClassifierTests.FunctionKeyDownIsForwardedToNativeShell),
    ("Native shell IME keys stay in the Windows message pipeline", NativeShellKeyboardInputClassifierTests.ImeKeysStayInTheWindowsMessagePipeline),
    ("Native shell IME transitions include extended right Alt", NativeShellKeyboardInputClassifierTests.ImeModeTransitionsIncludeExtendedRightAlt),
    ("Native shell modifier keys stay in the Windows message pipeline", NativeShellKeyboardInputClassifierTests.ModifierKeysStayInTheWindowsMessagePipeline),
    ("Native shell active IME composition is cancelled", NativeShellImeCompositionManagerTests.ActiveCompositionIsCancelledAndContextReleased),
    ("Native shell empty IME composition is left alone", NativeShellImeCompositionManagerTests.MissingCompositionIsLeftAloneAndContextReleased),
    ("Native shell IME state is read", NativeShellImeCompositionManagerTests.ImeStateIsReadAndContextReleased),
    ("Native shell Backspace is reserved for panel navigation", NativeShellKeyboardInputClassifierTests.BackspaceKeyDownIsNotForwardedToNativeShell),
    ("Native shell Alt+Left/Right is reserved for panel navigation", NativeShellKeyboardInputClassifierTests.AltLeftRightSysKeyDownIsNotForwardedToNativeShell),
    ("Native shell non-key messages are ignored", NativeShellKeyboardInputClassifierTests.NonKeyMessagesAreNotForwardedToNativeShell),
    ("Native shell inline rename detected for Edit box in panel", NativeShellRenameStateClassifierTests.EditBoxInsideShellPanelIsInlineRename),
    ("Native shell inline rename match is case-insensitive", NativeShellRenameStateClassifierTests.EditBoxClassNameIsCaseInsensitive),
    ("Native shell inline rename ignores Edit box outside panel", NativeShellRenameStateClassifierTests.EditBoxOutsideShellPanelIsNotInlineRename),
    ("Native shell inline rename ignores ordinary shell focus", NativeShellRenameStateClassifierTests.NonEditFocusInsideShellPanelIsNotInlineRename),
    ("Native shell inline rename ignores missing class name", NativeShellRenameStateClassifierTests.MissingClassNameIsNotInlineRename),
    ("Native shell inline rename routes arrow keys to edit box", NativeShellRenameStateClassifierTests.ArrowKeyDownIsRoutedToRenameEdit),
    ("Native shell inline rename leaves character keys native", NativeShellRenameStateClassifierTests.CharacterKeyDownIsNotRoutedToRenameEdit),
    ("Native shell inline rename ignores non-keydown for routing", NativeShellRenameStateClassifierTests.NonKeyDownMessageIsNotRoutedToRenameEdit),
    ("Shell folder view uses details mode", ShellFolderViewSettingsTests.DefaultFolderViewUsesDetailsMode),
    ("Shell initial folder settings do not include full row selection", ShellFolderViewSettingsTests.InitialFolderSettingsDoNotIncludeFullRowSelection),
    ("Shell current folder flags enable full row selection", ShellFolderViewSettingsTests.CurrentFolderFlagsEnableFullRowSelection),
    ("Shell host treats a deleted folder as a failed navigation", ShellExplorerHostNavigationTests.MissingFolderParseFailureIsRecoverable),
    ("Shell host treats a deleted parent folder as a failed navigation", ShellExplorerHostNavigationTests.MissingParentFolderParseFailureIsRecoverable),
    ("Shell host does not swallow unrelated navigation exceptions", ShellExplorerHostNavigationTests.UnrelatedExceptionsAreNotRecoverable),
    ("Shell host fills its final native client bounds on initial layout", ShellExplorerHostSizingTests.InitialLayoutResynchronizesNativeBrowserBounds),
    ("Shell host paints the active theme before browser content", ShellExplorerHostSizingTests.ThemeBackgroundFillsNativeHostBeforeBrowserPaint),
    ("Shell host resolves its GDI background brush entry point", ShellExplorerHostSizingTests.ThemeBackgroundUsesGdiBrushEntryPoint),
    ("Shell host waits for the themed browser view before reveal", ShellExplorerHostSizingTests.NativeBrowserWaitsForThemedViewBeforeReveal),
    ("Shell host defers reveal while search results are visible", ShellExplorerHostSizingTests.HiddenBrowserDefersRevealUntilPresentationReturns),
    ("Search results use the native Shell context menu pipeline", ShellContextMenuServiceTests.UsesDocumentedNativeShellContextMenuPipeline),
    ("Shell context menu COM inheritance preserves native vtable order", ShellContextMenuServiceTests.DerivedComInterfacesPreserveNativeVtableOrder),
    ("Shell view activation uses in-place then focused state", ShellViewActivationManagerTests.ActivateWithFocusUsesInPlaceThenFocusedShellViewState),
    ("Shell view activation ignores COM failures", ShellViewActivationManagerTests.ActivateWithFocusIgnoresComFailures),
    ("Shell view activation treats failed HRESULT as failure", ShellViewActivationManagerTests.ActivateWithFocusTreatsFailedHresultAsFailure),
    ("Shell focused item selection selects focused item", ShellFocusedItemSelectionManagerTests.SelectFocusedItemSelectsAndFocusesCurrentItem),
    ("Shell focused item keyboard selection uses keyboard flag", ShellFocusedItemSelectionManagerTests.KeyboardSelectionMarksItemAsKeyboardSelected),
    ("Shell focused item selection skips missing focus", ShellFocusedItemSelectionManagerTests.SelectFocusedItemSkipsWhenNoItemIsFocused),
    ("Shell focused item mouse selection skips empty shell selection", ShellFocusedItemSelectionManagerTests.MouseSelectionSkipsWhenShellSelectionIsEmpty),
    ("Shell focused item selection skips failed focus query", ShellFocusedItemSelectionManagerTests.SelectFocusedItemSkipsWhenFocusQueryFails),
    ("Native shell click requests selection sync", NativeShellSelectionGestureTrackerTests.ClickRequestsSelectionSync),
    ("Native shell drag skips selection sync", NativeShellSelectionGestureTrackerTests.DragSkipsSelectionSync),
    ("Native shell cross-panel release skips selection sync", NativeShellSelectionGestureTrackerTests.ReleaseInAnotherPanelSkipsSelectionSync),
    ("Window native theme applies to resolved window handle", WindowNativeThemeApplierTests.ApplyThemesResolvedWindowHandle),
    ("Window native theme prepares process before window creation", WindowNativeThemeApplierTests.PrepareThemesProcessBeforeWindowCreation),
    ("Window native theme skips windows without handle", WindowNativeThemeApplierTests.ApplySkipsWindowWithoutHandle),
    ("Explorer panel recreates shell host when theme changes", ExplorerPanelControlThemeTests.ApplyThemeRecreatesShellHostWhenThemeChanges),
    ("Explorer panel keeps shell host when theme stays same", ExplorerPanelControlThemeTests.ApplyThemeKeepsShellHostWhenThemeStaysSame),
    ("Explorer panel restores shell presentation after search", ExplorerPanelControlThemeTests.SearchToFolderRestoresShellPresentation),
    ("Explorer panel shell clicks do not request WPF panel focus", ExplorerPanelControlFocusTests.ShellHostAreaClickDoesNotRequestWpfPanelFocus),
    ("Explorer panel active state does not resize shell host", ExplorerPanelControlFocusTests.ActiveStateUpdateDoesNotChangeLayoutThickness),
    ("Explorer panel active state does not rewrite content", ExplorerPanelControlFocusTests.ActiveStateUpdateDoesNotRewritePanelContent),
    ("Explorer panel tabs do not accept keyboard focus", ExplorerPanelControlFocusTests.TabsListBoxDoesNotAcceptKeyboardFocus),
    ("Explorer panel empty tab-strip click adds no tab and clears stale drag candidate", ExplorerPanelControlFocusTests.EmptyTabStripClickClearsStaleTabDragCandidate),
    ("Explorer panel uses soft-grid chrome", ExplorerPanelControlVisualTests.ExplorerPanelUsesSoftGridChrome),
    ("Explorer panel tab drag uses insertion reorder only", ExplorerPanelControlVisualTests.TabDragUsesInsertionReorderOnly),
    ("UI settings store round-trips theme", UiSettingsStoreTests.UiSettingsStoreRoundTripsTheme),
    ("UI settings store round-trips index roots", UiSettingsStoreTests.UiSettingsStoreRoundTripsIndexRoots),
    ("UI settings store round-trips window placement", UiSettingsStoreTests.UiSettingsStoreRoundTripsWindowPlacement),
    ("Off-screen window placement is moved onto virtual screen", UiSettingsStoreTests.WindowPlacementIsMovedBackOntoVirtualScreen),
    ("Application data path uses current directory for new installs", ApplicationDataPathTests.ResolveUsesCurrentDirectoryForNewInstall),
    ("Application data path migrates legacy directory", ApplicationDataPathTests.ResolveMigratesLegacyDirectory),
    ("Application data path prefers existing current directory", ApplicationDataPathTests.ResolvePrefersExistingCurrentDirectory),
    ("App theme resources apply dark theme brushes", AppThemeResourcesTests.ApplyDarkThemeUpdatesCoreBrushes),
    ("App theme resources apply light shell host background", AppThemeResourcesTests.ApplyLightThemeUsesLightShellHostBackground),
    ("App default resources use light shell host background", AppThemeResourcesTests.AppDefaultResourcesUseLightShellHostBackground),
    ("Saved theme is applied before the main window visual tree", AppThemeResourcesTests.SavedThemeIsAppliedBeforeWindowVisualTreeIsCreated),
    ("Main window shows its themed WPF surface immediately", AppThemeResourcesTests.MainWindowShowsThemedWpfSurfaceImmediately),
    ("Native composition background follows the window theme", AppThemeResourcesTests.NativeCompositionBackgroundTracksWindowTheme),
    ("Native window erases with the theme before the first WPF frame", AppThemeResourcesTests.NativeWindowErasesWithThemeBeforeFirstWpfFrame),
    ("Closing hides the window before native shell teardown", AppThemeResourcesTests.ClosingHidesWindowBeforeNativeShellTeardown),
};

var failed = 0;

foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {test.Name}");
        Console.WriteLine(ex);
    }
}

if (failed > 0)
{
    Console.WriteLine($"{failed} test(s) failed.");
    Environment.Exit(1);
}

Console.WriteLine($"{tests.Length} test(s) passed.");
