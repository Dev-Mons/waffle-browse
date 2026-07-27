using System.IO;
using System.Windows;
using System.Windows.Media;
using Waffle.Browse.App.Settings;
using Waffle.Browse.App.Theming;

namespace Waffle.Browse.App.Tests.Theming;

internal static class AppThemeResourcesTests
{
    public static void ApplyDarkThemeUpdatesCoreBrushes()
    {
        var resources = new ResourceDictionary();

        AppThemeResources.Apply(resources, UiTheme.Dark);

        AssertBrushColor(resources, AppThemeResources.WindowBackgroundBrushKey, "#FF1C1A17");
        AssertBrushColor(resources, AppThemeResources.PanelBackgroundBrushKey, "#FF24211C");
        AssertBrushColor(resources, AppThemeResources.ToolbarBackgroundBrushKey, "#FF211F1B");
        AssertBrushColor(resources, AppThemeResources.PrimaryTextBrushKey, "#FFF5EFE4");
        AssertBrushColor(resources, AppThemeResources.ControlBackgroundBrushKey, "#FF2E2A24");
        AssertBrushColor(resources, AppThemeResources.ActivePanelBorderBrushKey, "#FFD99018");
    }

    public static void ApplyLightThemeUsesLightShellHostBackground()
    {
        var resources = new ResourceDictionary();

        AppThemeResources.Apply(resources, UiTheme.Light);

        AssertBrushColor(resources, AppThemeResources.ShellHostBackgroundBrushKey, "#FFFFFFFF");
    }

    public static void AppDefaultResourcesUseLightShellHostBackground()
    {
        var appXaml = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\App.xaml"));

        if (!appXaml.Contains("""<SolidColorBrush x:Key="ShellHostBackgroundBrush" Color="#FFFFFF" />""", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Default shell host background resource should match light theme.");
        }
    }

    public static void SavedThemeIsAppliedBeforeWindowVisualTreeIsCreated()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml.cs"));
        var applyIndex = code.IndexOf(
            "AppThemeResources.Apply(Application.Current.Resources, settings.Theme);",
            StringComparison.Ordinal);
        var initializeIndex = code.IndexOf("InitializeComponent();", StringComparison.Ordinal);
        var nativePrepareIndex = code.IndexOf(
            "windowNativeThemeApplier.Prepare(settings.Theme);",
            StringComparison.Ordinal);

        if (applyIndex < 0
            || nativePrepareIndex < 0
            || initializeIndex < 0
            || applyIndex >= initializeIndex
            || nativePrepareIndex >= initializeIndex)
        {
            throw new InvalidOperationException(
                "The saved WPF and native themes must be applied before the main window visual tree is created.");
        }
    }

    public static void MainWindowShowsThemedWpfSurfaceImmediately()
    {
        var xaml = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml"));
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml.cs"));

        if (xaml.Contains("ContentRendered=\"OnContentRendered\"", StringComparison.Ordinal)
            || xaml.Contains("Opacity=\"0\"", StringComparison.Ordinal)
            || code.Contains("OnStartupFrameRendering", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The themed WPF surface must remain opaque while only native Explorer children wait to be revealed.");
        }
    }

    public static void NativeCompositionBackgroundTracksWindowTheme()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml.cs"));
        var requiredFragments = new[]
        {
            "ApplyNativeWindowTheme(settings.Theme);",
            "HwndSource.FromHwnd(windowHandle)?.CompositionTarget",
            "compositionTarget.BackgroundColor = backgroundBrush.Color;"
        };

        if (requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The native composition background must match the active WPF window theme.");
        }
    }

    public static void NativeWindowErasesWithThemeBeforeFirstWpfFrame()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml.cs"));
        var requiredFragments = new[]
        {
            "windowSource?.AddHook(OnWindowMessage);",
            "message == WmEraseBackground",
            "PaintNativeWindowBackground(window, wParam)",
            "AppThemeResources.WindowBackgroundBrushKey",
            "FillRect(deviceContext, ref bounds, nativeBrush)"
        };

        if (requiredFragments.Any(fragment => !code.Contains(fragment, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The main HWND must erase its client area with the active theme before WPF composes its first frame.");
        }
    }

    public static void ClosingHidesWindowBeforeNativeShellTeardown()
    {
        var code = File.ReadAllText(FindRepositoryFile(@"src\Waffle.Browse.App\MainWindow.xaml.cs"));
        var closingIndex = code.IndexOf("private void OnClosing", StringComparison.Ordinal);
        var hideIndex = code.IndexOf("Hide();", closingIndex, StringComparison.Ordinal);
        var disposeIndex = code.IndexOf("panelControl.Dispose();", closingIndex, StringComparison.Ordinal);

        if (closingIndex < 0 || hideIndex < 0 || disposeIndex < 0 || hideIndex >= disposeIndex)
        {
            throw new InvalidOperationException(
                "The window must be hidden before native Explorer hosts are disposed during shutdown.");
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

    private static void AssertBrushColor(ResourceDictionary resources, string key, string expected)
    {
        if (resources[key] is not SolidColorBrush brush)
        {
            throw new InvalidOperationException($"Resource '{key}' was not a SolidColorBrush.");
        }

        var actual = brush.Color.ToString();
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Expected '{key}' to be {expected}, got {actual}.");
        }
    }
}
