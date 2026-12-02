using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Mail.App.Converters;

public sealed class LeftMarginConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var left = value is double d ? d : 0;
        return new Thickness(left, 0, 0, 0);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
