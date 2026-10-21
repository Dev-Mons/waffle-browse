using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Waffle.Browse.Core.Docking;
using Waffle.Browse.Core.Search;
using Waffle.Browse.App.Diagnostics;
using Waffle.Browse.App.Search;
using Waffle.Browse.App.Shell;

namespace Waffle.Browse.App.Controls;

public partial class SearchResultsView : UserControl, IDisposable
{
    private readonly LatestSearchRequestCoordinator requestCoordinator;
    private readonly ShellContextMenuService shellContextMenuService = new();
    private readonly DispatcherTimer refreshTimer;
    private SearchQuery? currentQuery;
    private IReadOnlyList<SearchResultItem> currentResults = [];
    private long requestVersion;
    private bool isQueryRunning;
    private bool disposed;
    private Window? ownerWindow;
    private Point? resultDragStartPoint;
    private IReadOnlyList<SearchResultItem> resultDragCandidates = [];
    private Point? selectionMarqueeStartPoint;
    private HashSet<SearchResultItem> selectionMarqueeBaseline = [];
    private ListViewItem? pendingSingleSelectionItem;
    private IReadOnlyList<SearchResultItem> contextMenuSelection = [];

    public SearchResultsView(ISearchProvider searchService)
    {
        requestCoordinator = new LatestSearchRequestCoordinator(searchService);
        InitializeComponent();
        refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        refreshTimer.Tick += OnRefreshTimerTick;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public event EventHandler<SearchResultActionRequestedEventArgs>? ResultActionRequested;

    public event EventHandler<string>? StatusChanged;

    public void UpdateSearch(TabState tab)
    {
        if (tab.LocationKind != TabLocationKind.Search || string.IsNullOrWhiteSpace(tab.SearchQuery))
        {
            StopRefreshing();
            return;
        }

        var rootPath = tab.SearchRoots.FirstOrDefault() ?? tab.SearchOriginPath;
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            StopRefreshing();
            return;
        }

        var nextQuery = new SearchQuery(
            tab.SearchQuery,
            SearchScope.CurrentFolder,
            1000,
            rootPath,
            currentQuery?.Sort ?? SearchSort.NameAscending);
        var queryChanged = currentQuery is null
            || currentQuery.Text != nextQuery.Text
            || currentQuery.Scope != nextQuery.Scope
            || !string.Equals(currentQuery.RootPath, nextQuery.RootPath, StringComparison.OrdinalIgnoreCase);
        currentQuery = nextQuery;
        UpdateRefreshState();
        if (queryChanged && IsLoaded)
        {
            _ = RefreshAsync(cancelPrevious: true);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ownerWindow = Window.GetWindow(this);
        if (ownerWindow is not null)
        {
            ownerWindow.Activated += OnOwnerWindowStateChanged;
            ownerWindow.Deactivated += OnOwnerWindowStateChanged;
            ownerWindow.StateChanged += OnOwnerWindowStateChanged;
        }
        UpdateRefreshState();
        if (currentQuery is not null)
        {
            await RefreshAsync(cancelPrevious: true);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        resultDragStartPoint = null;
        resultDragCandidates = [];
        pendingSingleSelectionItem = null;
        contextMenuSelection = [];
        EndSelectionMarquee();
        if (ownerWindow is not null)
        {
            ownerWindow.Activated -= OnOwnerWindowStateChanged;
            ownerWindow.Deactivated -= OnOwnerWindowStateChanged;
            ownerWindow.StateChanged -= OnOwnerWindowStateChanged;
            ownerWindow = null;
        }
        StopRefreshing();
        requestCoordinator.Cancel();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateRefreshState();

    private void OnOwnerWindowStateChanged(object? sender, EventArgs e) => UpdateRefreshState();

    private async void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        if (!isQueryRunning && ShouldRefresh())
        {
            await RefreshAsync(cancelPrevious: false);
        }
    }

    private async Task RefreshAsync(bool cancelPrevious)
    {
        if (disposed || currentQuery is null || (isQueryRunning && !cancelPrevious))
        {
            return;
        }

        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "search.refresh",
            logTransitions: false,
            slowThresholdMilliseconds: 500);
        var version = Interlocked.Increment(ref requestVersion);
        isQueryRunning = true;
        ResultStatusText.Text = "검색 중…";
        try
        {
            diagnosticOperation.Stage("search-index");
            var requestResult = await requestCoordinator.SearchAsync(currentQuery);
            if (version != requestVersion || !requestResult.IsCurrent)
            {
                diagnosticOperation.Stage("superseded");
                return;
            }

            var response = requestResult.Response;

            diagnosticOperation.Stage("apply-results", $"resultCount={response.Results.Count}");
            ShowStatus(response.Status);
            if (!response.Status.CanSearch)
            {
                ResultStatusText.Text = response.Status.Kind is SearchProviderStatusKind.Initializing or SearchProviderStatusKind.Rebuilding
                    ? "Waffle 인덱스를 준비하는 중입니다."
                    : currentResults.Count == 0
                        ? "검색을 사용할 수 없습니다."
                        : "기존 결과를 표시하고 있습니다.";
                return;
            }

            if (!ResultsEqual(currentResults, response.Results))
            {
                EndSelectionMarquee();
                currentResults = response.Results;
                ResultsList.ItemsSource = currentResults;
            }

            ResultStatusText.Text = $"표시 {response.Results.Count:N0}개 / 전체 {response.TotalResults:N0}개";
        }
        catch (OperationCanceledException)
        {
            diagnosticOperation.Stage("cancelled");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or Win32Exception)
        {
            diagnosticOperation.Fail(ex);
            ShowStatus(new SearchProviderStatus(SearchProviderStatusKind.Error, ex.Message, false));
        }
        catch (Exception ex)
        {
            diagnosticOperation.Fail(ex);
            ShowStatus(new SearchProviderStatus(SearchProviderStatusKind.Error, ex.Message, false));
        }
        finally
        {
            if (version == requestVersion)
            {
                isQueryRunning = false;
            }

        }
    }

    private void ShowStatus(SearchProviderStatus status)
    {
        AvailabilityPanel.Visibility = status.CanSearch ? Visibility.Collapsed : Visibility.Visible;
        AvailabilityText.Text = status.Message;
        if (!status.CanSearch)
        {
            StatusChanged?.Invoke(this, status.Message);
        }
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) => _ = RefreshAsync(cancelPrevious: true);

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GetResultItem(e.OriginalSource) is null)
        {
            return;
        }

