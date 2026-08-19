using System.Globalization;
using Waffle.Browse.App.Converters;

namespace Waffle.Browse.App.Tests.Converters;

internal static class ExplorerFileSizeConverterTests
{
    private static readonly ExplorerFileSizeConverter Converter = new();
    private static readonly CultureInfo TestCulture = CultureInfo.GetCultureInfo("en-US");

    public static void BytesAreRoundedUpToExplorerKilobytes()
    {
        AssertConversion(1L, "1 KB");
        AssertConversion(1024L, "1 KB");
        AssertConversion(1025L, "2 KB");
        AssertConversion(13_301_227L, "12,990 KB");
    }

    public static void ZeroByteFilesShowZeroKilobytes()
        => AssertConversion(0L, "0 KB");

    public static void MissingSizesStayBlank()
        => AssertConversion(null, string.Empty);

    private static void AssertConversion(object? value, string expected)
    {
        var actual = Converter.Convert(value, typeof(string), null, TestCulture);
        if (!string.Equals(expected, actual as string, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected '{expected}', but got '{actual}'.");
        }
    }
}
