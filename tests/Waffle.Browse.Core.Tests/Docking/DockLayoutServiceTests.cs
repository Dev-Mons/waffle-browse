using Waffle.Browse.Core.Docking;
using Waffle.Browse.Core.Navigation;
using Waffle.Browse.Core.Search;

namespace Waffle.Browse.Core.Tests.Docking;

internal static class DockLayoutServiceTests
{
    public static void PresetSwitchingCreatesExpectedVisiblePanels()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\");

        TestAssert.Equal(DockLayoutKind.OneByOne, state.LayoutKind, "Default layout should be single panel");
        TestAssert.Equal(1, state.VisiblePanels.Count, "Default layout should show one panel");

        state = service.SetVisiblePanelCount(state, 2);
        TestAssert.Equal(DockLayoutKind.OneByTwo, state.LayoutKind, "Two panels should use the left/right preset by default");
        TestAssert.Equal(2, state.VisiblePanels.Count, "Two panels should be visible");

        state = service.SetLayout(state, DockLayoutKind.TwoByOne);
        TestAssert.Equal(DockLayoutKind.TwoByOne, state.LayoutKind, "Two-row preset should be selectable");
        TestAssert.Equal(2, state.VisiblePanels.Count, "Two-row preset should still show two panels");

        state = service.SetVisiblePanelCount(state, 3);
        TestAssert.Equal(DockLayoutKind.ThreePanelPrimaryLeft, state.LayoutKind, "Three panels should use the primary-left preset");
        TestAssert.Equal(3, state.VisiblePanels.Count, "Three panels should be visible");

