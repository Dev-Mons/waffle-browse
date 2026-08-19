using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Waffle.Browse.App.Shell;

namespace Waffle.Browse.App.Tests.Shell;

internal static class ShellExplorerHostSizingTests
{
    public static void InitialLayoutResynchronizesNativeBrowserBounds()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\Shell\ShellExplorerHost.cs"));
        var requiredFragments = new[]
        {
            "GetClientRect(hostWindow",
            "SynchronizeBrowserBounds();",
            "msg == WmSize",
            "DispatcherPriority.Loaded"
        };

        if (requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The native Explorer view must be resized from the final host client rectangle during initial layout and later native resizes.");
        }
    }

    public static void ThemeBackgroundFillsNativeHostBeforeBrowserPaint()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\Shell\ShellExplorerHost.cs"));
        var requiredFragments = new[]
        {
            "msg == WmEraseBackground",
            "PaintHostBackground(wParam)",
            "currentTheme == UiTheme.Dark",
            "FillRect(deviceContext, ref bounds, brush)"
        };

        if (requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The native Explorer host must erase with the active theme while browser content is unavailable.");
        }
    }

    public static void ThemeBackgroundUsesGdiBrushEntryPoint()
    {
        var method = typeof(ShellExplorerHost).GetMethod(
            "CreateSolidBrush",
            BindingFlags.NonPublic | BindingFlags.Static);
        var import = method?.GetCustomAttribute<DllImportAttribute>();

        if (import is null
            || !string.Equals(import.Value, "gdi32.dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("CreateSolidBrush must be imported from gdi32.dll.");
        }

        var library = NativeLibrary.Load(import.Value);
        try
        {
            if (!NativeLibrary.TryGetExport(library, "CreateSolidBrush", out _))
            {
                throw new InvalidOperationException("The native CreateSolidBrush entry point could not be resolved.");
            }
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    public static void NativeBrowserWaitsForThemedViewBeforeReveal()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\Shell\ShellExplorerHost.cs"));
        var createWindowStart = code.IndexOf("hostWindow = CreateWindowEx(", StringComparison.Ordinal);
        var createWindowEnd = code.IndexOf("if (hostWindow == IntPtr.Zero)", createWindowStart, StringComparison.Ordinal);
        if (createWindowStart < 0 || createWindowEnd < 0)
        {
            throw new InvalidOperationException("Could not find native Explorer host creation.");
        }

        var createWindowCode = code[createWindowStart..createWindowEnd];
        var requiredFragments = new[]
        {
            "isInitialViewCreated = true;",
            "isInitialNavigationComplete = true;",
            "CreateBrowserCover(bounds);",
            "BrowserCoverFramesAfterHostShow = 4",
            "ShowWindow(hostWindow, SwShowNoActivate)",
            "CompositionTarget.Rendering += OnBrowserRevealFrame;",
            "ShowWindow(browserCoverWindow, SwHide)"
        };

        if (createWindowCode.Contains("WsVisible", StringComparison.Ordinal)
            || requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The native Explorer browser must paint behind a themed cover before that cover is removed.");
        }
    }

    public static void HiddenBrowserDefersRevealUntilPresentationReturns()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\Shell\ShellExplorerHost.cs"));
        var requiredFragments = new[]
        {
            "isPresentationRequested = visible;",
            "_ = ShowWindow(hostWindow, SwHide);",
            "if (!isPresentationRequested",
            "if (isBrowserVisible)",
            "_ = ShowWindow(hostWindow, SwShowNoActivate);"
        };

        if (requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "A native browser hidden by search mode must defer its initial reveal and be explicitly shown when folder mode returns.");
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
