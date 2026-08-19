using System.Globalization;
using System.Windows.Data;

namespace Waffle.Browse.App.Converters;

public sealed class ExplorerFileSizeConverter : IValueConverter
{
    private const long BytesPerKilobyte = 1024;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not long sizeInBytes || sizeInBytes < 0)
        {
            return string.Empty;
        }

        var sizeInKilobytes = sizeInBytes / BytesPerKilobyte;
        if (sizeInBytes % BytesPerKilobyte != 0)
        {
            sizeInKilobytes++;
        }

        return $"{sizeInKilobytes.ToString("N0", culture)} KB";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