        state = service.SetVisiblePanelCount(state, 4);
        TestAssert.Equal(DockLayoutKind.TwoByTwo, state.LayoutKind, "Four panels should use the 2x2 preset");
        TestAssert.Equal(4, state.VisiblePanels.Count, "Four panels should be visible");
    }

    public static void PanelPathsStaySeparatedAcrossLayoutChanges()
    {
        var service = new DockLayoutService();
        var state = service.SetVisiblePanelCount(service.CreateDefault(@"C:\"), 4);
        var panels = state.VisiblePanels.ToList();

        state = service.NavigateTo(state, panels[0].Id, @"C:\Alpha");
        state = service.NavigateTo(state, panels[1].Id, @"C:\Beta");
        state = service.NavigateTo(state, panels[2].Id, @"C:\Gamma");
        state = service.NavigateTo(state, panels[3].Id, @"C:\Delta");

        state = service.SetVisiblePanelCount(state, 2);
        TestAssert.Equal(2, state.VisiblePanels.Count, "Reducing panel count should hide panels");

        state = service.SetVisiblePanelCount(state, 4);
        var restored = state.Panels.ToDictionary(panel => panel.Id);

        TestAssert.Equal(@"C:\Alpha", restored[panels[0].Id].ActiveTab?.CurrentPath, "First panel path should stay isolated");
        TestAssert.Equal(@"C:\Beta", restored[panels[1].Id].ActiveTab?.CurrentPath, "Second panel path should stay isolated");
        TestAssert.Equal(@"C:\Gamma", restored[panels[2].Id].ActiveTab?.CurrentPath, "Hidden third panel path should be restored");
        TestAssert.Equal(@"C:\Delta", restored[panels[3].Id].ActiveTab?.CurrentPath, "Hidden fourth panel path should be restored");
    }

    public static void FourPanelPresetCreatesTrueTwoByTwoGrid()
    {
        var service = new DockLayoutService();
        var state = service.SetVisiblePanelCount(service.CreateDefault(@"C:\"), 4);
        var panels = state.VisiblePanels.ToList();

        TestAssert.Equal(DockLayoutKind.TwoByTwo, state.LayoutKind, "Four panels should use the 2x2 preset");
        TestAssert.NotNull(state.Grid, "Four panels should have a grid");

        var bounds = new DockGridService().GetNormalizedLeafBounds(state.Grid!);
        TestAssert.Equal(new DockRect(0, 0, 0.5, 0.5), bounds[panels[0].Id], "First panel should be top-left");
        TestAssert.Equal(new DockRect(0.5, 0, 0.5, 0.5), bounds[panels[1].Id], "Second panel should be top-right");
        TestAssert.Equal(new DockRect(0, 0.5, 0.5, 0.5), bounds[panels[2].Id], "Third panel should be bottom-left");
        TestAssert.Equal(new DockRect(0.5, 0.5, 0.5, 0.5), bounds[panels[3].Id], "Fourth panel should be bottom-right");
    }

    public static void MovingTabsAcrossPanelsInsertsAtRequestedPosition()
    {
        var service = new DockLayoutService();
        var state = service.SetVisiblePanelCount(service.CreateDefault(@"C:\"), 2);
        var source = state.VisiblePanels[0];
        var target = state.VisiblePanels[1];

        state = service.AddTab(state, target.Id, @"C:\TargetLast");
        state = service.AddTab(state, source.Id, @"C:\Moved");
        var movingTab = state.FindPanel(source.Id).ActiveTab!.Id;

        var result = service.MoveTab(state, source.Id, movingTab, target.Id, 1);

        TestAssert.True(result.Accepted, "Cross-panel tab move should be accepted");
        var movedState = result.State;
        var targetTabs = movedState.FindPanel(target.Id).Tabs;
        TestAssert.Equal(3, targetTabs.Count, "Target panel should keep its existing tabs and receive the moved tab");
        TestAssert.Equal(movingTab, targetTabs[1].Id, "Moved tab should be inserted at the requested position");
        TestAssert.Equal(@"C:\Moved", movedState.FindPanel(target.Id).ActiveTab?.CurrentPath, "Moved tab should become active in target panel");
    }

    public static void MovingLastTabAcrossPanelsCollapsesEmptySourcePanel()
    {
        var service = new DockLayoutService();
        var state = service.SetVisiblePanelCount(service.CreateDefault(@"C:\"), 2);
        var source = state.VisiblePanels[0];
        var target = state.VisiblePanels[1];
        var sourceTab = state.FindPanel(source.Id).ActiveTab!.Id;

        var result = service.MoveTab(state, source.Id, sourceTab, target.Id, 0);

        TestAssert.True(result.Accepted, "Moving the last source tab should be accepted");
        TestAssert.Equal(DockLayoutKind.OneByOne, result.State.LayoutKind, "Moving the last source tab into another panel should collapse to 1x1");
        TestAssert.Equal(1, result.State.VisiblePanels.Count, "Empty source panel should be removed from the visible layout");
        TestAssert.False(result.State.FindPanel(source.Id).IsVisible, "The emptied source panel should be hidden");
        TestAssert.Equal(2, result.State.FindPanel(target.Id).Tabs.Count, "The target panel should contain both tabs");
    }

    public static void MovingTabForwardWithinPanelUsesInsertionSlot()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\");
        var panel = state.VisiblePanels[0];
        state = service.AddTab(state, panel.Id, @"C:\Second");
        state = service.AddTab(state, panel.Id, @"C:\Third");
        var firstTab = state.FindPanel(panel.Id).Tabs[0];

        var result = service.MoveTab(state, panel.Id, firstTab.Id, panel.Id, 2);

        TestAssert.True(result.Accepted, "Same-panel tab reorder should be accepted");
        TestAssert.Equal(firstTab.Id, result.State.FindPanel(panel.Id).Tabs[1].Id, "Insertion slot should account for removing the source tab");
        TestAssert.Equal(3, result.State.FindPanel(panel.Id).Tabs.Count, "Reordering should preserve every tab");
    }

    public static void MovingTabsWithinPanelReordersTabState()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\");
        var panel = state.VisiblePanels[0];

        state = service.AddTab(state, panel.Id, @"C:\Second");
        state = service.AddTab(state, panel.Id, @"C:\Third");
        var currentPanel = state.FindPanel(panel.Id);
        var thirdTab = currentPanel.Tabs[2];

        state = service.MoveTabWithinPanel(state, panel.Id, thirdTab.Id, 0);
        var reorderedPanel = state.FindPanel(panel.Id);

        TestAssert.Equal(thirdTab.Id, reorderedPanel.Tabs[0].Id, "Moved tab should be placed at the requested index");
        TestAssert.Equal(thirdTab.Id, reorderedPanel.ActiveTabId, "Moved tab should become active");
        TestAssert.Equal(3, reorderedPanel.Tabs.Count, "Reordering should not add or remove tabs");
    }

    public static void PanelModelDoesNotExposeRenameSurface()
    {
        TestAssert.Equal(null, typeof(PanelState).GetProperty("DisplayName"), "Panel state should not expose display names");
        TestAssert.Equal(null, typeof(DockLayoutService).GetMethod("RenamePanel"), "Dock layout service should not expose panel renaming");
    }

    public static void DragSplitApiIsNotExposed()
    {
        var assembly = typeof(DockLayoutService).Assembly;

        TestAssert.Equal(null, typeof(DockLayoutService).GetMethod("DockTab"), "Tab drag should not expose directional docking");
        TestAssert.Equal(null, typeof(DockLayoutService).GetMethod("CommitDrop"), "Tab drag should not expose split-preview commits");
        TestAssert.Equal(null, assembly.GetType("Waffle.Browse.Core.Docking.DockDropHitTester"), "Split edge hit testing should be removed");
        TestAssert.Equal(null, assembly.GetType("Waffle.Browse.Core.Docking.DockDropPreview"), "Split preview state should be removed");
    }

    public static void ActivatingPanelUpdatesActivePanelWithoutChangingTabs()
    {
        var service = new DockLayoutService();
        var state = service.SetVisiblePanelCount(service.CreateDefault(@"C:\"), 2);
        var targetPanel = state.VisiblePanels[1];
        var targetTab = targetPanel.ActiveTab!;

        var activated = service.ActivatePanel(state, targetPanel.Id);
        var activatedPanel = activated.FindPanel(targetPanel.Id);

        TestAssert.Equal(targetPanel.Id, activated.ActivePanelId, "Activated panel should become the active panel");
        TestAssert.Equal(targetTab.Id, activatedPanel.ActiveTabId, "Activating a panel should not change its active tab");
        TestAssert.Equal(targetPanel.Tabs.Count, activatedPanel.Tabs.Count, "Activating a panel should not add or remove tabs");
    }

    public static void NavigateToSearchTurnsActiveTabIntoSearchLocation()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\Work");
        var panel = state.VisiblePanels[0];

        state = service.NavigateToSearch(
            state,
            panel.Id,
            new SearchQuery("report", SearchScope.CurrentFolder, 1000, @"C:\Work"));
        var tab = state.FindPanel(panel.Id).ActiveTab!;

        TestAssert.Equal(TabLocationKind.Search, tab.LocationKind, "Search should mark the active tab as a search location");
        TestAssert.Equal("검색: report", tab.Title, "Search tab title should show the query");
        TestAssert.Equal("report", tab.SearchQuery, "Search query should be stored on the tab");
        TestAssert.Equal(@"C:\Work", tab.SearchOriginPath, "Search origin should be the folder that was searched");
        TestAssert.Equal(SearchScope.CurrentFolder, tab.SearchScope, "Current-folder search scope should be stored on the tab");
        TestAssert.Equal(@"C:\Work", tab.SearchRoots.Single(), "The active folder should be the only search root");
        TestAssert.True(tab.CurrentPath.StartsWith("waffle-search:", StringComparison.Ordinal), "Search should use an internal Waffle target");
        TestAssert.Equal(@"C:\Work", tab.BackStack[^1], "Back should return to the searched folder");
    }

    public static void ClearingSearchRestoresOriginFolder()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\Work");
        var panel = state.VisiblePanels[0];

        state = service.NavigateToSearch(
            state,
            panel.Id,
            new SearchQuery("report", SearchScope.CurrentFolder, 1000, @"C:\Work"));
        state = service.ClearSearch(state, panel.Id);
        var tab = state.FindPanel(panel.Id).ActiveTab!;

        TestAssert.Equal(TabLocationKind.Folder, tab.LocationKind, "Clearing search should restore a folder tab");
        TestAssert.Equal(@"C:\Work", tab.CurrentPath, "Clearing search should restore the search origin folder");
        TestAssert.Equal(null, tab.SearchQuery, "Clearing search should remove the query metadata");
        TestAssert.Equal(null, tab.SearchOriginPath, "Clearing search should remove the origin metadata");
        TestAssert.Equal(0, tab.SearchRoots.Count, "Clearing search should remove the search roots");
    }

    public static void SearchNavigationSupportsBackAndForward()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\Work");
        var panel = state.VisiblePanels[0];

        state = service.NavigateToSearch(state, panel.Id, new SearchQuery("report", SearchScope.CurrentFolder, 1000, @"C:\Work"));
        state = service.NavigateBack(state, panel.Id);
        TestAssert.Equal(TabLocationKind.Folder, state.FindPanel(panel.Id).ActiveTab!.LocationKind, "Back should restore the origin folder");

        state = service.NavigateForward(state, panel.Id);
        var tab = state.FindPanel(panel.Id).ActiveTab!;
        TestAssert.Equal(TabLocationKind.Search, tab.LocationKind, "Forward should restore the search tab");
        TestAssert.Equal("report", tab.SearchQuery, "Forward should restore the search query");
    }

    public static void ClosingLastTabRemovesPanelFromLayout()
    {
        var service = new DockLayoutService();
        var state = service.SetVisiblePanelCount(service.CreateDefault(@"C:\"), 2);
        var closingPanel = state.VisiblePanels[1];
        var tabId = state.FindPanel(closingPanel.Id).ActiveTab!.Id;

        state = service.CloseTab(state, closingPanel.Id, tabId);

        TestAssert.Equal(1, state.VisiblePanels.Count, "Closing the only tab in a panel should hide that panel");
        TestAssert.Equal(DockLayoutKind.OneByOne, state.LayoutKind, "Layout should collapse after closing a panel");
        TestAssert.False(state.FindPanel(closingPanel.Id).IsVisible, "Closed panel should not remain visible");
        TestAssert.Equal(0, state.FindPanel(closingPanel.Id).Tabs.Count, "Closed panel should not be reset with a fallback tab");
    }

    public static void ClosingEveryPanelCreatesEmptyLayout()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\");
        var panel = state.VisiblePanels[0];
        var tabId = state.FindPanel(panel.Id).ActiveTab!.Id;

        state = service.CloseTab(state, panel.Id, tabId);

        TestAssert.Equal(DockLayoutKind.Empty, state.LayoutKind, "Closing the final panel should create an empty layout");
        TestAssert.Equal(0, state.VisiblePanels.Count, "Closing the final panel should leave no visible panels");
        TestAssert.Equal(null, state.ActivePanelId, "Empty layout should not have an active panel");
        TestAssert.Equal(null, state.Grid, "Empty layout should not have a grid root");
        TestAssert.Equal(0, state.FindPanel(panel.Id).Tabs.Count, "Closed final panel should keep no tabs");
    }

    public static void NavigationHistorySupportsBackForwardAndParent()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\Root");
        var panel = state.VisiblePanels[0];

        state = service.NavigateTo(state, panel.Id, @"C:\Root\Child");
        state = service.NavigateTo(state, panel.Id, @"C:\Root\Child\Grandchild");
        TestAssert.Equal(@"C:\Root\Child\Grandchild", state.FindPanel(panel.Id).ActiveTab?.CurrentPath, "Navigation should update current path");

        state = service.NavigateBack(state, panel.Id);
        TestAssert.Equal(@"C:\Root\Child", state.FindPanel(panel.Id).ActiveTab?.CurrentPath, "Back should restore the previous path");

        state = service.NavigateForward(state, panel.Id);
        TestAssert.Equal(@"C:\Root\Child\Grandchild", state.FindPanel(panel.Id).ActiveTab?.CurrentPath, "Forward should restore the next path");

        state = service.NavigateUp(state, panel.Id);
        TestAssert.Equal(@"C:\Root\Child", state.FindPanel(panel.Id).ActiveTab?.CurrentPath, "Up should navigate to the parent path");
    }

    public static void NavigateUpFromDriveRootOpensThisPc()
    {
        var service = new DockLayoutService();
        var state = service.CreateDefault(@"C:\");
        var panel = state.VisiblePanels[0];

        state = service.NavigateUp(state, panel.Id);
        var tab = state.FindPanel(panel.Id).ActiveTab!;

        TestAssert.Equal(ShellFolderPaths.ThisPc, tab.CurrentPath, "Up from a drive root should navigate to This PC");
        TestAssert.Equal(ShellFolderPaths.ThisPcDisplayName, tab.Title, "This PC should have a readable tab title");
        TestAssert.Equal(@"C:\", tab.BackStack[^1], "Drive root should remain in the back stack");
    }
}