        RequestSelectedAction(SearchResultAction.Open);
    }

    private void OnResultPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var resultItem = GetResultItem(e.OriginalSource);
        resultDragStartPoint = resultItem is null ? null : e.GetPosition(ResultsList);
        resultDragCandidates = GetDragCandidates(resultItem);
        pendingSingleSelectionItem = null;

        if (resultItem is { IsSelected: true }
            && ResultsList.SelectedItems.Count > 1
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.None)
        {
            pendingSingleSelectionItem = resultItem;
            e.Handled = true;
        }

        if (resultItem is null
            && !HasVisualAncestor<GridViewColumnHeader>(e.OriginalSource)
            && !HasVisualAncestor<ScrollBar>(e.OriginalSource))
        {
            BeginSelectionMarquee(e.GetPosition(ResultsList));
        }
    }

    private void OnResultPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndSelectionMarquee();
            return;
        }

        if (selectionMarqueeStartPoint is not null)
        {
            UpdateSelectionMarquee(e.GetPosition(ResultsList));
            e.Handled = true;
            return;
        }

        if (resultDragStartPoint is not { } startPoint || resultDragCandidates.Count == 0)
        {
            return;
        }

        var currentPoint = e.GetPosition(ResultsList);
        if (Math.Abs(currentPoint.X - startPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(currentPoint.Y - startPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var draggedResults = resultDragCandidates.Where(ResultPathExists).ToArray();
        resultDragStartPoint = null;
        resultDragCandidates = [];
        pendingSingleSelectionItem = null;
        if (draggedResults.Length == 0)
        {
            StatusChanged?.Invoke(this, "파일 또는 폴더가 더 이상 존재하지 않습니다.");
            return;
        }

        var data = CreateFileDropData(draggedResults.Select(result => result.FullPath));
        using var diagnosticOperation = ApplicationDiagnosticLogger.BeginOperation(
            "drag-drop.search-results",
            $"itemCount={draggedResults.Length}");
        diagnosticOperation.Stage("do-drag-drop");
        var effect = DragDrop.DoDragDrop(
            ResultsList,
            data,
            DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        diagnosticOperation.Complete($"effect={effect}");
        e.Handled = true;
    }

    private void OnResultPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (pendingSingleSelectionItem is { } item)
        {
            ResultsList.UnselectAll();
            item.IsSelected = true;
            item.Focus();
            e.Handled = true;
        }

        pendingSingleSelectionItem = null;
        resultDragStartPoint = null;
        resultDragCandidates = [];
        EndSelectionMarquee();
    }

    private void OnResultsListLostMouseCapture(object sender, MouseEventArgs e) => EndSelectionMarquee();

    private void OnResultPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        contextMenuSelection = [];
        if (GetResultItem(e.OriginalSource) is { Content: SearchResultItem clickedItem } item)
        {
            if (!item.IsSelected)
            {
                ResultsList.UnselectAll();
                item.IsSelected = true;
            }

            contextMenuSelection = ResolveContextMenuItems(
                clickedItem,
                ResultsList.SelectedItems.Cast<SearchResultItem>(),
                item.IsSelected);
            item.Focus();
            e.Handled = true;
        }
    }

    private void OnResultPreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (GetResultItem(e.OriginalSource) is not { Content: SearchResultItem clickedItem } resultItem)
        {
            e.Handled = true;
            return;
        }

        var ownerWindow = Window.GetWindow(this);
        var ownerHandle = ownerWindow is null ? IntPtr.Zero : new WindowInteropHelper(ownerWindow).Handle;
        var screenPoint = ResultsList.PointToScreen(e.GetPosition(ResultsList));
        var selectedItems = contextMenuSelection.Count > 0
            ? contextMenuSelection
            : ResolveContextMenuItems(
                clickedItem,
                ResultsList.SelectedItems.Cast<SearchResultItem>(),
                resultItem.IsSelected);
        contextMenuSelection = [];
        var paths = selectedItems.Select(item => item.FullPath).ToArray();
        var modifiers = Keyboard.Modifiers;
        if (shellContextMenuService.TryShow(
                ownerHandle,
                paths,
                (int)Math.Round(screenPoint.X),
                (int)Math.Round(screenPoint.Y),
                modifiers.HasFlag(ModifierKeys.Shift),
                modifiers.HasFlag(ModifierKeys.Control)))
        {
            e.Handled = true;
        }
    }

    internal static IReadOnlyList<string> ResolveContextMenuPaths(
        SearchResultItem clickedItem,
        IEnumerable<SearchResultItem> selectedItems,
        bool clickedItemIsSelected)
        => ResolveContextMenuItems(clickedItem, selectedItems, clickedItemIsSelected)
            .Select(item => item.FullPath)
            .ToArray();

    private static IReadOnlyList<SearchResultItem> ResolveContextMenuItems(
        SearchResultItem clickedItem,
        IEnumerable<SearchResultItem> selectedItems,
        bool clickedItemIsSelected)
    {
        if (!clickedItemIsSelected)
        {
            return [clickedItem];
        }

        return selectedItems
            .Prepend(clickedItem)
            .DistinctBy(item => item.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private ListViewItem? GetResultItem(object source)
        => ItemsControl.ContainerFromElement(ResultsList, source as DependencyObject) as ListViewItem;

    private IReadOnlyList<SearchResultItem> GetDragCandidates(ListViewItem? resultItem)
    {
        if (resultItem?.Content is not SearchResultItem result)
        {
            return [];
        }

        return resultItem.IsSelected && ResultsList.SelectedItems.Count > 1
            ? ResultsList.SelectedItems.Cast<SearchResultItem>().ToArray()
            : [result];
    }

    private void BeginSelectionMarquee(Point startPoint)
    {
        selectionMarqueeStartPoint = startPoint;
        var preserveSelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        selectionMarqueeBaseline = preserveSelection
            ? ResultsList.SelectedItems.Cast<SearchResultItem>().ToHashSet()
            : [];
        if (!preserveSelection)
        {
            ResultsList.UnselectAll();
        }

        ResultsList.CaptureMouse();
    }

    private void UpdateSelectionMarquee(Point currentPoint)
    {
        if (selectionMarqueeStartPoint is not { } startPoint)
        {
            return;
        }

        var selectionBounds = CreateSelectionRectangle(
            startPoint,
            currentPoint,
            GetSelectionViewportBounds());
        Canvas.SetLeft(SelectionMarquee, selectionBounds.Left);
        Canvas.SetTop(SelectionMarquee, selectionBounds.Top);
        SelectionMarquee.Width = selectionBounds.Width;
        SelectionMarquee.Height = selectionBounds.Height;
        SelectionMarquee.Visibility = Visibility.Visible;

        for (var index = 0; index < ResultsList.Items.Count; index++)
        {
            if (ResultsList.ItemContainerGenerator.ContainerFromIndex(index) is not ListViewItem item
                || item.Content is not SearchResultItem result)
            {
                continue;
            }

            var itemPosition = item.TranslatePoint(new Point(0, 0), ResultsList);
            var itemBounds = new Rect(itemPosition, item.RenderSize);
            item.IsSelected = selectionMarqueeBaseline.Contains(result)
                || selectionBounds.IntersectsWith(itemBounds);
        }
    }

    private void EndSelectionMarquee()
    {
        selectionMarqueeStartPoint = null;
        selectionMarqueeBaseline = [];
        SelectionMarquee.Visibility = Visibility.Collapsed;
        if (ResultsList.IsMouseCaptured)
        {
            ResultsList.ReleaseMouseCapture();
        }
    }

    internal Rect GetSelectionViewportBounds()
    {
        var headerBottom = 0d;
        if (FindVisualDescendant<GridViewHeaderRowPresenter>(ResultsList) is { } header)
        {
            var headerPosition = header.TranslatePoint(new Point(0, header.ActualHeight), ResultsList);
            headerBottom = Math.Clamp(headerPosition.Y, 0, ResultsList.ActualHeight);
        }

        return new Rect(
            0,
            headerBottom,
            Math.Max(0, ResultsList.ActualWidth),
            Math.Max(0, ResultsList.ActualHeight - headerBottom));
    }

    private static T? FindVisualDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualDescendant<T>(child) is { } descendant)
            {
                return descendant;
            }
        }

        return null;
    }

    private static bool HasVisualAncestor<T>(object source) where T : DependencyObject
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is T)
            {
                return true;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    internal static Rect CreateSelectionRectangle(Point startPoint, Point currentPoint, Rect bounds)
    {
        var startX = Math.Clamp(startPoint.X, bounds.Left, bounds.Right);
        var startY = Math.Clamp(startPoint.Y, bounds.Top, bounds.Bottom);
        var currentX = Math.Clamp(currentPoint.X, bounds.Left, bounds.Right);
        var currentY = Math.Clamp(currentPoint.Y, bounds.Top, bounds.Bottom);
        return new Rect(
            Math.Min(startX, currentX),
            Math.Min(startY, currentY),
            Math.Abs(currentX - startX),
            Math.Abs(currentY - startY));
    }

    internal static DataObject CreateFileDropData(IEnumerable<string> fullPaths)
        => new(DataFormats.FileDrop, fullPaths.ToArray());

    private static bool ResultPathExists(SearchResultItem result)
        => result.Kind == SearchItemKind.Folder
            ? Directory.Exists(result.FullPath)
            : File.Exists(result.FullPath);

    private void OnResultKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RequestSelectedAction(SearchResultAction.Open);
            e.Handled = true;
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => RequestSelectedAction(SearchResultAction.Open);

    private void OnOpenLocationClick(object sender, RoutedEventArgs e) => RequestSelectedAction(SearchResultAction.OpenLocation);

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is SearchResultItem item)
        {
            Clipboard.SetText(item.FullPath);
            StatusChanged?.Invoke(this, "전체 경로를 복사했습니다.");
        }
    }

    private void RequestSelectedAction(SearchResultAction action)
    {
        if (ResultsList.SelectedItem is SearchResultItem item)
        {
            ResultActionRequested?.Invoke(this, new SearchResultActionRequestedEventArgs(item, action));
        }
    }

    private void OnColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not GridViewColumnHeader { Tag: string column } || currentQuery is null)
        {
            return;
        }

        var sort = column switch
        {
            "Name" => currentQuery.Sort == SearchSort.NameAscending ? SearchSort.NameDescending : SearchSort.NameAscending,
            "Path" => currentQuery.Sort == SearchSort.PathAscending ? SearchSort.PathDescending : SearchSort.PathAscending,
            "Modified" => currentQuery.Sort == SearchSort.ModifiedDescending ? SearchSort.ModifiedAscending : SearchSort.ModifiedDescending,
            "Size" => currentQuery.Sort == SearchSort.SizeDescending ? SearchSort.SizeAscending : SearchSort.SizeDescending,
            _ => currentQuery.Sort
        };
        currentQuery = currentQuery with { Sort = sort };
        _ = RefreshAsync(cancelPrevious: true);
    }

    private void UpdateRefreshState()
    {
        if (ShouldRefresh())
        {
            refreshTimer.Start();
        }
        else
        {
            StopRefreshing();
        }
    }

    private bool ShouldRefresh()
    {
        var window = Window.GetWindow(this);
        return IsLoaded
            && IsVisible
            && currentQuery is not null
            && window is { IsActive: true }
            && window.WindowState != WindowState.Minimized;
    }

    private void StopRefreshing() => refreshTimer.Stop();

    private static bool ResultsEqual(IReadOnlyList<SearchResultItem> left, IReadOnlyList<SearchResultItem> right)
    {
        return left.Count == right.Count && left.Zip(right).All(pair => pair.First == pair.Second);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        resultDragStartPoint = null;
        resultDragCandidates = [];
        pendingSingleSelectionItem = null;
        contextMenuSelection = [];
        EndSelectionMarquee();
        StopRefreshing();
        refreshTimer.Tick -= OnRefreshTimerTick;
        requestCoordinator.Dispose();
    }
}

public enum SearchResultAction
{
    Open,
    OpenLocation
}

public sealed record SearchResultActionRequestedEventArgs(SearchResultItem Item, SearchResultAction Action);
