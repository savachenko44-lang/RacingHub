using System.Globalization;
using System.Windows.Data;

namespace RacingHub.App.Converters;

/// <summary>Boolean negation for IsDisconnected-style bindings.</summary>
public sealed class BoolInverseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not true;
}
