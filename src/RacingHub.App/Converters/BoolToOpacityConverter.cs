using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RacingHub.App.Converters;

/// <summary>E8.6-PRO-Periphery-fix1: periphery group/tab availability —
/// active elements render at full opacity, inactive groups are dimmed
/// (headings, labels, borders and combos together, no layout change).</summary>
public sealed class BoolToOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? 1.0 : 0.45;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
