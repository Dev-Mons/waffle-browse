namespace Waffle.Browse.App.Tests;

internal static class AppVersionTests
{
    public static void FormatUsesThreePartVersion()
    {
        Expect("1.2.3", AppVersion.Format(new Version(1, 2, 3, 4)));
        Expect("1.2.0", AppVersion.Format(new Version(1, 2)));
        Expect("0.0.0", AppVersion.Format(null));
    }

    public static void WindowTitleShowsAssemblyVersion()
    {
        Expect($"Waffle Browse {AppVersion.Display}", AppVersion.WindowTitle("Waffle Browse"));
        if (AppVersion.Display == "0.0.0")
        {
            throw new InvalidOperationException("Expected <Version> from the csproj, got 0.0.0.");
        }
    }

    private static void Expect(string expected, string actual)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
        }
    }
}
