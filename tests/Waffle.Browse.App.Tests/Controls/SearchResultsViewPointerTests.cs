using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Waffle.Browse.App.Controls;
using Waffle.Browse.Core.Search;

namespace Waffle.Browse.App.Tests.Controls;

internal static class SearchResultsViewPointerTests
{
    public static void EmptyAreaClickClearsSelection()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out var resultsList, out var result);
            resultsList.SelectedItem = result;

            RaiseMouseEvent(resultsList, UIElement.PreviewMouseLeftButtonDownEvent);

            if (resultsList.SelectedItem is not null)
            {
                throw new InvalidOperationException("Clicking empty search-result space should clear the current selection.");
            }
        });
    }

    public static void EmptyAreaDoubleClickDoesNotOpenSelection()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out var resultsList, out var result);
            resultsList.SelectedItem = result;
            var actionRequested = false;
            view.ResultActionRequested += (_, _) => actionRequested = true;

            RaiseMouseEvent(resultsList, Control.MouseDoubleClickEvent);

            if (actionRequested)
            {
                throw new InvalidOperationException("Double-clicking empty search-result space must not open the selected result.");
            }
        });
    }

    public static void ResultRowDoubleClickStillOpensSelection()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out var resultsList, out var result);
            view.Measure(new Size(800, 600));
            view.Arrange(new Rect(0, 0, 800, 600));
            view.UpdateLayout();
            resultsList.SelectedItem = result;
            var resultItem = resultsList.ItemContainerGenerator.ContainerFromItem(result) as ListViewItem
                ?? throw new InvalidOperationException("The search result row was not generated.");
            SearchResultActionRequestedEventArgs? requestedAction = null;
            view.ResultActionRequested += (_, args) => requestedAction = args;

            RaiseMouseEvent(resultsList, Control.MouseDoubleClickEvent, resultItem);

            if (requestedAction is not { Action: SearchResultAction.Open, Item: var openedItem }
                || openedItem != result)
            {
                throw new InvalidOperationException("Double-clicking a search-result row should still open that result.");
            }
        });
    }

    public static void ResultDragUsesStandardFileDropData()
    {
        RunOnStaThread(() =>
        {
            var fullPaths = new[] { @"C:\Temp\example.txt", @"C:\Temp\second.txt" };
            var data = SearchResultsView.CreateFileDropData(fullPaths);
            var paths = data.GetData(DataFormats.FileDrop) as string[];

            if (!data.GetDataPresent(DataFormats.FileDrop)
                || paths is null
                || !paths.SequenceEqual(fullPaths))
            {
                throw new InvalidOperationException("Search-result dragging should expose all selected paths as standard Windows file-drop data.");
            }
        });
    }

    public static void SearchResultsEnableExtendedSelectionAndMarquee()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out var resultsList, out _);
            var marquee = view.FindName("SelectionMarquee") as Border;

            if (resultsList.SelectionMode != SelectionMode.Extended
                || marquee is not { Visibility: Visibility.Collapsed })
            {
                throw new InvalidOperationException("Search results should support multiple selection with a hidden selection marquee.");
            }
        });
    }

    public static void SelectionMarqueeSupportsReverseAndClampedDragging()
    {
        var bounds = SearchResultsView.CreateSelectionRectangle(
            new Point(100, 90),
            new Point(-20, 20),
            new Rect(0, 0, 500, 400));

        if (bounds != new Rect(0, 20, 100, 70))
        {
            throw new InvalidOperationException($"Unexpected selection marquee bounds: {bounds}.");
        }
    }

    public static void SelectionMarqueeStopsBelowColumnHeaders()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out _, out _);
            view.Measure(new Size(800, 600));
            view.Arrange(new Rect(0, 0, 800, 600));
            view.UpdateLayout();
            var viewport = view.GetSelectionViewportBounds();
            var selection = SearchResultsView.CreateSelectionRectangle(
                new Point(100, viewport.Top + 100),
                new Point(20, 0),
                viewport);

            if (viewport.Top <= 0 || selection.Top != viewport.Top)
            {
                throw new InvalidOperationException("The selection marquee should be clamped below the column-header row.");
            }
        });
    }

    public static void SelectedRowMouseDownPreservesMultipleSelectionForDragging()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out var resultsList, out var firstResult);
            var secondResult = new SearchResultItem(
                "second.txt",
                @"C:\Temp\second.txt",
                @"C:\Temp",
                SearchItemKind.File,
                2,
                null);
            resultsList.Items.Add(secondResult);
            view.Measure(new Size(800, 600));
            view.Arrange(new Rect(0, 0, 800, 600));
            view.UpdateLayout();
            resultsList.SelectedItems.Add(firstResult);
            resultsList.SelectedItems.Add(secondResult);
            var firstItem = resultsList.ItemContainerGenerator.ContainerFromItem(firstResult) as ListViewItem
                ?? throw new InvalidOperationException("The first search-result row was not generated.");

            var mouseDown = RaiseMouseEvent(resultsList, UIElement.PreviewMouseLeftButtonDownEvent, firstItem);

            if (!mouseDown.Handled || resultsList.SelectedItems.Count != 2)
            {
                throw new InvalidOperationException("Pressing an already-selected row should preserve the group while a drag may begin.");
            }

            RaiseMouseEvent(resultsList, UIElement.PreviewMouseLeftButtonUpEvent, firstItem);
            if (resultsList.SelectedItems.Count != 1
                || resultsList.SelectedItem is not SearchResultItem selectedResult
                || selectedResult != firstResult)
            {
                throw new InvalidOperationException("A selected-row click without dragging should still collapse to that row.");
            }
        });
    }

    public static void ContextMenuIncludesSelectionAcrossFolders()
    {
        var clickedItem = new SearchResultItem(
            "first.txt",
            @"C:\Temp\first.txt",
            @"C:\Temp",
            SearchItemKind.File,
            1,
            null);
        var sameFolderItem = clickedItem with
        {
            Name = "second.txt",
            FullPath = @"C:\Temp\second.txt"
        };
        var otherFolderItem = clickedItem with
        {
            Name = "third.txt",
            FullPath = @"C:\Other\third.txt",
            ParentPath = @"C:\Other"
        };

        var sameFolderPaths = SearchResultsView.ResolveContextMenuPaths(
            clickedItem,
            [clickedItem, sameFolderItem],
            clickedItemIsSelected: true);
        var mixedFolderPaths = SearchResultsView.ResolveContextMenuPaths(
            clickedItem,
            [otherFolderItem, clickedItem],
            clickedItemIsSelected: true);
        var unselectedPaths = SearchResultsView.ResolveContextMenuPaths(
            clickedItem,
            [otherFolderItem],
            clickedItemIsSelected: false);

        if (!sameFolderPaths.SequenceEqual(new[] { clickedItem.FullPath, sameFolderItem.FullPath })
            || !mixedFolderPaths.SequenceEqual(new[] { clickedItem.FullPath, otherFolderItem.FullPath })
            || unselectedPaths is not [var onlyPath]
            || onlyPath != clickedItem.FullPath)
        {
            throw new InvalidOperationException(
                "The Shell context menu should include every selected result across folders and keep the clicked item first.");
        }
    }

    public static void SelectedRowRightClickPreservesMultipleSelection()
    {
        RunOnStaThread(() =>
        {
            using var view = CreateView(out var resultsList, out var firstResult);
            var secondResult = firstResult with
            {
                Name = "second.txt",
                FullPath = @"C:\Other\second.txt",
                ParentPath = @"C:\Other"
            };
            resultsList.Items.Add(secondResult);
            view.Measure(new Size(800, 600));
            view.Arrange(new Rect(0, 0, 800, 600));
            view.UpdateLayout();
            resultsList.SelectedItems.Add(firstResult);
            resultsList.SelectedItems.Add(secondResult);
            var firstItem = resultsList.ItemContainerGenerator.ContainerFromItem(firstResult) as ListViewItem
                ?? throw new InvalidOperationException("The first search-result row was not generated.");

            var mouseDown = RaiseMouseEvent(
                resultsList,
                UIElement.PreviewMouseRightButtonDownEvent,
                firstItem,
                MouseButton.Right);

            if (!mouseDown.Handled || resultsList.SelectedItems.Count != 2)
            {
                throw new InvalidOperationException(
                    "Right-clicking an already-selected row should preserve the complete multi-selection.");
            }
        });
    }

    private static SearchResultsView CreateView(out ListView resultsList, out SearchResultItem result)
    {
        var view = new SearchResultsView(new StubSearchProvider());
        resultsList = (ListView)view.FindName("ResultsList");
        result = new SearchResultItem("example.txt", @"C:\Temp\example.txt", @"C:\Temp", SearchItemKind.File, 1, null);
        resultsList.Items.Add(result);
        return view;
    }

    private static MouseButtonEventArgs RaiseMouseEvent(
        UIElement eventTarget,
        RoutedEvent routedEvent,
        object? source = null,
        MouseButton changedButton = MouseButton.Left)
    {
        var eventArgs = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, changedButton)
        {
            RoutedEvent = routedEvent,
            Source = source ?? eventTarget
        };
        eventTarget.RaiseEvent(eventArgs);
        return eventArgs;
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
        {
            throw exception;
        }
    }

    private sealed class StubSearchProvider : ISearchProvider
    {
        public string Id => "stub";

        public string DisplayName => "Stub";

        public Task<SearchProviderStatus> CheckStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(SearchProviderStatus.Ready("Ready"));

        public Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new SearchResponse([], 0, SearchProviderStatus.Ready("Ready"), Id));
    }
}
