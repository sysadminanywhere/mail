using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Mail.App.Converters;

/// <summary>
/// Returns the <c>MailSelection</c> brush when the value is <c>true</c>, otherwise a transparent brush.
/// The brush is resolved from the application resources at convert time so the current theme is honored.
/// </summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not bool b || !b)
            return Brushes.Transparent;

        var app = Application.Current;
        if (app is not null &&
            app.TryGetResource("MailSelection", app.ActualThemeVariant, out var resource) &&
            resource is IBrush brush)
        {
            return brush;
        }

        return Brushes.Transparent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
