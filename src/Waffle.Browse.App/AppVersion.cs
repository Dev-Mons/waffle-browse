using System.Reflection;

namespace Waffle.Browse.App;

/// <summary>
/// The user-facing app version (Major.Minor.Patch). The single source of truth is
/// &lt;Version&gt; in Waffle.Browse.App.csproj; bump it whenever a build should be
/// distinguishable from the previous one.
/// </summary>
public static class AppVersion
{
    public static string Display { get; } = Format(typeof(AppVersion).Assembly.GetName().Version);

    public static string Format(Version? version)
    {
        if (version is null)
        {
            return "0.0.0";
        }

        // Version.Build is -1 when only Major.Minor was specified.
        return $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    public static string WindowTitle(string productName) => $"{productName} {Display}";
}
