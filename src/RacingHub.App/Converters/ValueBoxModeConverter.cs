using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RacingHub.App.Converters;

/// <summary>E8.6 fix5: single visibility pipeline for the SliderField value box.
/// MultiBinding inputs are (IsDisconnected, IsProLocked); the converter parameter
/// selects the element: "Text" (number, only when connected and not PRO-locked),
/// "Dash" (only when disconnected), "Pro" (only when connected and PRO-locked).
/// Exactly one of the three is visible at any time — no competing style triggers.</summary>
public sealed class ValueBoxModeConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        bool disconnected = values.Length > 0 && values[0] is true;
        bool proLocked = values.Length > 1 && values[1] is true;
        string? mode = parameter as string;
        bool visible = mode switch
        {
            "Text" => !disconnected && !proLocked,
            "Dash" => disconnected,
            "Pro" => !disconnected && proLocked,
            _ => false,
        };
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
