using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RacingHub.App.Converters;

/// <summary>Converts a DIP length bound from view-model tokens to a GridLength.</summary>
public sealed class DoubleToGridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double d ? new GridLength(d) : new GridLength(0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is GridLength gl ? gl.Value : 0.0;
}
